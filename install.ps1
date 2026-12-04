<#
.SYNOPSIS
  一键安装 GlowCursor（自定义暗核浅描边指针方案 + 紫色环境光晕叠加层）。

.DESCRIPTION
  1. 将 cursors/ 与 glow/ 复制到 %LOCALAPPDATA%\GlowCursor
  2. 注册并立即应用 Windows 系统鼠标指针方案「GlowCursor」
  3. 启动 240 Hz 紫色环境光晕叠加层，并默认写入开机自启快捷方式

.PARAMETER InstallDir
  安装目标目录，默认 %LOCALAPPDATA%\GlowCursor。

.PARAMETER NoStartup
  仅安装并立即启动，不写入 Windows 开机启动项。

.PARAMETER SkipOverlay
  仅安装鼠标指针方案（.cur/.ani），不启动光晕叠加层。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install.ps1
  powershell -ExecutionPolicy Bypass -File .\install.ps1 -NoStartup
#>
[CmdletBinding()]
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'GlowCursor'),
    [switch] $NoStartup,
    [switch] $SkipOverlay
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

$repoDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcCursors = Join-Path $repoDir 'cursors'
$srcGlow    = Join-Path $repoDir 'glow'
$dstGlow    = Join-Path $InstallDir 'glow'

if (-not (Test-Path -LiteralPath $srcCursors) -or -not (Test-Path -LiteralPath $srcGlow)) {
    throw 'GlowCursor: missing cursors/ or glow/ directory next to install.ps1.'
}

# 1. 如果已有运行中的叠加层，先优雅停止
$existingStop = Join-Path $dstGlow 'stop-glow.ps1'
if (Test-Path -LiteralPath $existingStop) {
    Write-Host 'GlowCursor: stopping existing overlay...' -ForegroundColor DarkYellow
    & $existingStop -TimeoutSec 5
}

# 2. 复制指针资源与叠加层脚本
Write-Host "GlowCursor: installing files to $InstallDir ..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path $dstGlow    | Out-Null

Copy-Item (Join-Path $srcCursors '*.cur')        $InstallDir -Force
Copy-Item (Join-Path $srcCursors '*.ani')        $InstallDir -Force
Copy-Item (Join-Path $srcCursors 'cursors.json') $InstallDir -Force

$glowFiles = @('GlowOverlay.cs', 'glow-overlay.ps1', 'start-glow.ps1', 'start-glow.vbs', 'stop-glow.ps1', 'glow-launch.cmd')
foreach ($f in $glowFiles) {
    Copy-Item (Join-Path $srcGlow $f) $dstGlow -Force
}

# 3. 写入 Windows 光标方案注册表
$manifestPath = Join-Path $InstallDir 'cursors.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

$regCursors = 'HKCU:\Control Panel\Cursors'
$regSchemes = 'HKCU:\Control Panel\Cursors\Schemes'
if (-not (Test-Path -LiteralPath $regSchemes)) {
    New-Item -Path $regSchemes -Force | Out-Null
}

foreach ($prop in $manifest.PSObject.Properties) {
    $entry = $prop.Value
    $fullPath = Join-Path $InstallDir $entry.file
    Set-ItemProperty -Path $regCursors -Name $entry.role -Value $fullPath
}
Set-ItemProperty -Path $regCursors -Name '(default)' -Value 'GlowCursor'
Set-ItemProperty -Path $regCursors -Name 'Scheme Source' -Value 2 -Type DWord

# Windows 标准 15 位光标方案顺序
$schemeOrder = @(
    'arrow.cur', 'help.cur', 'work.ani', 'busy.ani', 'cross.cur',
    'text.cur', 'pen.cur', 'unavailable.cur', 'size_ns.cur', 'size_ew.cur',
    'size_nwse.cur', 'size_nesw.cur', 'move.cur', 'up.cur', 'hand.cur'
)
$schemeValue = (($schemeOrder | ForEach-Object { Join-Path $InstallDir $_ }) -join ',') + ',,,@C:\WINDOWS\system32\main.cpl,-1011'
Set-ItemProperty -Path $regSchemes -Name 'GlowCursor' -Value $schemeValue

# 4. 通知 Windows 立即刷新系统光标（无需注销或重启）
if (-not ('GlowCursorWin32' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GlowCursorWin32 {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
'@
}
[GlowCursorWin32]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 0x02) | Out-Null
Write-Host 'GlowCursor: cursor scheme applied.' -ForegroundColor Green

# 5. 启动紫色环境光晕叠加层
if (-not $SkipOverlay) {
    $startScript = Join-Path $dstGlow 'start-glow.ps1'
    if ($NoStartup) {
        & $startScript
    } else {
        & $startScript -Install
    }
}

Write-Host 'GlowCursor: installation complete!' -ForegroundColor Green
