<#
.SYNOPSIS
  GlowCursor 紫色光晕叠加层（Windows）。

.DESCRIPTION
  为什么需要这个程序：Windows 的光标位图尺寸被硬性限制在 SM_CXCURSOR ×
  SM_CYCURSOR（32 DIP；200% 缩放下就是 64 物理像素）。箭头暗核占掉 24 px，
  四周只剩 20 px 余量；而参考视频里的光晕需要 91 px 余量才会衰减到看不见。
  20 / 91 = 22%，光晕只能露出最亮的内圈那一小截——这就是「只有一圈紧贴箭头的
  紫边」的真正原因。.cur 里再怎么调表都突破不了这个画布上限，所以光晕改由本
  程序画，.cur 只保留箭头本体和浅色描边。

  实现方式：一块固定不变的径向渐变位图 → 一次性 UpdateLayeredWindow 上屏 →
  之后每帧只用 SetWindowPos 移动窗口。移动分层窗口不会重传像素，所以每帧开销
  只有一次 GetCursorPos + 一次 SetWindowPos（几十微秒），240 Hz 下 CPU 占用
  几乎为零。

.PARAMETER RadiusCore
  光晕半径，单位是箭头暗核宽度。第三次标定后为 2.15（15% 轮廓直径 2.99 倍）。
  改这个值必须同时改 GlowOverlay.cs 的 PROF_R，否则剖面会被拉伸或截断。

.PARAMETER CoreFrac
  箭头暗核占光标位图的比例，对应 render-assets.py 的 GLYPH_FRAC。

.PARAMETER AlphaScale
  整条 alpha 曲线的乘数，用于现场微调。

.PARAMETER PollHz
  跟随轮询频率，默认 240。

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1 -SelfTest
  powershell -NoProfile -ExecutionPolicy Bypass -File glow-overlay.ps1 -CapturePath out\halo.png
#>
[CmdletBinding()]
param(
    [double] $RadiusCore = 2.15,
    [double] $CoreFrac = 0.453,
    [double] $AlphaScale = 1.0,
    [int]    $PollHz = 240,
    [double] $RunSeconds = 0,
    [switch] $SelfTest,
    [switch] $Quiet,
    [switch] $NoLog,
    [string] $LogPath = '',
    [string] $CapturePath = ''
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

$scriptDir = $null
if ($PSScriptRoot) { $scriptDir = $PSScriptRoot }
elseif ($MyInvocation.MyCommand.Path) { $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
else { $scriptDir = (Get-Location).Path }

if (-not $LogPath) {
    if ($NoLog) { $LogPath = '' } else { $LogPath = Join-Path $scriptDir '_glow.log' }
}
$pidPath  = Join-Path $scriptDir '_glow.pid'
$stopPath = Join-Path $scriptDir '_glow.stop'
if (Test-Path -LiteralPath $stopPath) { Remove-Item -LiteralPath $stopPath -Force -ErrorAction SilentlyContinue }

$srcPath = Join-Path $scriptDir 'GlowOverlay.cs'
if (-not (Test-Path -LiteralPath $srcPath)) {
    Write-Host "GlowCursor: missing $srcPath" -ForegroundColor Red
    exit 9
}
$code = [System.IO.File]::ReadAllText($srcPath)

if (-not $Quiet) { Write-Host 'GlowCursor: compiling halo overlay (one time, ~2 s)...' -ForegroundColor DarkYellow }

try {
    Add-Type -TypeDefinition $code -ReferencedAssemblies 'System.Drawing.dll' -PassThru -ErrorAction Stop | Out-Null
} catch {
    Write-Host ('GlowCursor: FAILED to compile the overlay.' + [Environment]::NewLine + $_.Exception.Message) -ForegroundColor Red
    exit 9
}

$opt = New-Object GlowOverlay
$o = New-Object GlowOptions
$opt.Opt = $o          # the C# side reads its settings from Opt, not from the wrapper
$o.RadiusCore = $RadiusCore
$o.CoreFrac = $CoreFrac
$o.AlphaScale = $AlphaScale
$o.PollHz = $PollHz
$o.Topmost = $true
$o.Verbose = (-not $Quiet)
if ($LogPath) { $o.LogPath = $LogPath }
$o.PidPath = $pidPath
$o.StopPath = $stopPath
if ($RunSeconds -gt 0) { $o.RunSeconds = $RunSeconds }
if ($CapturePath) { $o.CapturePath = $CapturePath }

if ($SelfTest) {
    $rc = $opt.SelfTest()
    exit $rc
}

if (-not $Quiet) {
    Write-Host 'GlowCursor: halo overlay running. Stop with stop-glow.ps1 (or Ctrl+C).' -ForegroundColor Green
}

$rc = 0
try {
    $rc = $opt.Run()
} catch {
    Write-Host ('GlowCursor: overlay crashed: ' + $_.Exception.Message) -ForegroundColor Red
    exit 8
} finally {
    if (Test-Path -LiteralPath $stopPath) { Remove-Item -LiteralPath $stopPath -Force -ErrorAction SilentlyContinue }
}
exit $rc
