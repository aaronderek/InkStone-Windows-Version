<div align="center">

<img src="app/InkStone.App/Assets/InkStoneLogo.png" width="112" alt="砚绘 InkStone 图标" />

# InkStone Windows Version

**砚绘 · 为 Windows 11 打造的原生数字绘画应用**<br />
38 波段光谱颜料混色 · Direct3D 12 绘画引擎 · WinUI 3 工作区

[![Release v1.2.1 (b)](https://img.shields.io/badge/Release-v1.2.1%20%28b%29-2563eb?style=flat-square)](https://github.com/aaronderek/InkStone-Windows-Version/releases/tag/v1.2.1b)
[![Windows 11 x64](https://img.shields.io/badge/Windows%2011-24H2%2B%20%C2%B7%20x64-111827?style=flat-square)](#下载与安装)
[![WinUI 3 and Direct3D 12](https://img.shields.io/badge/WinUI%203-Direct3D%2012-0078d4?style=flat-square)](#从源码构建与验证)
[![MIT License](https://img.shields.io/badge/License-MIT-10b981?style=flat-square)](LICENSE)

[下载安装](#下载与安装) · [界面预览](#界面预览) · [核心特性](#核心特性) · [快捷键](#常用快捷键) · [源码构建](#从源码构建与验证) · [macOS 版](https://github.com/aaronderek/InkStone-macOS-version)

<img src="docs/studio-dark.png" alt="砚绘 Windows 深色画室和笔刷试色" width="92%" />

</div>

---

## 下载与安装

**[下载 v1.2.1 (b) Windows x64 安装包](https://github.com/aaronderek/InkStone-Windows-Version/releases/download/v1.2.1b/InkStone-1.2.1b-Windows-x64-Setup.exe)** · [SHA-256 校验文件](https://github.com/aaronderek/InkStone-Windows-Version/releases/download/v1.2.1b/InkStone-1.2.1b-Windows-x64-Setup.exe.sha256) · [发行说明](docs/releases/v1.2.1b.md)

1. 双击 `InkStone-1.2.1b-Windows-x64-Setup.exe`，安装向导将按系统语言自动以简体中文或英文引导完成目录与快捷方式设置。
2. 从「开始」菜单打开 **InkStone Windows Version**。更新时运行新版安装包即可（若应用正在运行会自动提示先关闭）。可在 Windows 的「已安装的应用」中卸载。

需要 **Windows 11 24H2（Build 26100）或更高版本、x64 处理器**，建议使用支持 **Direct3D 12 Feature Level 12_0** 的 GPU 和最新驱动。安装按当前用户完成，包含 .NET 和 Windows App SDK 运行时。作品库保存于 `%LOCALAPPDATA%\InkStone`，卸载会保留作品并提示保留位置。

> [!NOTE]
> v1.2.1 (b) 安装包未进行 Authenticode 签名，Windows SmartScreen 可能会提示发布者未知。要核对下载文件，可在下载目录运行以下 PowerShell 命令。结果应与上方校验文件中的 SHA-256 一致，字母大小写不影响比对。
>
> ```powershell
> (Get-FileHash .\InkStone-1.2.1b-Windows-x64-Setup.exe -Algorithm SHA256).Hash
> ```

## 1.2.1 (b) 更新

- **关键问题修复**：修复吸管取色时可能触发的异常崩溃问题；优化大画布下柳叶笔的响应速度与数位笔输入流畅度；修复触控屏与精密触控板多指同时手势体验。
- **启动恢复和崩溃日志**。可将未保存的画稿恢复为独立图库作品，或校验后另存为外部文件。恢复作品继承图库锁，其他快照保留供后续处理。图库锁控制应用内访问，磁盘上的恢复副本使用普通 `.inkstone` 文件格式。发布版日志保存在 `%LOCALAPPDATA%\InkStone\Logs\`，可从「关于砚绘 InkStone」打开。
- **PSD 导入保真度、流式保存与五格式 DPI 往返**：PSD 导入新增流式 ZIP / ZIP 预测图层解码、穿透（Pass-Through）图层组 GPU/CPU 合成、合成图回退透明度与白底去晕修复以及降级要素摘要通知；`.inkstone` 保存采用常驻工作线程流式并行 LZFSE 压缩；JPEG 导出改为真分带流式编码，JPEG/BMP/WebP 导入与 WebP 导出补齐 EXIF/JFIF DPI 元数据往返。
- **交互、工作区持久化与快捷键加固**：修复悬浮面板及置顶参考图窗口遮挡文件选择器的问题；统一工作区 UI 状态（含笔刷分组折叠状态与检查器分割比例）自动保存与规范化恢复；快捷键 JSON 导入与单键重置新增原子冲突校验；修复「选择 → 羽化 / 扩展选区…」未作用于当前选区及「文件 → 画布属性…」误显不可编辑项的问题；新特性窗口新增「不再自动显示新特性」选项；修复了一些视觉对齐问题。
- **安装体验、兼容基线与工程治理**：安装向导支持简体中文/英文自动切换、品牌化高 DPI 引导图、运行实例互斥检测与卸载保留数据提示；统一 Windows 11 24H2（`10.0.26100`）最低系统声明，并引入版本/OS/FFI 三端一致性治理校验脚本与 Windows CI。完整变更见[发行说明](docs/releases/v1.2.1b.md)。

## 1.2.0 更新

- **透明色擦除与笔刷库橡皮**：按 **C** 一键切换透明擦除或将背景色设为透明配合 **X** 交换，直接用当前画笔完整纹理与压感擦除；按 **E** 切至橡皮后可在笔刷库中任选任意笔刷并一键「同步画笔」，支持 Windows Ink 与 Wintab 双路径笔尾橡皮。
- **吸管单层精准取色**：吸管底栏新增「所有图层 / 当前图层」切换（**Shift + I**），按住 **Alt** 临时取色同样生效，叠色阴影下直接拾取底层本色。
- **自定义快捷键管理器与按住拖动调笔尖**：按 **Ctrl + ,** 或打开「帮助 → 键盘快捷键…」自定义全部 88 项命令与 4 套 Windows 内置方案（含无需 `Right Ctrl` 的左手绘图方案），支持硬件扫描码、中文 IME/AltGr 兼容、内联冲突替换/交换与 JSON 导入导出；画布内默认按住 **Alt + 右键拖动**（兼容数位笔侧键；CSP 方案为 **Ctrl + Alt + 拖动**）水平调笔尖大小、垂直调硬度。
- **v1.2.0 砚绘新特性引导**：升级首次启动自动展示，随时可在「帮助 → 砚绘新特性」重温。
- **稳定性、性能与问题修复（#10–#20）**：统一「文件 → 退出」与关闭窗口的保存/另存为/放弃确认保护；修复隔行扫描 Adam7 PNG 导入与 `.inkstone` 有界 LZFSE 解码；图层不透明度拖动合并为单步撤销并跳过隐藏作品库重建；默认启用后台撤销归档、后台线程分批 GPU 保存、真分带导出、空闲 3 秒锁外恢复快照、G-Sync 友好渲染错误退避重试与 WinUI 3 退出稳定性加固。完整变更见[发行说明](docs/releases/v1.2.0.md)。

## 1.1.5 更新

按 **Q** 或点击左侧「液化」，可推移、膨胀、收缩或旋转活动图层与蒙版。底栏可选择模式和输入直径，**[ / ]** 可逐档调整。每次接触可独立撤销。使用方法见[发行说明](docs/releases/1.1.5.md)。

## 1.1.4 更新

数位笔兼容模式覆盖画布、色轮、侧栏、图层操作、滑块、菜单和浮动面板。如果用笔点按界面或拖动色轮时感觉延迟，可在 **帮助 → 启动兼容模式** 中开启。设置立即生效，重启后保留。同一菜单可切回普通模式。两种模式都可以用鼠标操作和键盘快捷键。

## 1.1.3 更新

修复喷枪快速划动时出现一串深浅圆点的问题。轻压可铺出连续的薄雾，慢扫、加压或停笔都能逐渐加深颜色。普通模式和兼容模式均适用。[查看笔迹对比](docs/airbrush-comparison.png)

## 1.1.2 更新

使用数位笔时，如果笔尖落下后墨迹延迟出现，可在 **帮助 → 启动兼容模式** 中确认切换。设置立即生效，重启后保留。再次打开帮助菜单可关闭兼容模式。兼容模式还会在后台压缩较旧的撤销记录，以减少抬笔时的停顿。

数位笔在画布内离开感应范围时，笔刷轮廓会保留在最后的位置。

## 1.1.1 更新

按 **Z** 或点击左侧放大镜选择缩放工具，在画布上按下鼠标左键或笔尖。向上拖动放大，向下拖动缩小，画布以按下的位置为缩放中心。点击可放大一档，**Alt + 点击**可缩小一档。长按 **Z** 只切换一次工具，拖动时按渲染帧更新画布。

## 界面预览

<table>
  <tr>
    <td width="50%" align="center"><img src="docs/studio-light.png" alt="浅色画室" /><br /><sub>浅色画室 · 色环与图层检查器</sub></td>
    <td width="50%" align="center"><img src="docs/studio-compact.png" alt="紧凑画室" /><br /><sub>紧凑布局 · 小窗口中的画布与涂抹选项</sub></td>
  </tr>
</table>

[HSB 数值面板](docs/color-picker.png) · [作品库与模板](docs/gallery-templates.png) · [关于页与版本信息](docs/about.png)

## 核心特性

### 光谱颜料、笔刷与柳叶铺色

在同一图层画一道黄，再用蓝色以中低不透明度横穿，交叠处会混成绿色。画笔、涂抹和柳叶笔共用「颜料混色」开关。开启时用 38 波段 Kubelka–Munk 模型估计颜料反射率，关闭时按 RGB 混合。用 **K** 切到柳叶笔沿轮廓铺色，用 **Shift + K** 切换擦除。

| 分类 | 出厂笔刷 |
| --- | --- |
| 厚涂 | 19 号笔刷、硬边圆、扁平刷、实感鬃毛、喷枪 |
| 素描 | 2H 结构铅笔、石墨铅笔、6B 石墨侧锋 |
| 质感 | 软炭条、干粉彩、干扫鬃毛 |

默认 **19 号笔刷（19 px）** 可用钝三角宽边铺面、用尖角切边。大小、流量和不透明度的压感可独立设置，并可把调好的参数存为新笔刷。Windows Ink 数位笔使用独立输入线程，保留压力、倾角和短笔划的历史采样。在右侧「笔迹优化」标签页可分别开启自适应平滑和 1–24 毫秒笔迹预测，两项默认关闭。精密触控板支持双指平移、捏合缩放，能提供双指角度的设备还可绕视口中心旋转画布。

### 图层、色彩与工作区

- **导入图片为图层**。从「文件 → 添加图片为图层」选择图片，或将文件拖到画布。每张图片单独成层，可撤销。大图会等比缩小并居中。
- **参考图窗口**。点击左侧放大镜下方的参考图按钮，或选择「视图 → 参考图窗口」。用左上角的文件夹导入图片，点击空心图钉可让窗口置顶，图钉会变为实心。触摸板双指捏合可缩放，放大后可双指平移。点右上角的 × 关闭窗口或退出应用后，下次打开都会恢复上次的图片。左上角的垃圾桶只清除参考图副本，原文件仍然保留。
- **笔刷库**。可批量导入 Photoshop 的 ABR、Clip Studio Paint 的 SUT 和 Procreate 的 BRUSH、BRUSHSET。导入器会将可识别的大小、形状和间距等属性映射到砚绘笔刷，纹理和自定义动态的效果可能与原作不同。自定义笔刷可以移动到多级文件夹。搜索支持笔刷名称和文件夹路径。大量笔刷按可见区域加载。
- **图层与蒙版**。使用图层组、剪切蒙版、透明像素锁定和 13 种混合模式。用黑白灰在图层蒙版上调整可见范围。
- **选区与变换**。支持套索、魔棒、羽化和自由变换。可移动、缩放、旋转或翻转选区内像素和活动图层。
- **检查器**。颜色、图层及笔刷面板可脱离侧栏成为浮窗。色彩面板提供色环、HSB、RGB、HSL 和 Lab。界面支持浅色、深色与 Windows 高对比度。
- **作品库**。支持模板与作品堆叠。可用密码和可选的 Windows Hello 在应用内锁定作品。磁盘上的画稿与缩略图仍以原格式存储。

画稿存在修改时，画室会在空闲时定期创建单独的恢复副本。发生显卡设备移除后，画室会重新创建设备并尝试载入最近的恢复副本。两次快照之间的修改可能需要重画。

### 画稿与导出

可打开 `.inkstone` v1–v3。无图层蒙版的画稿保存为 v2，含蒙版的画稿保存为 v3。可导出 PNG、JPEG、TIFF、WebP 或 BMP，前四种会附带文档的 ICC 配置，五种格式均支持 DPI 元数据读写往返。PSD 支持导入 8 位 RGB 或灰度的原始、PackBits 与 ZIP（含预测）压缩图层及穿透（Pass-Through）图层组，遇到文字/智能对象/填充栅格化、忽略调整图层/样式/矢量蒙版、未知混合模式或回退合成图时会在画室内提示摘要。Windows 版已测试 Swift v3 蒙版表示。旧版 macOS 读取器可能按隔离组显示 Windows 保存的穿透组。完整跨平台编辑往返仍待在 Mac 上验证。

## 常用快捷键

可在「帮助 → 键盘快捷键…」（**Ctrl + ,**）中自定义全部 88 项快捷键，或一键切换砚绘默认、左手绘图、Clip Studio Paint 与 Photoshop 4 套 Windows 方案。以下为「砚绘默认」常用键位：

| 操作 | 快捷键 |
| --- | --- |
| 画笔、橡皮、涂抹、吸管、柳叶笔 | B、E、S、I、K |
| 透明色擦除、交换前背景、默认黑白 | C、X、D |
| 吸管切换所有/当前图层、柳叶铺色/擦除 | Shift + I、Shift + K |
| 套索、魔棒、移动、液化、自由变换 | L、W、V、Q、Ctrl + T |
| 临时取色、平移、旋转画布 | Alt、空格 + 拖动、R + 拖动（备用 Shift + 空格 + 拖动） |
| 按住拖动调笔尖（水平大小 / 垂直硬度） | Alt + 右键拖动（CSP 方案：Ctrl + Alt + 拖动） |
| 缩放画布 | Z，然后上下拖动 |
| 笔尖或液化直径、硬度、不透明度 | [ / ]、Shift + [ / ]、数字 1–9 或 0 |
| 适合窗口、实际像素、全屏切换 | Ctrl + 0、Ctrl + 1、F11 |
| 撤销、重做、保存 | Ctrl + Z、Ctrl + Shift + Z、Ctrl + S |
| 新建图层、复制图层、向下合并、锁定透明 | Ctrl + Shift + N、Ctrl + J、Ctrl + E、/ |
| 检查器、笔刷库、笔刷设置、快捷键管理 | Ctrl + Alt + I、Ctrl + Shift + B、Ctrl + Alt + B、Ctrl + , |
| 应用变换、取消 | Enter、Esc |

## 性能基准与引擎架构

以 RTX 5070 Ti Laptop GPU 和 3000 × 4000 画布测量模拟笔触、脏块合成和离屏 GPU 渲染，19 号笔刷的 **P50 为 0.32–0.35 ms**，**P95 为 0.75–0.85 ms**。计时截至 GPU 完成。完整样本、测试环境与 G-Sync 审核见[基准报告](docs/BENCHMARK.md)。

画稿采用 256 × 256 的稀疏瓦片，复制图层时可共享像素存储。落笔仅修改触及的瓦片，空闲画布停止提交帧。原生界面与 Rust 引擎的边界见[架构说明](docs/ARCHITECTURE.md)。

## 从源码构建与验证

当前源码构建 1.2.1 (b)。要构建对应发行版本，请使用 [v1.2.1b 标签下的源码](https://github.com/aaronderek/InkStone-Windows-Version/tree/v1.2.1b)。

需要 PowerShell 7、.NET SDK 10.0.301+、Rust 1.94+（`x86_64-pc-windows-msvc`）、Visual Studio C++ Build Tools 和 Windows 11 SDK 10.0.26100.0（含 `dxc.exe`）。构建安装包还需 Inno Setup 6，并将 `ISCC.exe` 加入 `PATH` 或传给 `-InnoCompiler`。

```powershell
pwsh -NoProfile -File .\scripts\build.ps1
& .\app\InkStone.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\InkStone.App.exe
pwsh -NoProfile -File .\scripts\test.ps1 -VerifyOnly
pwsh -NoProfile -File .\scripts\package.ps1
```

打包脚本将安装包和 SHA-256 文件写入 `dist\`。源代码中的 `app/` 是 WinUI 界面，`core/` 是 Rust 引擎和 HLSL 着色器，`installer/` 保存安装向导配置。

## 许可与署名

**© TigerMaxxin 2026** · 本项目采用 [MIT License](LICENSE)。

光谱颜料着色器基于 [Ronald van Wijnen 的 Spectral.js 3.0.0](https://github.com/rvanwijnen/spectral.js/tree/3.0.0)。Windows 版还使用 CommunityToolkit.Mvvm、WinUI / Windows App SDK、.NET 和 windows-rs，以及提供编解码与色彩管理的 Rust 库。完整许可与署名随安装包分发，也可在应用中通过「帮助 → 关于砚绘 InkStone」打开。[第三方许可与署名](THIRD-PARTY-NOTICES.txt)
