' Start the campus-net daemon with no console window.
'
' This file MUST stay pure ASCII: WScript parses .vbs as ANSI, so UTF-8
' Chinese comments become mojibake and the script fails to parse silently.
'
' pythonw.exe has no console of its own, so the hidden-window Run flag is
' belt and braces rather than the only thing keeping the window away.
Option Explicit
Dim shell, cmd
Set shell = CreateObject("WScript.Shell")
cmd = """D:\APP\Python\pythonw.exe"" """ & CreateObject("Scripting.FileSystemObject").BuildPath(CreateObject("Scripting.FileSystemObject").GetParentFolderName(WScript.ScriptFullName), "srun.py") & """ daemon"
' 0 = hidden window, False = do not wait
shell.Run cmd, 0, False
