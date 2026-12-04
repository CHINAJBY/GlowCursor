# GlowCursor

一套面向 Windows 的 DIY 发光鼠标指针方案：**暗核浅描边自定义指针套装** + **240 Hz 极低占用紫色环境光晕叠加层（`#B088FF`）**。

本项目最初使用 **DeepSeek Harness** 协同打磨完成，针对 Windows 原生 `.cur` 光标画布尺寸硬限制，采用「原生系统指针 + 独立点击穿透分层窗口」的双层架构，实现柔和自然、无硬边、近乎零 CPU 占用的环境光晕效果。

---

## 核心特性与实现原理

### 1. 为什么要做独立光晕叠加层？
Windows 系统光标位图被硬性限制在 `SM_CXCURSOR × SM_CYCURSOR`（32 DIP；在 200% 缩放下为 64 物理像素）。箭头暗核本身占掉约 24 px 后，四周只剩 20 px 余量；而真正柔和衰减到不可见的紫色环境光晕需要更宽的扩散半径。单纯在 `.cur` 里画发光会被画布裁切，只剩一圈紧贴箭头的硬紫边。

因此 **GlowCursor** 将视觉拆分为两层：
- **指针层 (`cursors/`)**：15 套完整覆盖 Windows 全部交互状态的 `.cur` / `.ani` 指针文件，只保留干净利落的暗核本体与浅色描边。
- **光晕层 (`glow/`)**：由 Windows PowerShell 5.1 实时编译的 C# (`GlowOverlay.cs`) 轻量分层窗口（`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`），完全鼠标点击穿透，不抢焦点、不出现在任务栏。

### 2. 极低资源占用的 240 Hz 跟随
- 径向渐变光晕位图（基准色 `#B088FF` / `rgb(176, 136, 255)`，峰值不透明度 `0.250`，在 `2.15×` 暗核半径处精确衰减至 `0.000`）**仅在启动或 DPI 变化时构建一次**，通过 `UpdateLayeredWindow` 一次性上传。
- 后续每帧仅调用 `GetCursorPos` + `SetWindowPos` 移动分层窗口，**不重传像素**；每帧开销仅几十微秒，在 240 Hz 轮询频率下 CPU 占用几乎为零。

### 3. 细节打磨
- **多轮实测标定的径向衰减曲线**：中心近场平台区（`0.00 ~ 0.70` 核心宽度）保持柔和环境光感，外沿平滑衰减至精确 `0.000`，杜绝肉眼可见的圆环硬边。
- **动态指针质心锚定**：切换指针形状（如箭头、工字光标、手型、缩放箭头）时，自动采样当前指针位图质心并做平滑插值收敛，同时对 `.ani` 动画帧防抖，避免光晕跳动或绕圈。
- **高 DPI / 多显示器适配**：动态检测所在显示器 DPI，并自动处理光标隐藏状态（如全屏播放视频或打字隐藏指针时自动隐藏光晕）。
- **无黑框后台常驻**：通过 `start-glow.vbs` (`wscript.exe //B //Nologo`) 拉起隐藏的 Windows PowerShell 5.1 进程，支持开机自启；通过 `_glow.stop` 信号文件优雅退出并销毁分层窗口。

---

## 目录结构

```text
GlowCursor/
├── install.ps1              # 一键安装：部署文件、应用系统指针方案、启动光晕并添加开机自启
├── uninstall.ps1            # 一键卸载：停止光晕、移除开机自启、恢复 Windows 默认指针
├── docs/
│   └── LESSONS_LEARNED.md   # 多轮视觉标定与 Windows 底层开发踩坑经验总结
├── cursors/                 # 15 套自定义鼠标指针皮肤包与映射清单
│   ├── cursors.json         # 指针文件与 Windows 注册表角色映射表
│   ├── arrow.cur            # 正常选择 (Arrow)
│   ├── hand.cur             # 链接选择 (Hand)
│   ├── text.cur             # 文本选择 (IBeam)
│   ├── busy.ani             # 繁忙动画 (Wait)
│   ├── work.ani             # 后台运行动画 (AppStarting)
│   ├── cross.cur            # 精确选择 (Crosshair)
│   ├── help.cur             # 帮助选择 (Help)
│   ├── move.cur             # 移动 (SizeAll)
│   ├── pen.cur              # 手写 (NWPen)
│   ├── unavailable.cur      # 不可用 (No)
│   ├── up.cur               # 候选 (UpArrow)
│   └── size_*.cur           # 四向调整大小 (SizeNS / SizeWE / SizeNWSE / SizeNESW)
└── glow/                    # 紫色环境光晕叠加层引擎与启停工具
    ├── GlowOverlay.cs       # C# 核心实现（Win32 Layered Window、径向剖面、质心跟踪、自检）
    ├── glow-overlay.ps1     # 编译并运行光晕叠加层的主入口（支持参数微调与自检）
    ├── start-glow.ps1       # 后台分离启动 + 开机自启快捷方式安装/卸载
    ├── start-glow.vbs       # 无控制台黑框的 WScript 启动桥接
    └── stop-glow.ps1        # 优雅停止脚本（写入 _glow.stop 触发安全销毁）
```

