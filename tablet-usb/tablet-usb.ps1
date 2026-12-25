#requires -Version 7.2
<#
    Tablet USB Internet - standalone engine (PowerShell 7.2+).

    Keeps Android's File transfer + USB debugging mode and adds one native
    CDC-NCM Ethernet member on the same cable. Windows ICS serves DHCP and
    the gateway 192.168.137.1; Android validates its own NOT_VPN default
    Ethernet network. No VPN, relay, PC watcher or scheduled task is needed.

    The usbnet_eth Magisk module never forces a USB mode. Choose File transfer
    with USB debugging on to add USB internet; other modes remain your choice.
    Explicit repair may re-enumerate the composite device briefly. Stop removes
    only USB internet for this cable session, keeping File transfer and ADB.

    Windows ICS keeps its binding across reboots. A healthy repair is a no-op
    without root or UAC; only missing ICS binding and persistence need UAC.

    Actions:
      install   install and activate the module, persist and bind Windows ICS
      status    report module, File transfer, NCM, Android and Windows state;
                read-only, no tablet root
      repair    (default) repair the NCM member, then missing ICS binding;
                never change the selected USB mode
      stop      pause USB internet until unplug; keep File transfer and ADB
      uninstall remove USB internet, keep File transfer, and restore only
                persistence settings this install owned
#>
[CmdletBinding()]
param(
    [ValidateSet('install', 'status', 'repair', 'stop', 'uninstall')]
    [string]$Action = 'repair',

    # Target device serial. Empty picks the single attached USB device.
    [string]$Serial = '',

    # Proof that the caller chooses the elevated path deliberately. Never set
    # this by hand: it is only appended when the script re-launches itself
    # elevated, and the elevated run refuses to elevate again.
    [string]$ElevatedOp = '',

    # Path of the JSON result file an elevated child writes for its
    # non-elevated parent. Used only together with -ElevatedOp.
    [string]$ElevatedResultFile = '',

    # Suppress informational progress only; failures and the exit code remain
    # available to the elevated result channel or command-line caller.
    [switch]$Quiet,

    # Desktop wrapper only: use its Windows-subsystem EXE for interactive
    # UAC, so ShellExecute never has to launch a console-subsystem program.
    [switch]$Desktop,

    # Login repair is a real repair attempt, but must not ask for Windows UAC.
    [switch]$Unattended
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
if ($Desktop -or $Unattended) {
    # The WinForms parent captures each line, without ANSI progress codes.
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $PSStyle.OutputRendering = 'PlainText'
    $ProgressPreference = 'SilentlyContinue'
}

$script:AdbPath = $null
$script:DeviceSerial = $null
$script:UnauthorizedSeen = $false

$IcsPrefix = '192.168.137.'
# Preferred when more than one USB device is attached.
$PreferredModel = 'OPD2413'

# Module public status: a root-owned 0755 directory on tmpfs, rebuilt each
# boot, still readable by the plain (non-root) adb shell.
$DeviceStatusPath = '/dev/usbnet_eth/status'
$ModuleLiveDir = '/data/adb/modules/usbnet_eth'
$ModuleLiveScript = $ModuleLiveDir + '/usbnet.sh'
$ModuleStagedDir = '/data/adb/modules_update/usbnet_eth'
$ModuleStagedScript = $ModuleStagedDir + '/usbnet.sh'
$DeviceZipPath = '/data/local/tmp/usbnet_eth.zip'

$Root = $PSScriptRoot
$Module = Join-Path $Root 'module'
$Zip = Join-Path $Root 'usbnet_eth.zip'
$StateDir = Join-Path $env:LOCALAPPDATA 'TabletUsbInternet'
$DesktopExe = Join-Path $Root 'bin\TabletUsb.exe'
$OwnershipFile = Join-Path $StateDir 'ics-persist-owned.json'

# 7.2 is required, not just recommended: ProcessStartInfo.ArgumentList and
# process kill semantics below rely on it.
if ($PSVersionTable.PSVersion -lt [version]'7.2') {
    throw 'PowerShell 7.2 or newer is required (pwsh). Please run this script with pwsh.'
}
# Strict-mode-safe member read. ConvertFrom-Json objects and the hashtables
# this script produces do not share a fixed shape, and Set-StrictMode 3.0
# throws on a missing property, so every optional field goes through here.
function Get-Field {
    param($Object, [Parameter(Mandatory = $true)][string]$Name, $Default = $null)
    if ($null -eq $Object) { return $Default }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $Default }
    return $property.Value
}

# Reads a JSON file this tool wrote. An empty or unparseable file is an error,
# never a silent $null: both the elevated result channel and the ownership
# record depend on the content being trustworthy.
function Read-JsonFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$What = 'JSON file'
    )
    $raw = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop
    if (-not $raw.Trim()) { throw ('{0} is empty: {1}' -f $What, $Path) }
    try { return ($raw | ConvertFrom-Json) }
    catch { throw ('{0} is not valid JSON: {1} ({2})' -f $What, $Path, $_.Exception.Message) }
}

function Write-Step {
    param([string]$Message, [string]$Level = 'info')
    if ($Quiet -and $Level -eq 'info') { return }
    $color = switch ($Level) {
        'ok'   { 'Green' }
        'warn' { 'Yellow' }
        'fail' { 'Red' }
        default { 'Gray' }
    }
    Write-Host ('[{0}] {1}' -f (Get-Date).ToString('HH:mm:ss'), $Message) -ForegroundColor $color
}

# ---------------------------------------------------------------------------
# adb plumbing
# ---------------------------------------------------------------------------

function Resolve-Adb {
    if ($script:AdbPath) { return $script:AdbPath }
    $candidates = @(
        'D:\APP\Android\platform-tools\adb.exe',
        (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            $script:AdbPath = $candidate
            return $script:AdbPath
        }
    }
    $onPath = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($onPath) {
        $script:AdbPath = $onPath.Source
        return $script:AdbPath
    }
    throw 'adb.exe not found. Install platform-tools or put its folder on PATH.'
}

# Runs adb with ProcessStartInfo.ArgumentList (no hand-built quoting), reads
# stdout and stderr asynchronously, enforces a bounded timeout, and returns
# the real exit code. A timeout kills only this adb client; the adb server
# daemon is untouched and can still reconnect a device that dropped during a
# USB function switch.
function Invoke-AdbRaw {
    param(
        [Parameter(Mandatory = $true)][string[]]$AdbArgs,
        [int]$TimeoutSeconds = 30
    )
    $adb = Resolve-Adb
    $full = @()
    if ($script:DeviceSerial) { $full += @('-s', $script:DeviceSerial) }
    $full += $AdbArgs

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $adb
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    # Assigned via ArgumentList: each array item is one argv entry, so spaces
    # and quotes in paths or shell commands survive intact.
    foreach ($argument in $full) { $psi.ArgumentList.Add([string]$argument) }

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $psi
    if (-not $process.Start()) { throw ('Failed to start {0}' -f $adb) }

    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()

    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        # Bounded: a wedged client is killed instead of hanging the action.
        try { $process.Kill($true) } catch { }
        $process.WaitForExit()
        $out = if ($stdoutTask.IsCompleted) { $stdoutTask.Result } else { '' }
        $err = if ($stderrTask.IsCompleted) { $stderrTask.Result } else { '' }
        $process.Dispose()
        return [pscustomobject]@{
            StdOut   = $out.Trim()
            StdErr   = $err.Trim()
            ExitCode = -1
            TimedOut = $true
        }
    }

    # WaitForExit has resolved, so both asynchronous readers have finished.
    $out = $stdoutTask.Result
    $err = $stderrTask.Result
    $code = $process.ExitCode
    $process.Dispose()

    return [pscustomobject]@{
        StdOut   = $out.Trim()
        StdErr   = $err.Trim()
        ExitCode = $code
        TimedOut = $false
    }
}

