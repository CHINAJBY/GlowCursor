<#
.SYNOPSIS
  无黑框后台启动 GlowCursor 光晕叠加层，并管理开机自启快捷方式。

.PARAMETER Install
  同时在当前用户的 Startup 目录创建 GlowCursor.lnk 开机自启快捷方式。

.PARAMETER Uninstall
  移除开机自启快捷方式。

.PARAMETER Quiet
  静默输出。
#>
[CmdletBinding()]
param(
    [switch] $Install,
    [switch] $Uninstall,
    [switch] $Quiet
)

$ErrorActionPreference = 'Stop'

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot }
             elseif ($MyInvocation.MyCommand.Path) { Split-Path -Parent $MyInvocation.MyCommand.Path }
             else { (Get-Location).Path }

$vbs     = Join-Path $scriptDir 'start-glow.vbs'
$ps1     = Join-Path $scriptDir 'glow-overlay.ps1'
$pidPath = Join-Path $scriptDir '_glow.pid'

$startupDir = [Environment]::GetFolderPath('Startup')
$lnkPath    = Join-Path $startupDir 'GlowCursor.lnk'

if ($Uninstall) {
    if (Test-Path -LiteralPath $lnkPath) {
        Remove-Item -LiteralPath $lnkPath -Force
        Write-Host "GlowCursor: removed startup shortcut $lnkPath" -ForegroundColor Green
    } elseif (-not $Quiet) {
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
    $lnk.WindowStyle = 7
    $lnk.Description = 'GlowCursor violet halo overlay'
    $lnk.Save()
    if (-not $Quiet) { Write-Host "GlowCursor: startup shortcut -> $lnkPath" -ForegroundColor Green }
}

# 已有运行实例则直接返回（内核级 Mutex 也会兜底防止叠加）
if (Test-Path -LiteralPath $pidPath) {
    $lines = @(Get-Content -LiteralPath $pidPath -ErrorAction SilentlyContinue)
    $existing = 0
    if ($lines.Count -ge 1 -and [int]::TryParse($lines[0].Trim(), [ref] $existing)) {
        if ($null -ne (Get-Process -Id $existing -ErrorAction SilentlyContinue)) {
            if (-not $Quiet) { Write-Host "GlowCursor: overlay already running (pid $existing)" -ForegroundColor DarkGray }
            return
        }
    }
    Remove-Item -LiteralPath $pidPath -Force -ErrorAction SilentlyContinue
}

if (-not $Quiet) { Write-Host 'GlowCursor: starting halo overlay...' -ForegroundColor DarkYellow }

$wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'
Start-Process -FilePath $wscript `
    -ArgumentList ('//B //Nologo "' + $vbs + '"') `
    -WorkingDirectory $scriptDir -WindowStyle Hidden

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

throw 'GlowCursor: overlay failed to start within 15 s'
