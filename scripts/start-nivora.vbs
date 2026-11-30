Option Explicit
' Keep Desktop and Startup shortcuts created by older versions working after a Git update.
Dim files, shell, launcher, command, args, mode
Set files = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")
launcher = files.BuildPath(files.GetParentFolderName(WScript.ScriptFullName), "start-kiro.vbs")
command = WScript.Arguments(0)
If Not files.FileExists(command) Then command = files.BuildPath(files.GetParentFolderName(command), "Start-KIRO.cmd")
mode = ""
If WScript.Arguments.Count > 2 Then mode = " " & WScript.Arguments(2)
args = Chr(34) & launcher & Chr(34) & " " & Chr(34) & command & Chr(34) & " " & WScript.Arguments(1) & mode
WScript.Quit shell.Run("wscript.exe " & args, 0, True)