# Join stdout and stderr: adb device commands may report values on either
# stream, and both are captured directly rather than through the error pipeline.
function Invoke-Adb {
    param([Parameter(Mandatory = $true)][string[]]$AdbArgs, [int]$TimeoutSeconds = 30)
    $result = Invoke-AdbRaw -AdbArgs $AdbArgs -TimeoutSeconds $TimeoutSeconds
    $description = ($AdbArgs -join ' ')
    if ($result.TimedOut) {
        throw ('adb {0} timed out and was killed.' -f $description)
    }
    if ($result.ExitCode -ne 0) {
        $detail = (((@($result.StdOut, $result.StdErr) | Where-Object { $_ }) -join "`n").Trim())
        if (-not $detail) { $detail = '(no output)' }
        throw ('adb {0} failed with exit code {1}: {2}' -f $description, $result.ExitCode, $detail)
    }
    return (((@($result.StdOut, $result.StdErr) | Where-Object { $_ }) -join "`n").Trim())
}

function Invoke-Shell {
    param([Parameter(Mandatory = $true)][string]$Command, [int]$TimeoutSeconds = 30)
    return (Invoke-Adb -AdbArgs @('shell', $Command) -TimeoutSeconds $TimeoutSeconds)
}

# Root shell. The whole command is handed to su as a single argument so a
# compound command stays inside the root context; splitting it would silently
# run the later statements as the unprivileged shell user.
function Invoke-Root {
    param([Parameter(Mandatory = $true)][string]$Command, [int]$TimeoutSeconds = 30)
    return (Invoke-Shell -Command ("su -c '{0}'" -f $Command) -TimeoutSeconds $TimeoutSeconds)
}

function Get-LastLine {
    param([string]$Text)
    if (-not $Text) { return '' }
    $lines = @($Text -split "`r?`n" | Where-Object { $_.Trim() -ne '' })
    if ($lines.Count -eq 0) { return '' }
    return $lines[$lines.Count - 1].Trim()
}

# USB-attached devices adb can use. Emulators and network targets (host:port)
# are never the tablet and are skipped. A device waiting for the USB debugging
# prompt is remembered so the error message can say so.
function Get-AttachedSerials {
    $text = Invoke-Adb -AdbArgs @('devices', '-l')
    $script:UnauthorizedSeen = $false
    $usb = @()
    foreach ($line in ($text -split "`r?`n")) {
        if ($line -match '^\S+\s+unauthorized(\s|$)') { $script:UnauthorizedSeen = $true; continue }
        if ($line -notmatch '^(\S+)\s+device(\s|$)') { continue }
        $found = $Matches[1]
        if ($found -like 'emulator-*' -or $found -like '*:*') { continue }
        $usb += [pscustomobject]@{
            Serial    = $found
            Preferred = ($line -match ('model:' + $PreferredModel + '(\s|$)'))
        }
    }
    return $usb
}

function Select-Device {
    $devices = @(Get-AttachedSerials)
    if ($script:DeviceSerial) {
        return [bool](@($devices | Where-Object { $_.Serial -eq $script:DeviceSerial }).Count)
    }
    if ($devices.Count -eq 1) {
        $script:DeviceSerial = $devices[0].Serial
        return $true
    }
    if ($devices.Count -gt 1) {
        $preferred = @($devices | Where-Object { $_.Preferred })
        if ($preferred.Count -eq 1) {
            $script:DeviceSerial = $preferred[0].Serial
            return $true
        }
        $list = ($devices | ForEach-Object { $_.Serial }) -join ', '
        throw ('Multiple USB devices attached ({0}). Pass -Serial to choose one.' -f $list)
    }
    return $false
}

function Wait-Device {
    param([int]$TimeoutSeconds = 30, [int]$PollMilliseconds = 700)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        if (Select-Device) { return $true }
        Start-Sleep -Milliseconds $PollMilliseconds
    } while ((Get-Date) -lt $deadline)
    return $false
}


function Get-NoDeviceMessage {
    if ($script:UnauthorizedSeen) {
        return 'The tablet is attached but this PC is not authorised for USB debugging. Accept the prompt on the tablet and tick "Always allow from this computer".'
    }
    return 'No tablet on adb. Connect the USB cable, unlock the screen, and make sure USB debugging is on.'
}

function Test-Root {
    try {
        return ((Get-LastLine (Invoke-Root -Command 'id -u')) -eq '0')
    }
    catch {
        return $false
    }
}

# Runs a usbnet.sh subcommand through root.
#
# Path rule: prefer the staged copy whenever it exists, since the live copy
# may still be the old version until reboot. -Staged requires the staged copy.
function Invoke-ModuleScript {
    param(
        [Parameter(Mandatory = $true)][string]$Subcommand,
        [switch]$Staged
    )
    if ($Staged) {
        $pick = ('[ -f {0} ] || {{ echo usbnet-missing; exit 1; }}; sh {0} {1}' -f $ModuleStagedScript, $Subcommand)
    }
    else {
        $pick = ('[ -f {0} ] && S={0} || S={1}; [ -f "$S" ] || {{ echo usbnet-missing; exit 1; }}; sh "$S" {2}' -f $ModuleStagedScript, $ModuleLiveScript, $Subcommand)
    }
    $out = Invoke-Root -Command $pick
    if ($out -match 'usbnet-missing') {
        throw 'The usbnet_eth module script was not found on the tablet (neither modules nor modules_update). Reinstall it with -Action install.'
    }
    if ($out -match 'denied|Denied|Permission denied') {
        throw ('Root refused the module command ({0}). Grant su in Magisk, then re-run.' -f $Subcommand)
    }
    return $out
}

# ---------------------------------------------------------------------------
# Module public state (unprivileged on the tablet)
# ---------------------------------------------------------------------------

# The module publishes state, if, addr, usb, mtp, net, pid and boot. A status
# is live only when its daemon pid exists and its boot UUID matches this boot.
function Get-ModuleStatus {
    $raw = Invoke-ShellRetry -Command ('getprop ro.serialno; echo ---BOOT---; cat /proc/sys/kernel/random/boot_id; echo ---STATUS---; cat {0} 2>/dev/null || true' -f $DeviceStatusPath)
    $parts = $raw -split '\r?\n'
    $serialNo = ''
    $bootId = ''
    $statusLine = ''
    $section = 'serial'
    foreach ($line in $parts) {
        if ($line -eq '---BOOT---') { $section = 'boot'; continue }
        if ($line -eq '---STATUS---') { $section = 'status'; continue }
        switch ($section) {
            'serial' { if (-not $serialNo) { $serialNo = $line.Trim() } }
            'boot'   { if (-not $bootId) { $bootId = $line.Trim() } }
            'status' { if (-not $statusLine -and $line.Trim()) { $statusLine = $line.Trim() } }
        }
    }

    $fields = @{}
    foreach ($token in ($statusLine -split '\s+')) {
        if ($token -match '^([A-Za-z_]+)=(.*)$') { $fields[$Matches[1]] = $Matches[2] }
    }

    $pidLive = $false
    if ($fields.ContainsKey('pid') -and $fields['pid'] -match '^\d+$') {
        $pidOut = Invoke-Shell -Command ('if [ ! -d /proc/{0} ]; then echo dead; elif [ ! -r /proc/{0}/cmdline ]; then echo live; elif grep -aq usbnet /proc/{0}/cmdline; then echo live; else echo dead; fi' -f $fields['pid'])
        $pidLive = ((Get-LastLine $pidOut) -eq 'live')
    }
    $bootMatch = [bool]($fields.ContainsKey('boot') -and $bootId -and $fields['boot'] -eq $bootId)

    return [pscustomobject]@{
        Raw       = $statusLine
        State     = if ($fields.ContainsKey('state')) { $fields['state'] } else { '' }
        Interface = if ($fields.ContainsKey('if')) { $fields['if'] } else { '' }
        Address   = if ($fields.ContainsKey('addr')) { $fields['addr'] } else { '' }
        Usb       = if ($fields.ContainsKey('usb')) { $fields['usb'] } else { '' }
        Mtp       = if ($fields.ContainsKey('mtp')) { $fields['mtp'] } else { '' }
        Net       = if ($fields.ContainsKey('net')) { $fields['net'] } else { '' }
        Pid       = if ($fields.ContainsKey('pid')) { $fields['pid'] } else { '' }
        Boot      = if ($fields.ContainsKey('boot')) { $fields['boot'] } else { '' }
        PidLive   = $pidLive
        BootLive  = $bootMatch
        SerialNo  = $serialNo
    }
}

