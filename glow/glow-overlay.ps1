<#
.SYNOPSIS
  GlowCursor 紫色环境光晕叠加层入口（Windows PowerShell 5.1）。

.DESCRIPTION
  编译并运行 GlowOverlay.cs。默认不落盘写日志（避免长期常驻产生大体积日志文件）；
  如需排障，可传入 -EnableLog 或 -LogPath。

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1 -SelfTest
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1 -EnableLog -Verbose
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1 -CapturePath halo.png -RunSeconds 0.5
#>
[CmdletBinding()]
param(
    [double] $RadiusCore = 2.15,
    [double] $CoreFrac   = 0.453,
    [double] $AlphaScale = 1.0,
    [int]    $PollHz     = 240,
    [double] $RunSeconds = 0,
    [switch] $SelfTest,
    [switch] $Quiet,
    [switch] $EnableLog,
    [string] $LogPath     = '',
    [string] $CapturePath = ''
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot }
             elseif ($MyInvocation.MyCommand.Path) { Split-Path -Parent $MyInvocation.MyCommand.Path }
             else { (Get-Location).Path }

if (-not $LogPath -and $EnableLog) {
    $LogPath = Join-Path $scriptDir '_glow.log'
}

$pidPath  = Join-Path $scriptDir '_glow.pid'
$stopPath = Join-Path $scriptDir '_glow.stop'
if (-not $SelfTest -and (Test-Path -LiteralPath $stopPath)) {
    Remove-Item -LiteralPath $stopPath -Force -ErrorAction SilentlyContinue
}

$srcPath = Join-Path $scriptDir 'GlowOverlay.cs'
if (-not (Test-Path -LiteralPath $srcPath)) {
    Write-Host "GlowCursor: missing $srcPath" -ForegroundColor Red
    exit 9
}

if (-not $Quiet) { Write-Host 'GlowCursor: compiling halo overlay (~2 s)...' -ForegroundColor DarkYellow }

try {
    if (-not ('GlowOverlay' -as [type])) {
        $code = [System.IO.File]::ReadAllText($srcPath)
        Add-Type -TypeDefinition $code -ReferencedAssemblies 'System.Drawing.dll' -ErrorAction Stop | Out-Null
    }
} catch {
    Write-Host ('GlowCursor: FAILED to compile overlay.' + [Environment]::NewLine + $_.Exception.Message) -ForegroundColor Red
    exit 9
}

$overlay = New-Object GlowOverlay
$opt = New-Object GlowOptions
$opt.RadiusCore = $RadiusCore
$opt.CoreFrac   = $CoreFrac
$opt.AlphaScale = $AlphaScale
$opt.PollHz     = $PollHz
$opt.Topmost    = $true
$opt.Verbose    = (-not $Quiet)
if ($LogPath)     { $opt.LogPath     = $LogPath }
$opt.PidPath  = $pidPath
$opt.StopPath = $stopPath
if ($RunSeconds -gt 0) { $opt.RunSeconds  = $RunSeconds }
if ($CapturePath)      { $opt.CapturePath = $CapturePath }
$overlay.Opt = $opt

if ($SelfTest) {
    exit $overlay.SelfTest()
}

if (-not $Quiet) {
    Write-Host 'GlowCursor: halo overlay running. Stop with stop-glow.ps1 (or Ctrl+C).' -ForegroundColor Green
}

try {
    $rc = $overlay.Run()
} catch {
    Write-Host ('GlowCursor: overlay crashed: ' + $_.Exception.Message) -ForegroundColor Red
    exit 8
} finally {
    if (Test-Path -LiteralPath $stopPath) {
        Remove-Item -LiteralPath $stopPath -Force -ErrorAction SilentlyContinue
    }
}
exit $rc
