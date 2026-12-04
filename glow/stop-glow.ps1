<#
.SYNOPSIS
  Stop the GlowCursor halo overlay.

.DESCRIPTION
  The overlay polls for a stop file rather than needing a signal, because it is
  launched detached by wscript and there is no job object to signal. Dropping
  glow\_glow.stop makes it shut down cleanly within one poll interval (~4 ms)
  and destroy its layered window; killing the process would leave a stale
  topmost window behind until the next desktop repaint.
#>
[CmdletBinding()]
param([int] $TimeoutSec = 5)

$ErrorActionPreference = 'Stop'

$scriptDir = $null
if ($PSScriptRoot) { $scriptDir = $PSScriptRoot }
elseif ($MyInvocation.MyCommand.Path) { $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
else { $scriptDir = (Get-Location).Path }

$stopPath = Join-Path $scriptDir '_glow.stop'
$pidPath  = Join-Path $scriptDir '_glow.pid'

$procId = 0
if (Test-Path -LiteralPath $pidPath) {
    $lines = @(Get-Content -LiteralPath $pidPath -ErrorAction SilentlyContinue)
    if ($lines.Count -ge 1) { [int]::TryParse($lines[0].Trim(), [ref] $procId) | Out-Null }
}

Set-Content -LiteralPath $stopPath -Value 'stop' -Encoding ASCII

$deadline = (Get-Date).AddSeconds($TimeoutSec)
while ((Get-Date) -lt $deadline) {
    $alive = $false
    if ($procId -gt 0) { $alive = $null -ne (Get-Process -Id $procId -ErrorAction SilentlyContinue) }
    if (-not $alive) { break }
    Start-Sleep -Milliseconds 100
}

if ($procId -gt 0 -and $null -ne (Get-Process -Id $procId -ErrorAction SilentlyContinue)) {
    Write-Host "GlowCursor: overlay did not stop within $TimeoutSec s; killing pid $procId" -ForegroundColor Yellow
    Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue
} else {
    Write-Host 'GlowCursor: overlay stopped.' -ForegroundColor Green
}

Remove-Item -LiteralPath $stopPath -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $pidPath  -Force -ErrorAction SilentlyContinue
