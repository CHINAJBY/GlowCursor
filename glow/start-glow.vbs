' GlowCursor -- silent launcher (no console window).
' Uses Windows PowerShell 5.1 absolute path for System.Drawing compatibility.
Option Explicit

Dim fso, sh, here, ps1, psexe, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh  = CreateObject("WScript.Shell")

here = fso.GetParentFolderName(WScript.ScriptFullName)
ps1  = fso.BuildPath(here, "glow-overlay.ps1")

If Not fso.FileExists(ps1) Then
    MsgBox "GlowCursor: missing " & ps1, 16, "GlowCursor"
    WScript.Quit 9
End If

psexe = sh.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"
cmd = """" & psexe & """ -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & ps1 & """ -Quiet"

' 0 = hidden window, False = do not wait
sh.Run cmd, 0, False