# Reads a comma/space-free single command with one retry on empty, because the
# first read after a re-enumeration can still race the state publication.
function Invoke-ShellRetry {
    param([string]$Command)
    $out = Invoke-Shell -Command $Command
    if ($out.Trim()) { return $out }
    Start-Sleep -Milliseconds 800
    return (Invoke-Shell -Command $Command)
}

# ---------------------------------------------------------------------------
# Windows adapter + ICS helpers
# ---------------------------------------------------------------------------

function Get-TabletAdapter {
    # Hardware identity only; localized descriptions and interface names are
    # display data, never selection criteria. Hidden NICs may be disconnected.
    $candidates = @(Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue |
        Where-Object { ([string](Get-Field $_ 'PnPDeviceID' '')) -like 'USB\VID_22D9&PID_2765&MI_*' })
    if (-not $script:DeviceSerial) {
        if ($candidates.Count -eq 1) { return $candidates[0] }
        return $null
    }
    $matched = @(foreach ($nic in $candidates) {
        try {
            $property = Get-PnpDeviceProperty -InstanceId ([string](Get-Field $nic 'PnPDeviceID' '')) -KeyName 'DEVPKEY_Device_Parent' -ErrorAction Stop
            $parent = [string](Get-Field $property 'Data' '')
            if ($parent.EndsWith(('\' + $script:DeviceSerial), [StringComparison]::OrdinalIgnoreCase)) { $nic }
        }
        catch { } # Unavailable parent identity is not evidence of a match.
    })
    if ($matched.Count -eq 1) { return $matched[0] }
    return $null
}

function Get-IcsPrivateAddress {
    param($Adapter)
    if (-not $Adapter) { return $null }
    $ip = Get-NetIPAddress -InterfaceIndex $Adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -eq ($IcsPrefix + '1') } |
        Select-Object -First 1
    if ($ip) { return $ip.IPAddress }
    return $null
}

# The private address alone is not proof that ICS works: after a PC reboot the
# adapter kept 192.168.137.1 and both GUIDs still read as the share pair, yet
# SharedAccess served DHCP only on a Hyper-V switch and never answered the
# tablet (11-02). The listener on 192.168.137.1:67 owned by SharedAccess is the
# observable that matters, and it is readable without elevation.
function Test-IcsDhcpServing {
    $service = Get-CimInstance Win32_Service -Filter "Name = 'SharedAccess'" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    $servicePid = [int](Get-Field -Object $service -Name 'ProcessId' -Default 0)
    if ($servicePid -le 0) { return $false }
    $endpoint = Get-NetUDPEndpoint -LocalPort 67 -ErrorAction SilentlyContinue |
        Where-Object { $_.LocalAddress -eq ($IcsPrefix + '1') -and [int]$_.OwningProcess -eq $servicePid } |
        Select-Object -First 1
    return [bool]$endpoint
}

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-PublicAdapter {
    param([Parameter(Mandatory = $true)]$Adapter)
    $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Where-Object { $_.InterfaceIndex -ne $Adapter.ifIndex } |
        ForEach-Object {
            $_ | Add-Member NoteProperty Rank ($_.RouteMetric + $_.InterfaceMetric) -PassThru
        } |
        Sort-Object Rank |
        Select-Object -First 1
    if (-not $route) { throw 'No default route found, so there is no internet connection to share.' }
    return (Get-NetAdapter -InterfaceIndex $route.InterfaceIndex)
}

function Get-IcsBinding {
    # Read-only: returns the GUIDs already enabled as ICS public / private.
    # It never mutates anything.
    $manager = New-Object -ComObject HNetCfg.HNetShare
    $guidToConn = @{}
    foreach ($conn in $manager.EnumEveryConnection) {
        $props = $manager.NetConnectionProps($conn)
        $guidToConn[$props.Guid] = $conn
    }

    $publicId = $null
    $privateId = $null
    foreach ($guid in $guidToConn.Keys) {
        $cfg = $manager.INetSharingConfigurationForINetConnection($guidToConn[$guid])
        if ($cfg.SharingEnabled) {
            if ($cfg.SharingConnectionType -eq 0) { $publicId = $guid }   # ICS public
            if ($cfg.SharingConnectionType -eq 1) { $privateId = $guid }  # ICS private
        }
    }
    return [pscustomobject]@{
        Manager     = $manager
        GuidToConn  = $guidToConn
        PublicGuid  = $publicId
        PrivateGuid = $privateId
    }
}

# Binds ICS only when it must, and never tears down an unrelated share pair:
# a sharing configuration owned by someone else is a conflict to report, not
# property to reset. A pair whose GUIDs match but which serves no DHCP on the
# private address is the half-dead state a PC reboot can leave behind (11-02):
# that pair is disabled and rebuilt, because keeping it means the tablet never
# gets a lease. Returns a short result text on success.
function Repair-IcsBinding {
    param([Parameter(Mandatory = $true)]$Adapter)

    if (-not (Test-Elevated)) {
        throw 'Repairing ICS binding needs administrator rights (UAC was declined).'
    }

    $public = Get-PublicAdapter -Adapter $Adapter
    Write-Step ('ICS public side: {0}' -f $public.InterfaceDescription)

    $binding = Get-IcsBinding
    $manager = $binding.Manager
    $guidToConn = $binding.GuidToConn

    $wantPublic = $public.InterfaceGuid
    $wantPrivate = $Adapter.InterfaceGuid

    if (-not $guidToConn.ContainsKey($wantPrivate)) {
        throw 'The tablet NCM connection was not found in the ICS connection list.'
    }
    if (-not $guidToConn.ContainsKey($wantPublic)) {
        throw 'The internet-facing connection was not found in the ICS connection list.'
    }

    $stalePrivateMessage = 'The previously shared adapter is absent; ICS cannot be rebound until it is released. Reconnect that adapter or see README "ICS stale private".'
    # EnumEveryConnection can omit the old private NIC entirely. Also reject
    # private entries that remain enumerated but have no present PnP device.
    $presentIds = @(Get-PnpDevice -Class Net -PresentOnly -ErrorAction Stop | ForEach-Object { $_.InstanceId })
    $presentGuids = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop |
        Where-Object { $presentIds -contains ([string](Get-Field $_ 'PnPDeviceID' '')) } |
        ForEach-Object { [string]$_.InterfaceGuid })
    if ($binding.PublicGuid -and (-not $binding.PrivateGuid -or $presentGuids -notcontains ([string]$binding.PrivateGuid))) {
        throw $stalePrivateMessage
    }

    $pairMatches = ($binding.PublicGuid -eq $wantPublic -and $binding.PrivateGuid -eq $wantPrivate)
    if (($binding.PublicGuid -or $binding.PrivateGuid) -and -not $pairMatches) {
        throw ('Internet Connection Sharing is already serving a different adapter pair, so it was left untouched to avoid dropping the existing share. Open Settings -> Network -> Advanced network settings -> More network adapter options, or restart cleanly, then re-run -Action repair.')
    }

    $rebuild = $false
    if ($pairMatches) {
        if (Test-IcsDhcpServing) {
            return 'ICS is already bound to the correct adapters and serving DHCP; nothing was changed.'
        }
        # Correct pair, no DHCP: a reboot left the service without its listener
        # on the private address. Rebuild both sides of this very pair.
        Write-Step 'ICS is bound but not serving DHCP on the private address; rebuilding the pair.'
        $rebuild = $true
    }

    try {
        if ($rebuild) {
            $manager.INetSharingConfigurationForINetConnection($guidToConn[$wantPrivate]).DisableSharing() | Out-Null
            $manager.INetSharingConfigurationForINetConnection($guidToConn[$wantPublic]).DisableSharing() | Out-Null
        }
        $manager.INetSharingConfigurationForINetConnection($guidToConn[$wantPublic]).EnableSharing(0) | Out-Null
        $manager.INetSharingConfigurationForINetConnection($guidToConn[$wantPrivate]).EnableSharing(1) | Out-Null
    }
    catch {
        # COM method invocation can wrap the HRESULT in inner exceptions.
        $exception = $_.Exception
        while ($null -ne $exception) {
            if (($exception.HResult -band 0xFFFFFFFFL) -eq 0x80040201L) { throw $stalePrivateMessage }
            $exception = $exception.InnerException
        }
        throw
    }

    # The DHCP listener is the observable the whole feature depends on: do not
    # report success on the COM calls alone.
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if (Test-IcsDhcpServing) {
            if ($rebuild) { return ('ICS pair rebuilt {0} -> {1}; DHCP is serving again.' -f $public.InterfaceDescription, $Adapter.InterfaceDescription) }
            return ('ICS bound {0} -> {1}' -f $public.InterfaceDescription, $Adapter.InterfaceDescription)
        }
        Start-Sleep -Milliseconds 700
    }
    throw 'ICS was enabled, but SharedAccess is still not serving DHCP on 192.168.137.1 within 15 seconds.'
}

