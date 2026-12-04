' GlowCursor -- launch the violet halo overlay with no console window.
'
' The overlay has to outlive the shell that starts it, and it must not flash a
' console on every logon. wscript running a hidden powershell does both: wscript
' itself is a GUI-subsystem host (no console ever appears), and the window style
' below keeps powershell hidden too.
'
' Stop it with stop-glow.ps1 (drops a stop file) or: taskkill /im powershell.exe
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

' Absolute path to powershell.exe: a detached WMI/Startup host has no reliable
' PATH, and PS 7 / .NET Core would break System.Drawing. Windows PowerShell 5.1
' is the only runtime this overlay is compiled against.
psexe = sh.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"
cmd = """" & psexe & """ -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & ps1 & """"

' 0 = hidden window, False = do not wait for it to exit
sh.Run cmd, 0, False
