<#
.SYNOPSIS
  Launch the halo overlay so it survives the shell (or agent) that started it.

.DESCRIPTION
  Two things have to be true for a background overlay to be useful:

  1. It must outlive its launcher. A plain Start-Process / WScript.Shell.Run child
     is still inside the caller's job object, and Windows tears the whole job
     down when the caller exits -- the overlay dies seconds after launch with no
     shutdown line in the log, which looks like a crash but is not.
     Win32_Process.Create spawns through the WMI service instead, so the new
     process belongs to no job of ours and keeps running.

  2. It must not flash a console. wscript is a GUI-subsystem host and the
     powershell it starts is launched with -WindowStyle Hidden, so nothing
     appears on screen.

  This script only handles (1); it is what the Startup shortcut and the agent
  both call.

.PARAMETER Install
  Also drop a shortcut into the per-user Startup folder so the overlay comes back
  at every logon. This is the difference between "it works right now" and "it is
  actually installed".

.PARAMETER Uninstall
  Remove that Startup shortcut.
#>
[CmdletBinding()]
param(
    [switch] $Install,
    [switch] $Uninstall,
    [switch] $Quiet
)

$ErrorActionPreference = 'Stop'

$scriptDir = $null
if ($PSScriptRoot) { $scriptDir = $PSScriptRoot }
elseif ($MyInvocation.MyCommand.Path) { $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
else { $scriptDir = (Get-Location).Path }

$vbs = Join-Path $scriptDir 'start-glow.vbs'
$ps1 = Join-Path $scriptDir 'glow-overlay.ps1'
$pidPath = Join-Path $scriptDir '_glow.pid'
$logPath = Join-Path $scriptDir '_glow.log'

$startupDir = [Environment]::GetFolderPath('Startup')
$lnkPath = Join-Path $startupDir 'GlowCursor.lnk'

if ($Uninstall) {
    if (Test-Path -LiteralPath $lnkPath) {
        Remove-Item -LiteralPath $lnkPath -Force
        Write-Host "GlowCursor: removed startup shortcut $lnkPath" -ForegroundColor Green
    } else {
        Write-Host 'GlowCursor: no startup shortcut to remove.' -ForegroundColor DarkGray
    }
    return
}

foreach ($f in @($vbs, $ps1)) {
    if (-not (Test-Path -LiteralPath $f)) { throw "GlowCursor: missing $f" }
}

if ($Install) {
    $sh = New-Object -ComObject WScript.Shell
    $lnk = $sh.CreateShortcut($lnkPath)
    $lnk.TargetPath = Join-Path $env:SystemRoot 'System32\wscript.exe'
    $lnk.Arguments = '//B //Nologo "' + $vbs + '"'
    $lnk.WorkingDirectory = $scriptDir
    $lnk.WindowStyle = 7          # minimised; wscript shows nothing anyway
    $lnk.Description = 'GlowCursor violet halo overlay'
    $lnk.Save()
    Write-Host "GlowCursor: startup shortcut -> $lnkPath" -ForegroundColor Green
}

# Already running? Do not stack a second overlay: two halos would double the
# alpha and produce exactly the solid violet disc the task forbids.
if (Test-Path -LiteralPath $pidPath) {
    $lines = @(Get-Content -LiteralPath $pidPath -ErrorAction SilentlyContinue)
    if ($lines.Count -ge 1) {
        $existing = 0
        if ([int]::TryParse($lines[0].Trim(), [ref] $existing)) {
            if ($null -ne (Get-Process -Id $existing -ErrorAction SilentlyContinue)) {
                if (-not $Quiet) { Write-Host "GlowCursor: overlay already running (pid $existing)" -ForegroundColor DarkGray }
                return
            }
        }
    }
    Remove-Item -LiteralPath $pidPath -Force -ErrorAction SilentlyContinue
}

if (-not $Quiet) { Write-Host 'GlowCursor: starting halo overlay (detached)...' -ForegroundColor DarkYellow }

# Launch through the same hidden wscript host the logon shortcut uses.
# Start-Process, not Win32_Process.Create: WMI-created wscript is killed
# instantly inside some sandboxed / automation harnesses. Measured on this
# machine -- Create returned ReturnValue=0 and a real pid, yet the VBS never
# wrote its first marker line and no overlay ever appeared. wscript is only a
# sub-second springboard (it sh.Run's the real overlay and exits), so there is
# no job object to escape and Start-Process is both simpler and portable.
$wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'
Start-Process -FilePath $wscript `
    -ArgumentList ('//B //Nologo "' + $vbs + '"') `
    -WorkingDirectory $scriptDir -WindowStyle Hidden

# Wait for the overlay to publish its pid file, so callers can rely on it.
$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline) {
    if (Test-Path -LiteralPath $pidPath) {
        $lines = @(Get-Content -LiteralPath $pidPath -ErrorAction SilentlyContinue)
        if ($lines.Count -ge 1 -and $lines[0].Trim()) {
            if (-not $Quiet) { Write-Host "GlowCursor: overlay up (pid $($lines[0].Trim()))" -ForegroundColor Green }
            return
        }
    }
    Start-Sleep -Milliseconds 200
}

if (Test-Path -LiteralPath $logPath) {
    Write-Host 'GlowCursor: overlay did not publish a pid; last log lines:' -ForegroundColor Yellow
    Get-Content -LiteralPath $logPath -Tail 12
}
throw 'GlowCursor: overlay failed to start'