# ---------------------------------------------------------------------------
# Android valid/default/VPN verdict (no root)
# ---------------------------------------------------------------------------

# Reads the verdict for the module's interface. If status lacks an interface,
# use only a single unambiguous CONNECTED Ethernet block on an eth<digits> NIC.
function Get-TabletNetState {
    param($ModuleStatus)
    $dump = ''
    try { $dump = Invoke-Shell -Command 'dumpsys connectivity' } catch { }
    $state = [pscustomobject]@{
        Interface = ''
        Validated = $false
        IsDefault = $false
        NotVpn    = $false
        Address   = $null
        Dns       = $null
        VpnActive = $false
    }
    if (-not $dump) { return $state }
    $defaultId = $null
    if ($dump -match 'Active default network:\s*(\d+)') { $defaultId = $Matches[1] }
    $state.VpnActive = ($dump -match 'ni\{VPN CONNECTED')
    $wanted = [string](Get-Field $ModuleStatus 'Interface' '')
    if ($wanted -eq 'none') { $wanted = '' }
    $blocks = @()
    $lines = @($dump -split "`r?`n")
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch 'ni\{Ethernet CONNECTED') { continue }
        # Keep the existing 12-line window, bounded by the next network so its
        # address/capabilities cannot be attributed to this Ethernet network.
        $end = [Math]::Min($i + 12, $lines.Count - 1)
        for ($j = $i + 1; $j -le $end; $j++) {
            if ($lines[$j] -match 'NetworkAgentInfo\{|ni\{') { $end = $j - 1; break }
        }
        $block = $lines[$i..$end] -join "`n"
        if ($block -notmatch 'InterfaceName:\s*([^\s,}\]]+)') { continue }
        $interface = $Matches[1]
        if ($wanted) {
            if ($interface -ne $wanted) { continue }
        }
        elseif ($interface -notmatch '^eth\d+$') { continue }
        # A multi-line layout may put NetworkAgentInfo on the preceding line.
        if ($block -notmatch 'network\{\d+\}' -and $i -gt 0 -and $lines[$i - 1] -match 'NetworkAgentInfo\{') {
            $block = $lines[$i - 1] + "`n" + $block
        }
        $blocks += [pscustomobject]@{ Interface = $interface; Text = $block }
    }
    if ($blocks.Count -ne 1) { return $state }
    $state.Interface = $blocks[0].Interface
    $text = $blocks[0].Text
    $state.Validated = ($text -match '\b(?:IS_VALIDATED|VALIDATED)\b')
    $state.NotVpn = ($text -match '\bNOT_VPN\b')
    if ($text -match 'LinkAddresses:\s*\[([^\]]*)\]') {
        $addresses = $Matches[1]
        if ($addresses -match '(\d+\.\d+\.\d+\.\d+)/\d+') { $state.Address = $Matches[1] }
    }
    if ($text -match 'DnsAddresses:\s*\[\s*/?(\d+\.\d+\.\d+\.\d+)') { $state.Dns = $Matches[1] }
    if ($defaultId -and $text -match ('network\{' + $defaultId + '\}')) { $state.IsDefault = $true }
    return $state
}

function Get-LinkState {
    param($ModuleStatus)
    # Exactly one status read per health poll; adb reconnects yield unhealthy
    # evidence, never a cached success or an exception that ends the wait.
    if ($null -eq $ModuleStatus) {
        try { $ModuleStatus = Get-ModuleStatus } catch { $ModuleStatus = [pscustomobject]@{} }
    }
    $net = Get-TabletNetState -ModuleStatus $ModuleStatus
    $adapter = Get-TabletAdapter
    $privateAddress = Get-IcsPrivateAddress -Adapter $adapter
    $dhcpServing = [bool]($privateAddress -and (Test-IcsDhcpServing))
    $live = ((Get-Field $ModuleStatus 'PidLive' $false) -and (Get-Field $ModuleStatus 'BootLive' $false))
    $healthy = [bool]($live -and (Get-Field $ModuleStatus 'State' '') -eq 'up' -and
        (Get-Field $ModuleStatus 'Mtp' '') -eq '1' -and (Get-Field $ModuleStatus 'Net' '') -eq '1' -and
        (Get-Field $ModuleStatus 'Usb' '') -eq 'mtp,adb' -and
        $net.Validated -and $net.NotVpn -and $net.IsDefault -and $net.Address -and $dhcpServing)
    return [pscustomobject]@{ Healthy = $healthy; Status = $ModuleStatus; Net = $net; Adapter = $adapter; PrivateAddress = $privateAddress; DhcpServing = $dhcpServing }
}

function Wait-LinkHealthy {
    param([int]$TimeoutSeconds = 40)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $link = $null
    while ((Get-Date) -lt $deadline) {
        $link = Get-LinkState
        if ($link.Healthy) { return $link }
        Start-Sleep -Seconds 2
    }
    return $link
}

function Write-UsbModeGuidance {
    param($Status)
    Write-Step ('USB mode is {0}. Choosing File transfer (with USB debugging on) adds USB internet; the selected mode was left unchanged.' -f (Get-Field $Status 'Usb' '(unknown)')) 'warn'
}

# ---------------------------------------------------------------------------
# Self-elevation with a structured result file
# ---------------------------------------------------------------------------

function Get-PwshExe {
    $candidate = Join-Path $PSHOME 'pwsh.exe'
    if (Test-Path -LiteralPath $candidate) { return $candidate }
    $onPath = Get-Command pwsh.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    throw 'pwsh.exe not found; cannot relaunch elevated.'
}

