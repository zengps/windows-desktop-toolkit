' Start omp-monitor with no visible window.
'
' 2026-09-03: every absolute path is now derived from this script's own location
' (WScript.ScriptFullName), so the whole directory can be moved without editing
' the launcher. Only node.exe stays absolute -- it is a genuinely external
' dependency, and OmpMonitor.cs pre-checks the same literal.
'
' Both monitors use the same restricted Magpie gateway key.
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
appRoot = fso.GetParentFolderName(WScript.ScriptFullName)
nodeExe = "C:\Program Files\nodejs\node.exe"

sh.CurrentDirectory = appRoot
Set userEnv = sh.Environment("User")
Set processEnv = sh.Environment("Process")
processEnv("MAGPIE_MONITOR_JUDGE_API_KEY") = userEnv("MAGPIE_MONITOR_JUDGE_API_KEY")

' At logon give the tray app time to start. Manual launches pass 0.
Function IsMagpieReady()
  On Error Resume Next
  Dim req
  Set req = CreateObject("WinHttp.WinHttpRequest.5.1")
  req.SetTimeouts 1000, 1000, 1000, 1000
  req.SetProxy 1
  req.Open "GET", "http://127.0.0.1:13425/", False
  req.Send
  IsMagpieReady = (Err.Number = 0 And req.Status = 200)
  Err.Clear
  On Error GoTo 0
End Function

waitSeconds = 45
If WScript.Arguments.Count > 0 Then
  If IsNumeric(WScript.Arguments(0)) Then waitSeconds = CInt(WScript.Arguments(0))
End If

' A deadline in seconds, NOT an attempt count. Against a closed port each
' WinHttp attempt costs about 2s of TCP retry on top of the 1s sleep, so the old
' "For attempt = 1 To 45" loop waited up to 135s -- three times the number it
' advertised. Measured 2026-09-13: 2.018s per attempt against a dead port,
' 0.002s against a live one. Timer restarts at midnight, and a wrap just ends
' the wait early, which is the harmless direction.
deadline = Timer + waitSeconds
Do While Timer < deadline
  If IsMagpieReady() Then Exit Do
  WScript.Sleep 1000
Loop

sh.Run """" & nodeExe & """ """ & fso.BuildPath(appRoot, "monitor.js") & """", 0, False
