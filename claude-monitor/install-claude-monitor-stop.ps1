# Normal-user packager; NEVER run a project script elevated. No mode changes
# machine state. -Review prints exactly what -Payload encodes (UTF-8/base64).
# For an actual install use the maintainer's SEPARATE pinned bootstrap: it
# runs this packager at normal privilege, checks the digest on the bytes in
# memory, then elevates only System32 Windows PowerShell with those bytes as
# inline code. Never get the expected registration digest from this folder.
[CmdletBinding(DefaultParameterSetName='Help')]
param([Parameter(ParameterSetName='Review')][switch]$Review,
      [Parameter(ParameterSetName='Payload')][switch]$Payload)
$ErrorActionPreference = 'Stop'
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
if ([Security.Principal.WindowsPrincipal]::new($id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Do not run the project installer elevated. Use the ordinary-user preview and independent pinned bootstrap.'
}
if (!$Review -and !$Payload) {
    'No action. Run -Review at normal privilege to inspect the fixed registration and inline stop action.'
    'Use -Payload to pass base64 DATA to the independently pinned registration command from the maintainer. Do not elevate this script or execute unchecked project output.'
    return
}
$source = [IO.File]::ReadAllBytes('D:\APP\claude-monitor\claude-monitor-stop.ps1')
$hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($source)).Replace('-','')
if ($hash -cne '27C7B3ABA76E7CF85D9E5263C64A39C80145CCD1E639D8501561C6D6C281BCDA') { throw 'Helper source differs from reviewed bytes.' }
$helper = [Text.Encoding]::ASCII.GetString($source).TrimEnd()
# The elevated block contains literals only: no project paths are accessed,
# no task values from a caller, no child process and no file staging/cleanup.
$registration = @'
$ErrorActionPreference = 'Stop'
$PSModuleAutoLoadingPreference = 'None'
$env:PSModulePath = 'C:\Windows\System32\WindowsPowerShell\v1.0\Modules'
$name = 'ClaudeMonitorLLM Stop'
$root = 'C:\Windows\System32'
$exe = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $id.User.Value
if ($sid -cne '__USER_SID__' -or ![Environment]::Is64BitProcess -or
    ![Security.Principal.WindowsPrincipal]::new($id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
    ![string]::Equals([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName, $exe, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Same user, elevated, native 64-bit System32 Windows PowerShell required.'
}
# Require system-owned, non-redirectable action/config, runtime and working
# directories. Check each ancestor once. C:\ normally permits creating OTHER
# directories; never allow delete-child, ACL/owner change or file writes there.
$trusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
$checked = @{}
function Assert-ProtectedPath([string]$path) {
    if ($checked.ContainsKey($path)) { return }
    $parent = [IO.Path]::GetDirectoryName($path)
    if ($parent) { Assert-ProtectedPath $parent }
    $attr = [IO.File]::GetAttributes($path)
    if ($attr -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point: $path" }
    $acl = if ($attr -band [IO.FileAttributes]::Directory) { [IO.Directory]::GetAccessControl($path) } else { [IO.File]::GetAccessControl($path) }
    $sd = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(),0)
    if ($sd.Owner.Value -notin $trusted -or $null -eq $sd.DiscretionaryAcl) { throw "Untrusted owner/DACL: $path" }
    $mask = 0x500d0156 # GA/GW, DELETE/WDAC/WOWNER, write-data/append/EA/attributes/delete-child
    if ($path -eq 'C:\') { $mask = $mask -bxor 4 }
    foreach ($ace in $sd.DiscretionaryAcl) {
        if (([int]$ace.AceFlags -band 8) -ne 0) { continue } # INHERIT_ONLY_ACE
        if ($ace -isnot [Security.AccessControl.QualifiedAce]) { throw "Unknown ACE: $path" }
        if ($ace.AceQualifier -eq 'AccessAllowed' -and $ace.SecurityIdentifier.Value -notin $trusted -and
            ($ace.AccessMask -band $mask)) { throw "Writable dependency/ancestor: $path" }
    }
    $checked[$path] = $true
}
foreach ($path in @($exe, "$exe.config", "$root\taskschd.dll", "$root\wbem\cimwin32.dll", [object].Assembly.Location,
    [Management.ManagementObject].Assembly.Location, [Management.Automation.PSObject].Assembly.Location,
    [Diagnostics.Process].Assembly.Location)) { Assert-ProtectedPath $path }
$actionSource = __ACTION_LITERAL__
$arguments = '-NoLogo -NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($actionSource))
$service = [Activator]::CreateInstance([type]::GetTypeFromCLSID([guid]'0F87369F-A4E5-4CFC-BD3E-73E6154572DD'))
$service.Connect()
$folder = $service.GetFolder('\')
$d = $service.NewTask(0)
$d.RegistrationInfo.URI = '\' + $name
$d.Principal.Id = 'User'
$d.Principal.UserId = $sid
$d.Principal.LogonType = 3 # INTERACTIVE_TOKEN, no saved credential
$d.Principal.RunLevel = 1  # HIGHEST
$d.Settings.AllowDemandStart = $true
$d.Settings.DisallowStartIfOnBatteries = $false
$d.Settings.StopIfGoingOnBatteries = $false
$d.Settings.MultipleInstances = 2 # IgnoreNew
$d.Settings.ExecutionTimeLimit = 'PT1M'
$d.Actions.Context = 'User'
$a = $d.Actions.Create(0)
$a.Path = $exe
$a.Arguments = $arguments
$a.WorkingDirectory = $root
# Prevent a filtered token of the same user from owning or editing the task.
$sddl = "O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;$sid)"
$d.RegistrationInfo.SecurityDescriptor = $sddl
function Assert-SameTask($task) {
    $actual = $task.Definition
    # Scheduler may resolve a SID to an account name. Normalize in MEMORY only.
    $account = $actual.Principal.UserId
    if ($account -cne $sid) {
        if ([Security.Principal.NTAccount]::new($account).Translate([Security.Principal.SecurityIdentifier]).Value -cne $sid) { throw 'Principal conflict.' }
        $actual.Principal.UserId = $sid
    }
    if ($actual.XmlText -cne $d.XmlText) { throw 'Existing task definition differs; no replacement.' }
    $wanted = [Security.AccessControl.RawSecurityDescriptor]::new($sddl).GetSddlForm('All')
    $found = [Security.AccessControl.RawSecurityDescriptor]::new($task.GetSecurityDescriptor(7)).GetSddlForm('All')
    # Task Scheduler adds the AutoInherited metadata flag to a protected DACL.
    # Ignore only that marker, not protection, ACE order, masks or principal.
    if ($found.Replace('D:PAI(', 'D:P(') -cne $wanted) { throw 'Existing task security differs; no replacement.' }
}
$task = $null
try { $task = $folder.GetTask($name) } catch {
    $e = $_.Exception.GetBaseException()
    if ($e.HResult -ne -2147024894) { throw } # HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) only
}
if ($null -ne $task) { Assert-SameTask $task; 'Already installed; unchanged.'; return }
# CREATE ONLY + DONT_ADD_PRINCIPAL_ACE + IGNORE_REGISTRATION_TRIGGERS.
# A racing registration fails; never update/delete/run, even on conflict.
$task = $folder.RegisterTaskDefinition($name, $d, 0x32, $sid, $null, 3, $sddl)
Assert-SameTask $task
'Registered ClaudeMonitorLLM Stop; not run.'
'@
# Insert a literal SINGLE-quoted here-string. Never interpolate action code.
$registration = $registration.Replace('__ACTION_LITERAL__', "@'`n" + $helper + "`nStop-ClaudeMonitor`n'@")
$registration = $registration.Replace('__USER_SID__',$id.User.Value)
if ($Review) { $registration } else { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($registration)) }