# ShellExecute's RunAs verb waits for consent. The desktop's GUI remains
# responsive while its worker waits. Unlike the legacy CLI path, the desktop
# never releases its operation lock while a UAC prompt could still launch a
# delayed write. Add-Type on PowerShell 7 compiles this helper in-process.
function Start-ElevatedProcess {
    param(
        [Parameter(Mandatory = $true)][string[]]$Command,
        [int]$TimeoutSeconds = 60
    )
    if (-not ('Usbnet.Elevation' -as [type])) {
        Add-Type -TypeDefinition @'
namespace Usbnet {
    public static class Elevation {
        public static System.Diagnostics.Process StartElevated(string[] command) {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = command[0];
            psi.UseShellExecute = true;
            psi.Verb = "RunAs";
            for (int i = 1; i < command.Length; i++) { psi.ArgumentList.Add(command[i]); }
            return System.Diagnostics.Process.Start(psi);
        }
        public static System.Threading.Tasks.Task<System.Diagnostics.Process> StartElevatedAsync(string[] command) {
            return System.Threading.Tasks.Task.Run(() => StartElevated(command));
        }
    }
}
'@
    }
    $task = [Usbnet.Elevation]::StartElevatedAsync($Command)
    if ($TimeoutSeconds -le 0) { return $task.GetAwaiter().GetResult() }
    if (-not $task.Wait($TimeoutSeconds * 1000)) { return $null }
    return $task.Result
}

function Read-ElevatedResult {
    param([Parameter(Mandatory = $true)][string]$Path)
    return (Read-JsonFile -Path $Path -What 'The elevated child result file')
}

# Runs the privileged portion and reads its structured result. The desktop
# uses a WinExe broker (not RunAs pwsh) and waits to completion to preserve
# mutual exclusion; legacy CLI callers retain their original timeouts.
function Invoke-ElevatedOp {
    param([Parameter(Mandatory = $true)][string]$Op)

    # Already elevated: run the work in this process and surface its failure
    # directly. There is no recursive elevation.
    if (Test-Elevated) {
        $inline = Run-ElevatedWork -Op $Op
        if ((Get-Field -Object $inline -Name 'Ok' -Default $false) -ne $true) {
            throw ('{0} failed: {1}' -f $Op, (Get-Field -Object $inline -Name 'Error' -Default 'no reason reported'))
        }
        return $inline
    }

    if ($Unattended) {
        throw 'Windows ICS needs administrator repair. No UAC was requested at login. Open Tablet USB Internet and click Start / Repair.'
    }

    # GUID path under TEMP: the child creates a new one every run, so nothing
    # pre-existing is ever overwritten or deleted.
    $resultFile = Join-Path $env:TEMP ('usbnet-elev-{0}-{1}.json' -f $Op, [Guid]::NewGuid().ToString('N'))
    $elevationTimeout = 60
    if ($Desktop) {
        if ($Op -ne 'RepairIcs' -or -not (Test-Path -LiteralPath $DesktopExe -PathType Leaf)) {
            throw 'The desktop ICS repair broker (bin\TabletUsb.exe) is missing or the operation is not supported.'
        }
        $command = @($DesktopExe, '--elevated', $Op, '--result', $resultFile)
        $elevationTimeout = 0
    }
    else {
        $command = @(
            (Get-PwshExe),
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath,
            '-Action', 'status', '-Quiet',
            '-ElevatedOp', $Op,
            '-ElevatedResultFile', $resultFile
        )
    }
    # Keep adapter selection tied to the same tablet in the elevated child.
    if ($script:DeviceSerial) {
        $serialFlag = if ($Desktop) { '--serial' } else { '-Serial' }
        $command += @($serialFlag, $script:DeviceSerial)
    }

    $process = $null
    $consumed = $false
    try {
        $process = Start-ElevatedProcess -Command $command -TimeoutSeconds $elevationTimeout
        if ($null -eq $process) {
            throw ('The UAC prompt for "{0}" was not answered within 60 seconds, so nothing was changed.' -f $Op)
        }

        # The child publishes atomically (temp file, then rename over the final
        # name), so the final name is either absent or a complete result.
        # The desktop keeps its mutex through process exit, not just the result
        # publication. Do not terminate a service write to satisfy a deadline.
        if ($Desktop) { $process.WaitForExit() }
        $deadline = (Get-Date).AddSeconds(30)
        $result = $null
        while ((Get-Date) -lt $deadline -and $null -eq $result) {
            if (Test-Path -LiteralPath $resultFile) {
                $result = Read-ElevatedResult -Path $resultFile
                break
            }
            $process.Refresh()
            if ($process.HasExited) { break }
            Start-Sleep -Milliseconds 400
        }
        # The result may have landed in the same instant the child exited.
        if ($null -eq $result -and (Test-Path -LiteralPath $resultFile)) {
            $result = Read-ElevatedResult -Path $resultFile
        }
        if ($null -eq $result) {
            $exitText = 'still running'
            try { $process.Refresh(); if ($process.HasExited) { $exitText = ('exit code {0}' -f $process.ExitCode) } } catch { }
            $waitText = if ($Desktop) { '' } else { ' within 30 seconds' }
            throw ('The elevated operation "{0}" returned no result{1} ({2}). Expected result file: {3}.' -f $Op, $waitText, $exitText, $resultFile)
        }
        $consumed = $true
        if ((Get-Field -Object $result -Name 'Ok' -Default $false) -ne $true) {
            throw ('{0} failed: {1}' -f $Op, (Get-Field -Object $result -Name 'Error' -Default 'no reason reported'))
        }
        return $result
    }
    finally {
        if ($process) { $process.Dispose() }
        # Only the file this run consumed is removed. An unconsumed result (a
        # timeout) is kept so its outcome can still be inspected.
        if ($consumed) {
            try { Remove-Item -LiteralPath $resultFile -Force -ErrorAction SilentlyContinue } catch { }
        }
    }
}

# The operations the elevated (or already-elevated) child can perform. Each
# returns a result object; a throw is converted into {Ok=$false Error=...}.
function Run-ElevatedWork {
    param([Parameter(Mandatory = $true)][string]$Op)
    try {
        switch ($Op) {
            'RepairIcs' {
                $adapter = Get-TabletAdapter
                if (-not $adapter) { throw 'No uniquely identified tablet NCM adapter is present to bind ICS to.' }
                $text = Repair-IcsBinding -Adapter $adapter
                return @{ Ok = $true; Message = $text }
            }
            'SetPersist' {
                $text = Set-PersistConnection -Enable
                return @{ Ok = $true; Message = $text }
            }
            'RestorePersist' {
                $text = Restore-PersistConnection
                return @{ Ok = $true; Message = $text }
            }
            default { throw ('Unknown elevated operation "{0}".' -f $Op) }
        }
    }
    catch {
        return @{ Ok = $false; Error = $_.Exception.Message }
    }
}

# ---------------------------------------------------------------------------
# Owned ICS persistence settings
#
# Install enables two machine-wide settings and records only what it changed,
# so uninstall can undo its own work:
#   * HKLM ...\SharedAccess\EnableRebootPersistConnection = DWORD 1
#   * SharedAccess service start mode = Automatic
# The record lives in the user profile (%LOCALAPPDATA%), which an elevated
# consent run shares because UAC keeps the same user. The FIRST snapshot wins:
# a reinstall must not overwrite the pre-existing state with values this tool
# already changed. Restore only touches a field whose current value is still
# what this tool set, so a later external change is never clobbered.
# ---------------------------------------------------------------------------

$PersistRegPath = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\SharedAccess'
$PersistValueName = 'EnableRebootPersistConnection'
$PersistValueWeSet = 1
$PersistStartModeWeSet = 'Automatic'

# Reads the current state of both fields without assuming either exists.
function Get-PersistState {
    $existed = $false
    $value = $null
    $kind = ''
    if (Test-Path -LiteralPath $PersistRegPath) {
        $key = Get-Item -LiteralPath $PersistRegPath
        if (@($key.GetValueNames()) -contains $PersistValueName) {
            $existed = $true
            $value = $key.GetValue($PersistValueName)
            $kind = [string]$key.GetValueKind($PersistValueName)
        }
    }
    $service = Get-CimInstance Win32_Service -Filter "Name = 'SharedAccess'" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    $startMode = ''
    if ($service) { $startMode = [string](Get-Field -Object $service -Name 'StartMode' -Default '') }
    return [pscustomobject]@{
        RebootPersistExisted  = $existed
        RebootPersistValue    = $value
        RebootPersistKind     = $kind
        SharedAccessStartMode = $startMode
    }
}