---

## 快速开始

### 环境要求
- Windows 10 / Windows 11
- 内置 **Windows PowerShell 5.1**（`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`，依赖 `.NET Framework` 的 `System.Drawing`）

### 一键安装
克隆本仓库后，在项目根目录运行 PowerShell：

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

默认会将文件部署到 `%LOCALAPPDATA%\GlowCursor`，立即切换 Windows 鼠标指针为 **GlowCursor**，并启动光晕叠加层同时写入当前用户的 `Startup` 开机自启快捷方式。

可选参数：
- `-NoStartup`：不添加开机自启，仅本次生效
- `-SkipOverlay`：仅安装 `.cur`/`.ani` 指针方案，不启动紫色光晕

### 手动启停与自检

安装完成后，可在 `%LOCALAPPDATA%\GlowCursor\glow` 目录下执行：

```powershell
# 启动叠加层（后台无窗口）
powershell -ExecutionPolicy Bypass -File .\start-glow.ps1

# 优雅停止叠加层
powershell -ExecutionPolicy Bypass -File .\stop-glow.ps1

# 运行内置自检（验证点击穿透、径向单调衰减与边缘归零）
powershell -ExecutionPolicy Bypass -File .\glow-overlay.ps1 -SelfTest

# 导出当前生成的光晕 PNG 供预览检查
powershell -ExecutionPolicy Bypass -File .\glow-overlay.ps1 -CapturePath .\halo.png -RunSeconds 0.5
```

### 参数微调

直接运行 `glow-overlay.ps1` 时支持实时调整以下参数：

| 参数 | 默认值 | 说明 |
| --- | --- | --- |
| `-RadiusCore` | `2.15` | 光晕半径（以箭头暗核宽度为单位；修改需同步调整 `GlowOverlay.cs` 中的 `PROF_R`） |
| `-CoreFrac` | `0.453` | 箭头暗核占光标画布的比例 |
| `-AlphaScale` | `1.0` | 整体透明度缩放系数（如 `0.8` 变淡、`1.2` 变浓） |
| `-PollHz` | `240` | 鼠标位置轮询刷新率（Hz） |
| `-EnableLog` | 关闭 | 调试用：开启 `_glow.log` 日志记录（超过 5 MB 启动时自动截断） |

### 一键卸载

```powershell
# 停止光晕、移除开机自启并恢复 Windows 默认指针
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1

# 卸载并同时删除 %LOCALAPPDATA%\GlowCursor 目录
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1 -RemoveFiles
```

---

## 迭代经验与避坑记录

关于为什么不能把光晕直接画进 `.cur`、色彩与径向衰减曲线的三轮实测标定、防闪烁/防分离/防 `.ani` 晃动以及 Windows 底层开发踩坑，详见：
- [docs/LESSONS_LEARNED.md](docs/LESSONS_LEARNED.md)

## 注意事项
- 正式版默认**静默运行、不写磁盘日志**，无持续 I/O 开销；需要排障时可手动传入 `-EnableLog` 运行 `glow-overlay.ps1`。
- 本项目使用 Windows PowerShell 5.1（而非 PowerShell 7 / .NET Core），`start-glow.vbs` 已硬编码绝对路径指向系统自带的 `powershell.exe`，无需额外安装运行时依赖。
