<#
.SYNOPSIS
  一键卸载 GlowCursor 并恢复 Windows 默认鼠标指针。

.PARAMETER InstallDir
  安装目录，默认 %LOCALAPPDATA%\GlowCursor。

.PARAMETER RemoveFiles
  卸载后同时删除安装目录及所有本地文件。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
  powershell -ExecutionPolicy Bypass -File .\uninstall.ps1 -RemoveFiles
#>
[CmdletBinding()]
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'GlowCursor'),
    [switch] $RemoveFiles
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

$dstGlow = Join-Path $InstallDir 'glow'
$stopScript  = Join-Path $dstGlow 'stop-glow.ps1'
$startScript = Join-Path $dstGlow 'start-glow.ps1'

# 1. 停止光晕叠加层并移除开机自启
if (Test-Path -LiteralPath $stopScript) {
    & $stopScript -TimeoutSec 5
}
if (Test-Path -LiteralPath $startScript) {
    & $startScript -Uninstall
}

# 2. 恢复 Windows 默认鼠标指针方案
$regCursors = 'HKCU:\Control Panel\Cursors'
$regSchemes = 'HKCU:\Control Panel\Cursors\Schemes'
$roles = @(
    'Arrow', 'Help', 'AppStarting', 'Wait', 'Crosshair',
    'IBeam', 'NWPen', 'No', 'SizeNS', 'SizeWE',
    'SizeNWSE', 'SizeNESW', 'SizeAll', 'UpArrow', 'Hand'
)
foreach ($role in $roles) {
    Set-ItemProperty -Path $regCursors -Name $role -Value '' -ErrorAction SilentlyContinue
}
Set-ItemProperty -Path $regCursors -Name '(default)' -Value '' -ErrorAction SilentlyContinue
Set-ItemProperty -Path $regCursors -Name 'Scheme Source' -Value 0 -Type DWord -ErrorAction SilentlyContinue
Remove-ItemProperty -Path $regSchemes -Name 'GlowCursor' -ErrorAction SilentlyContinue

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
Write-Host 'GlowCursor: restored default Windows cursors.' -ForegroundColor Green

# 3. 可选删除安装目录
if ($RemoveFiles -and (Test-Path -LiteralPath $InstallDir)) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
    Write-Host "GlowCursor: removed $InstallDir" -ForegroundColor Green
}
