param(
  [Parameter(Mandatory = $true)]
  [Alias('Pid')]
  [int] $TargetPid,

  [Parameter(Mandatory = $true)]
  [string] $Text,

  [switch] $NoEnter
)

$ErrorActionPreference = 'Stop'

$source = @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class ConsoleInputWriter
{
    private const int STD_INPUT_HANDLE = -10;
    private const ushort KEY_EVENT = 0x0001;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteConsoleInput(
        IntPtr hConsoleInput,
        INPUT_RECORD[] lpBuffer,
        uint nLength,
        out uint lpNumberOfEventsWritten
    );

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct KEY_EVENT_RECORD
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool bKeyDown;
        public ushort wRepeatCount;
        public ushort wVirtualKeyCode;
        public ushort wVirtualScanCode;
        public char UnicodeChar;
        public uint dwControlKeyState;
    }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
    public struct INPUT_RECORD
    {
        [FieldOffset(0)]
        public ushort EventType;

        [FieldOffset(4)]
        public KEY_EVENT_RECORD KeyEvent;
    }

    private static INPUT_RECORD Key(char ch, bool down)
    {
        return new INPUT_RECORD
        {
            EventType = KEY_EVENT,
            KeyEvent = new KEY_EVENT_RECORD
            {
                bKeyDown = down,
                wRepeatCount = 1,
                wVirtualKeyCode = 0,
                wVirtualScanCode = 0,
                UnicodeChar = ch,
                dwControlKeyState = 0
            }
        };
    }

    public static void Send(uint pid, string text)
    {
        FreeConsole();
        if (!AttachConsole(pid))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, "AttachConsole failed win32=" + err);
        }

        try
        {
            IntPtr input = CreateFile(
                "CONIN$",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero
            );
            if (input == IntPtr.Zero || input == new IntPtr(-1))
            {
                input = GetStdHandle(STD_INPUT_HANDLE);
            }
            if (input == IntPtr.Zero || input == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "Open CONIN$ failed win32=" + err);
            }

            char[] chars = text.ToCharArray();
            INPUT_RECORD[] records = new INPUT_RECORD[chars.Length * 2];
            int i = 0;
            foreach (char ch in chars)
            {
                records[i++] = Key(ch, true);
                records[i++] = Key(ch, false);
            }

            uint written;
            if (!WriteConsoleInput(input, records, (uint)records.Length, out written))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "WriteConsoleInput failed win32=" + err);
            }
            if (written != records.Length)
            {
                throw new Exception("Only wrote " + written + " of " + records.Length + " console input records");
            }
            CloseHandle(input);
        }
        finally
        {
            FreeConsole();
        }
    }
}
"@

Add-Type -TypeDefinition $source

$payload = $Text
if (-not $NoEnter) {
  $payload += "`r"
}

[ConsoleInputWriter]::Send([uint32] $TargetPid, $payload)
Write-Output "ok"
