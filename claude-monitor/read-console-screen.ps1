param(
  [Parameter(Mandatory = $true)]
  [Alias('Pid')]
  [int] $TargetPid,

  [Parameter(Mandatory = $true)]
  [string] $OutFile,

  [int] $Lines = 60
)

$ErrorActionPreference = 'Stop'

$source = @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class ConsoleScreenReader
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    public struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SMALL_RECT { public short Left; public short Top; public short Right; public short Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CONSOLE_SCREEN_BUFFER_INFO
    {
        public COORD dwSize;
        public COORD dwCursorPosition;
        public ushort wAttributes;
        public SMALL_RECT srWindow;
        public COORD dwMaximumWindowSize;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleScreenBufferInfo(IntPtr hConsoleOutput, out CONSOLE_SCREEN_BUFFER_INFO lpInfo);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ReadConsoleOutputCharacter(
        IntPtr hConsoleOutput, [Out] char[] lpCharacter, uint nLength,
        COORD dwReadCoord, out uint lpNumberOfCharsRead);

    public static string Read(uint pid, int lines)
    {
        FreeConsole();
        if (!AttachConsole(pid))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, "AttachConsole failed win32=" + err);
        }

        IntPtr outHandle = IntPtr.Zero;
        try
        {
            outHandle = CreateFile("CONOUT$", GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (outHandle == IntPtr.Zero || outHandle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "Open CONOUT$ failed win32=" + err);
            }

            CONSOLE_SCREEN_BUFFER_INFO info;
            if (!GetConsoleScreenBufferInfo(outHandle, out info))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "GetConsoleScreenBufferInfo failed win32=" + err);
            }

            int width = info.dwSize.X;
            int endRow = info.dwCursorPosition.Y;
            int startRow = endRow - lines + 1;
            if (startRow < 0) startRow = 0;

            StringBuilder sb = new StringBuilder();
            char[] buf = new char[width];
            for (int row = startRow; row <= endRow; row++)
            {
                COORD at = new COORD();
                at.X = 0;
                at.Y = (short)row;
                uint read;
                if (!ReadConsoleOutputCharacter(outHandle, buf, (uint)width, at, out read))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "ReadConsoleOutputCharacter failed at row " + row + " win32=" + err);
                }
                sb.AppendLine(new string(buf, 0, (int)read).TrimEnd());
            }
            sb.AppendLine("[[SCREENMETA]] bufW=" + info.dwSize.X + " bufH=" + info.dwSize.Y
                + " cursor=" + info.dwCursorPosition.X + "," + info.dwCursorPosition.Y
                + " win=" + info.srWindow.Left + "," + info.srWindow.Top + "," + info.srWindow.Right + "," + info.srWindow.Bottom);
            return sb.ToString();
        }
        finally
        {
            if (outHandle != IntPtr.Zero && outHandle != new IntPtr(-1)) CloseHandle(outHandle);
            FreeConsole();
        }
    }
}
"@

Add-Type -TypeDefinition $source

$text = [ConsoleScreenReader]::Read([uint32] $TargetPid, $Lines)
[System.IO.File]::WriteAllText($OutFile, $text, (New-Object System.Text.UTF8Encoding($false)))