# WMI reports service start modes as Auto/Manual/Disabled; Set-Service wants
# Automatic/Manual/Disabled. Anything else is passed through unchanged.
function ConvertTo-ServiceStartupType {
    param([string]$StartMode)
    switch ([string]$StartMode) {
        'Auto'     { return 'Automatic' }
        'Automatic' { return 'Automatic' }
        'Manual'   { return 'Manual' }
        'Disabled' { return 'Disabled' }
        default    { return $StartMode }
    }
}

function Set-PersistConnection {
    param([switch]$Enable)
    if (-not (Test-Elevated)) {
        throw 'Enabling ICS persistence needs administrator rights (UAC was declined).'
    }

    if (-not (Test-Path -LiteralPath $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }

    # Snapshot BEFORE any mutation, and keep an existing record so a reinstall
    # never overwrites the true pre-existing state with our own values.
    if (-not (Test-Path -LiteralPath $OwnershipFile)) {
        $record = Get-PersistState | ConvertTo-Json -Compress
        Set-Content -LiteralPath $OwnershipFile -Value $record -Encoding ascii
    }

    # Refuse rather than coerce a value whose registry type this tool does not
    # own; the record would then be unable to restore it faithfully.
    $current = Get-PersistState
    if ($current.RebootPersistExisted -and $current.RebootPersistKind -ne 'DWord') {
        throw ('{0}\{1} already exists with registry type {2}; this tool only sets and restores a DWord, so it was left untouched.' -f $PersistRegPath, $PersistValueName, $current.RebootPersistKind)
    }
    if (-not (Test-Path -LiteralPath $PersistRegPath)) {
        New-Item -Path $PersistRegPath -Force | Out-Null
    }
    New-ItemProperty -LiteralPath $PersistRegPath -Name $PersistValueName -Value $PersistValueWeSet -PropertyType DWord -Force | Out-Null

    # Set the start type before starting the service, so a Disabled service is
    # still brought up.
    Set-Service -Name 'SharedAccess' -StartupType Automatic
    Start-Service -Name 'SharedAccess' -ErrorAction SilentlyContinue | Out-Null

    return ('Enabled ICS reboot persistence ({0}=DWord {1}, SharedAccess {2}); prior state recorded in {3}.' -f $PersistValueName, $PersistValueWeSet, $PersistStartModeWeSet, $OwnershipFile)
}

# Restores only fields whose current value is still the one this tool set. A
# field someone else changed after the install is reported and left alone.
function Restore-PersistConnection {
    if (-not (Test-Elevated)) {
        throw 'Restoring ICS persistence needs administrator rights (UAC was declined).'
    }
    if (-not (Test-Path -LiteralPath $OwnershipFile)) {
        return 'No persistence changes were recorded as owned by this tool, so nothing was touched.'
    }
    $record = Read-JsonFile -Path $OwnershipFile -What 'The persistence ownership record'
    $current = Get-PersistState
    $notes = @()

    $existedBefore = [bool](Get-Field -Object $record -Name 'RebootPersistExisted' -Default $false)
    $weSetValue = ($null -ne (Get-Field -Object $record -Name 'RebootPersistValue' -Default $null))
    $currentIsOurs = ($current.RebootPersistExisted -and $current.RebootPersistKind -eq 'DWord' -and ([int]$current.RebootPersistValue -eq $PersistValueWeSet))
    if (-not $existedBefore -or $weSetValue) {
        if ($currentIsOurs) {
            $kind = [string](Get-Field -Object $record -Name 'RebootPersistKind' -Default '')
            if (-not $existedBefore) {
                Remove-ItemProperty -LiteralPath $PersistRegPath -Name $PersistValueName -ErrorAction SilentlyContinue
                $notes += ('removed {0} (it did not exist before this install)' -f $PersistValueName)
            }
            elseif ($kind -eq 'DWord') {
                $priorValue = [int](Get-Field -Object $record -Name 'RebootPersistValue' -Default 0)
                New-ItemProperty -LiteralPath $PersistRegPath -Name $PersistValueName -Value $priorValue -PropertyType DWord -Force | Out-Null
                $notes += ('restored {0} to DWord {1}' -f $PersistValueName, $priorValue)
            }
            else {
                $notes += ('left {0} alone: the record holds registry type {1}, which this tool does not restore' -f $PersistValueName, $kind)
            }
        }
        elseif ($current.RebootPersistExisted) {
            $notes += ('left {0} alone: its current value is not the one this tool set' -f $PersistValueName)
        }
    }

    $recordedMode = ([string](Get-Field -Object $record -Name 'SharedAccessStartMode' -Default '')).Trim()
    if ($recordedMode -ne '') {
        if ($current.SharedAccessStartMode -eq $PersistStartModeWeSet) {
            Set-Service -Name 'SharedAccess' -StartupType (ConvertTo-ServiceStartupType -StartMode $recordedMode)
            $notes += ('restored the SharedAccess start mode to {0}' -f $recordedMode)
        }
        elseif ($current.SharedAccessStartMode -ne '') {
            $notes += ('left the SharedAccess start mode ({0}) alone: it is not the one this tool set' -f $current.SharedAccessStartMode)
        }
    }

    Remove-Item -LiteralPath $OwnershipFile -Force -ErrorAction SilentlyContinue
    if ($notes.Count -eq 0) { return 'Nothing this tool owned still matched, so no persistence setting was changed.' }
    return ('Restored the persistence settings this tool owned: {0}. Preexisting ICS sharing was left untouched.' -f ($notes -join '; '))
}

# ---------------------------------------------------------------------------
# Module zip build (root entries, LF separators/newlines)
# ---------------------------------------------------------------------------

# Android shell scripts must keep LF newlines once they land on the device, so
# text entries are normalised to LF while they are zipped. Binary entries are
# copied byte-for-byte. Entry names use forward slashes under the module root.
function Build-Zip {
    if (Test-Path -LiteralPath $Zip) { Remove-Item -LiteralPath $Zip -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $fs = [System.IO.File]::Open($Zip, [System.IO.FileMode]::CreateNew)
    try {
        $za = [System.IO.Compression.ZipArchive]::new($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            Get-ChildItem $Module -File -Recurse | ForEach-Object {
                $rel = $_.FullName.Substring($Module.Length + 1).Replace('\', '/')
                $entry = $za.CreateEntry($rel, [System.IO.Compression.CompressionLevel]::Optimal)
                $dst = $entry.Open()
                try {
                    $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
                    if ($bytes -notcontains 0) {
                        # Text: LF newlines only.
                        $text = [System.Text.Encoding]::UTF8.GetString($bytes)
                        $text = $text -replace "`r`n", "`n"
                        $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
                    }
                    $dst.Write($bytes, 0, $bytes.Length)
                }
                finally { $dst.Dispose() }
            }
        }
        finally { $za.Dispose() }
    }
    finally { $fs.Dispose() }
}

function Get-MagiskInstallOutput {
    return (Invoke-Root -Command ('magisk --install-module {0}' -f $DeviceZipPath))
}

# ---------------------------------------------------------------------------
# Actions
# ---------------------------------------------------------------------------

function Invoke-Install {
    if (-not (Wait-Device -TimeoutSeconds 30)) { throw (Get-NoDeviceMessage) }
    if (-not (Test-Root)) { throw 'Root (su) was refused. Grant the shell root access in Magisk, then re-run.' }

    Build-Zip
    Write-Step ('Installing {0} on {1}...' -f $Zip, $script:DeviceSerial)
    try {
        $pushOut = Invoke-Adb -AdbArgs @('push', $Zip, $DeviceZipPath) -TimeoutSeconds 120
        Write-Step ($pushOut -replace "`r", '')
        if ($pushOut -notmatch "\d+ file.*pushed") {
            throw 'The module zip may not have pushed cleanly above; check the adb output.'
        }

        $installOut = Get-MagiskInstallOutput
        Write-Step ($installOut -replace "`r", '')
        if ($installOut -match '(?im)^\s*!\s*(installation failed|unable to|invalid|failed)') {
            throw ('Magisk reported an installation error: {0}' -f ($installOut -replace "`r", ' '))
        }
        # Magisk stages the module under modules_update for the next boot. Verify
        # the staging succeeded before claiming success. /data/adb is root-only,
        # so this check deliberately runs through su.
        $staged = Get-LastLine (Invoke-Root -Command ('test -f {0}/module.prop && echo staged || echo missing' -f $ModuleStagedDir))
        if ($staged -ne 'staged') {
            throw 'Magisk did not leave a staged module under modules_update. It is not installed; see the output above.'
        }
        Write-Step 'Module staged. Activating it now without a reboot.' 'ok'

        # restart from the STAGED copy: the live copy is still the previous
        # version until the next reboot, so the staged path is the only way to
        # run the newly installed code now.
        $null = Invoke-ModuleScript -Subcommand 'restart' -Staged
    }
    finally {
        # The device-side zip is a bootstrap artefact: remove it whether the
        # install succeeded or not, so the tablet is left as found. The local
        # build output is kept for inspection.
        try { $null = Invoke-Root -Command ('rm -f {0}' -f $DeviceZipPath) } catch { }
    }

    # Owned persistence: reboot-persist DWORD + SharedAccess Automatic, with
    # the prior values snapshotted for uninstall.
    $persistOk = $true
    try {
        Invoke-ElevatedOp -Op 'SetPersist' | Out-Null
        Write-Step 'ICS reboot persistence enabled.' 'ok'
    }
    catch {
        $persistOk = $false
        Write-Step ('ICS reboot persistence was not enabled: {0}' -f $_.Exception.Message) 'warn'
    }

    # Restart may still be re-enumerating while persistence is being set.
    $adapter = $null
    $deadlineAdapter = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadlineAdapter) {
        try { $status = Get-ModuleStatus } catch { $status = $null }
        $adapter = Get-TabletAdapter
        if ($adapter -and $adapter.Status -eq 'Up') { break }
        Start-Sleep -Milliseconds 700
    }
    if ($adapter) { $null = Repair-IcsIfNeeded -Adapter $adapter }
    $link = Wait-LinkHealthy -TimeoutSeconds 45
    if (-not $link.Healthy) {
        Write-Step 'USB internet is not healthy: live state=up, File transfer, NCM, Android validation/default/NOT_VPN/IPv4 and the PC gateway are all required.' 'fail'
        return 1
    }
    Write-Step 'USB internet is ready; File transfer and debugging are kept.' 'ok'
    if (-not $persistOk) {
        # The link works, but the installation is incomplete: it will not
        # survive a reboot without the persistence settings.
        Write-Step 'Installation is partial: the link works now but ICS persistence is not set, so USB internet will not survive a reboot.' 'fail'
        return 1
    }
    return 0
}

function Invoke-Status {
    Write-Step ('Module public status: {0}' -f $DeviceStatusPath)
    $status = Get-ModuleStatus
    $link = Get-LinkState -ModuleStatus $status
    $net = $link.Net
    $adapterText = '(absent or ambiguous)'
    if ($link.Adapter) { $adapterText = '{0} / {1} / {2}' -f $link.Adapter.Name, $link.Adapter.InterfaceDescription, $link.Adapter.Status }
    $gatewayText = if (-not $link.PrivateAddress) { '(none, ICS private side missing)' }
        elseif ($link.DhcpServing) { '{0} (DHCP serving)' -f $link.PrivateAddress }
        else { '{0} (ICS not serving DHCP)' -f $link.PrivateAddress }
    Write-Host ''
    Write-Host '  Tablet USB Internet' -ForegroundColor Cyan
    Write-Host ('  module state        {0} (pid live={1}, boot live={2})' -f $status.State, $status.PidLive, $status.BootLive)
    Write-Host ('  File transfer kept (mtp) {0}' -f $status.Mtp)
    Write-Host ('  USB internet member (net) {0}' -f $status.Net)
    Write-Host ('  usb mode            {0}' -f $status.Usb)
    Write-Host ('  module if/addr      {0} {1}' -f $status.Interface, $status.Address)
    Write-Host ('  serial/boot         {0} / {1}' -f $status.SerialNo, $status.Boot)
    Write-Host ('  pc adapter          {0}' -f $adapterText)
    Write-Host ('  pc gateway          {0}' -f $gatewayText)
    Write-Host ('  android             if={0} validated={1} default={2} notVpn={3} vpnActive={4} address={5}' -f $net.Interface, $net.Validated, $net.IsDefault, $net.NotVpn, $net.VpnActive, $net.Address)
    Write-Host ''
    if ($status.Mtp -eq '0' -or $status.State -eq 'manual') { Write-UsbModeGuidance $status; return 1 }
    if ($link.Healthy) { Write-Step 'USB internet is healthy; File transfer and debugging are kept.' 'ok'; return 0 }
    Write-Step 'USB internet is not healthy: live state=up, File transfer, NCM, Android validation/default/NOT_VPN/IPv4 and the PC gateway are all required.' 'fail'
    return 1
}

# Raises UAC only when ICS is actually not serving: either the private
# address is missing or SharedAccess has no DHCP listener on it. Failures are
# reported, not thrown, because the caller still verifies the link end to end.
function Repair-IcsIfNeeded {
    param([Parameter(Mandatory = $true)]$Adapter)
    $privateAddress = Get-IcsPrivateAddress -Adapter $Adapter
    if ($privateAddress -and (Test-IcsDhcpServing)) { return $true }
    if ($privateAddress) { Write-Step 'ICS is bound but not serving DHCP on 192.168.137.1; rebuilding Windows ICS.' }
    else { Write-Step 'The tablet NCM adapter has no ICS private address; binding Windows ICS.' }
    try {
        $result = Invoke-ElevatedOp -Op 'RepairIcs'
        Write-Step ([string](Get-Field $result 'Message' 'ICS binding repaired.'))
        return $true
    }
    catch {
        Write-Step ('Windows ICS binding could not be repaired: {0}' -f $_.Exception.Message) 'warn'
        return $false
    }
}

# Healthy repair needs neither root nor UAC. Never request a mode change.
# Order: Windows ICS first, because a dead DHCP server is fixed without touching
# the cable; the tablet member is rebuilt only if the link is still unhealthy
# afterwards, so an ICS-only fault does not re-enumerate MTP/ADB.
function Invoke-Repair {
    if (-not (Wait-Device -TimeoutSeconds 30)) { throw (Get-NoDeviceMessage) }
    $status = Get-ModuleStatus
    $initial = Get-LinkState -ModuleStatus $status
    if ($initial.Healthy) {
        Write-Step 'USB internet is already healthy; File transfer and debugging are kept. Nothing to repair.' 'ok'
        return 0
    }
    if ($status.Usb -ne 'mtp,adb') { Write-UsbModeGuidance $status; return 1 }

    $icsAttemptFailed = $false
    $adapter = $initial.Adapter
    if ($adapter -and $adapter.Status -eq 'Up' -and -not $initial.DhcpServing) {
        if (Repair-IcsIfNeeded -Adapter $adapter) {
            # The tablet's DHCP client backs off for minutes after unanswered
            # DISCOVERs; a member rebuild restarts provisioning immediately.
            Write-Step 'ICS repaired; rebuilding the NCM member so the tablet re-requests its lease.'
        }
        else { $icsAttemptFailed = $true }
    }
    # A healthy Windows side is a no-op. If this attempt already reported
    # that credentials are required/declined, don't request them twice.
    Write-Step 'Requesting repair of the NCM member without changing USB mode.'
    $null = Invoke-ModuleScript -Subcommand 'repair'
    $adapter = $null
    $deadlineAdapter = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadlineAdapter) {
        # The status poll tolerates the brief adb reconnect during NCM rebuild.
        try { $status = Get-ModuleStatus } catch { $status = $null }
        $adapter = Get-TabletAdapter
        if ($adapter -and $adapter.Status -eq 'Up') { break }
        Start-Sleep -Milliseconds 700
    }
    if (-not $adapter -or $adapter.Status -ne 'Up') {
        Write-Step 'The tablet NCM adapter did not become Up within 30 seconds.' 'fail'
        return 1
    }
    if (-not $icsAttemptFailed) { $null = Repair-IcsIfNeeded -Adapter $adapter }
    $link = Wait-LinkHealthy -TimeoutSeconds 45
    if (-not $link.Healthy) {
        Write-Step 'Repair ran, but USB internet is not healthy with File transfer and the NCM member present.' 'fail'
        return 1
    }
    Write-Step 'USB internet is repaired; File transfer and debugging are kept.' 'ok'
    return 0
}

function Invoke-Stop {
    if (-not (Wait-Device -TimeoutSeconds 30)) { throw (Get-NoDeviceMessage) }
    $before = Get-ModuleStatus
    # Do not claim File transfer/debugging were kept when they were already off.
    if ($before.Usb -ne 'mtp,adb' -or $before.Mtp -ne '1') { Write-UsbModeGuidance $before; return 1 }
    $usbBefore = $before.Usb
    if (-not (Test-Root)) { throw 'Root (su) was refused, so USB internet cannot be paused.' }
    $null = Invoke-ModuleScript -Subcommand 'pause'
    Write-Step 'Pause queued; waiting for USB internet removal with the USB mode unchanged.'
    $deadline = (Get-Date).AddSeconds(30)
    $observed = '(unread)'
    while ((Get-Date) -lt $deadline) {
        try {
            $status = Get-ModuleStatus
            $observed = $status.Raw
            if ($status.State -eq 'paused' -and $status.Net -eq '0' -and $status.Usb -eq $usbBefore -and
                $status.Mtp -eq '1' -and $status.PidLive -and $status.BootLive) {
                Write-Step 'USB internet paused for this cable session; File transfer and debugging kept.' 'ok'
                return 0
            }
        }
        catch { $observed = ('(status unreadable: {0})' -f $_.Exception.Message) }
        Start-Sleep -Milliseconds 700
    }
    Write-Step ('Pause was not confirmed within 30 seconds; expected state=paused net=0 usb={0}. Observed: {1}' -f $usbBefore, $observed) 'fail'
    return 1
}

function Invoke-Uninstall {
    if (-not (Wait-Device -TimeoutSeconds 30)) { throw (Get-NoDeviceMessage) }
    if (-not (Test-Root)) { throw 'Root (su) was refused, so the module cannot be marked for removal.' }

    $removeOut = Invoke-ModuleScript -Subcommand 'remove'
    # remove is queued detached, so the command returning is only "accepted".
    # The real success evidence is the module publishing state=off below; a
    # root refusal surfaces as a non-zero adb exit and is thrown by Invoke-Adb.
    if ($removeOut -match 'did not stop') {
        throw ('The module daemon did not stop: {0}' -f ($removeOut -replace "`r", ' '))
    }
    Write-Step 'Removal accepted; waiting for the module to publish state=off.'

    # The removal is detached, so the queued work is confirmed against the
    # public status. Removal does not always re-enumerate USB, so a missing
    # device is handled by reconnecting rather than treated as failure.
    if (-not (Wait-Device -TimeoutSeconds 30)) {
        Write-Step 'The tablet did not come back on adb; cannot confirm the removal state.' 'warn'
    }
    $deadline = (Get-Date).AddSeconds(45)
    $off = $false
    $lastState = '(unread)'
    while ((Get-Date) -lt $deadline) {
        try {
            $status = Get-ModuleStatus
            $lastState = $status.Raw
            # state=off is only published after the member is detached, so it
            # already implies net=0. BootLive rejects a stale off from a prior
            # boot. USB mode is never asserted: uninstall must not depend on the
            # user being in File transfer at removal time.
            if ($status.State -eq 'off' -and $status.Net -eq '0' -and $status.BootLive) { $off = $true; break }
        }
        catch {
            $lastState = ('(status unreadable: {0})' -f $_.Exception.Message)
        }
        Start-Sleep -Seconds 2
    }
    if (-not $off) {
        throw ('Removal was not confirmed as state=off (net=0, current boot) within 45 seconds (last seen: {0}).' -f $lastState)
    }
    Write-Step 'USB internet is removed and File transfer is kept; module is off and Magisk deletes it at the next reboot.' 'ok'

    # Restore only the persistence settings this installer owned. The ICS
    # binding, the user's shortcuts and any preexisting share are untouched.
    if (Test-Path -LiteralPath $OwnershipFile) {
        # Invoke-ElevatedOp runs inline when already elevated and raises UAC
        # otherwise; a failure to restore is a partial uninstall, so it is
        # reported through the exit code rather than swallowed.
        try {
            $result = Invoke-ElevatedOp -Op 'RestorePersist'
            Write-Step ([string](Get-Field -Object $result -Name 'Message' -Default 'Restored owned persistence settings.')) 'ok'
        }
        catch {
            Write-Step ('The module is removed, but owned persistence settings were not restored: {0}' -f $_.Exception.Message) 'fail'
            return 1
        }
    }
    else {
        Write-Step 'No owned persistence changes were recorded; leaving preexisting settings untouched.'
    }
    return 0
}

# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

$script:DeviceSerial = $Serial

# Publishes the elevated child's result atomically: the parent polls for the
# final name, so it must never observe a half-written file. A private temp name
# is filled first and then renamed over the target (rename is atomic on NTFS).
function Write-ElevatedResult {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Result
    )
    $tempPath = '{0}.{1}.tmp' -f $Path, [Guid]::NewGuid().ToString('N')
    try {
        $json = $Result | ConvertTo-Json -Compress
        Set-Content -LiteralPath $tempPath -Value $json -Encoding utf8
        Move-Item -LiteralPath $tempPath -Destination $Path -Force
    }
    finally {
        Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
    }
}

