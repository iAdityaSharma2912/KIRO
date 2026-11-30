Option Explicit
Dim shell, command, code, mode
Set shell = CreateObject("WScript.Shell")
mode = "--desktop"
If WScript.Arguments.Count > 2 Then mode = WScript.Arguments(2)
command = Chr(34) & WScript.Arguments(0) & Chr(34) & " " & WScript.Arguments(1) & " " & mode
code = shell.Run(command, 0, True)
If code <> 0 And mode = "--desktop" Then MsgBox "Nivora could not start. Run Start-Nivora.cmd from the repository for details.", vbExclamation, "Nivora"