# Internal elevated path: this run resolves the operation and publishes its
# structured result, then exits. It never calls Invoke-ElevatedOp, so there is
# no recursive elevation.
if ($ElevatedOp) {
    if (-not (Test-Elevated)) {
        # The user cancelled the UAC prompt or the elevation did not stick.
        $failure = @{ Ok = $false; Error = 'The elevated run is not actually elevated (UAC was declined).' }
        try { Write-ElevatedResult -Path $ElevatedResultFile -Result $failure }
        catch { }
        exit 1
    }
    $result = Run-ElevatedWork -Op $ElevatedOp
    if ($null -eq $result) {
        $result = @{ Ok = $false; Error = ('Unknown elevated operation: ' + $ElevatedOp) }
    }
    Write-ElevatedResult -Path $ElevatedResultFile -Result $result
    if ((Get-Field -Object $result -Name 'Ok' -Default $false) -ne $true) { exit 1 }
    exit 0
}

if (-not (Test-Path -LiteralPath $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }

try {
    $code = switch ($Action) {
        'install'   { Invoke-Install }
        'status'    { Invoke-Status }
        'repair'    { Invoke-Repair }
        'stop'      { Invoke-Stop }
        'uninstall' { Invoke-Uninstall }
    }
    exit [int]$code
}
catch {
    Write-Step $_.Exception.Message 'fail'
    exit 1
}