<p align="center">
  <img src="static/icon.png" width="112" alt="Link Flow logo">
</p>

<h1 align="center">Link Flow</h1>

<p align="center">简体中文 · <a href="README.en.md">English</a></p>

<p align="center"><strong>手机、平板与电脑局域网直连，随手传文字、图片和文件。</strong></p>

桌面快捷方式由 [生成脚本](scripts/create-desktop-shortcut.ps1) 维护：运行 `powershell.exe -NoProfile -File .\scripts\create-desktop-shortcut.ps1` 可创建快捷方式或仅更新已有备注；使用简洁中文和 Unicode 写入，保留脚本 UTF-8 BOM 编码。

<p align="center">
  <a href="https://github.com/yuzhounh/link-flow/releases/latest"><img src="https://img.shields.io/github/v/release/yuzhounh/link-flow?style=flat&amp;color=0969da&amp;label=Release" alt="Latest stable release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-f59e0b?style=flat" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Platform-Windows-0078d4?style=flat" alt="Platform: Windows">
  <img src="https://img.shields.io/badge/C%23-.NET-512bd4?style=flat&amp;logo=dotnet&amp;logoColor=white" alt="C#: .NET">
</p>

<p align="center">
  <a href="https://github.com/yuzhounh/link-flow/releases/latest">下载发布版</a> · <a href="#快速开始">快速开始</a> · <a href="LICENSE">开源协议</a>
</p>

LinkFlow 像微信“文件传输助手”一样随手丢文字、截图、照片、视频、PDF、ZIP，但不依赖微信/QQ，零外部云端，局域网极速直连，手机、平板、其他电脑免装 App 扫码即用。Windows 与 Android 当前源码版本为 **v0.4.3**。

历史月份与实时记录共用每页30条的稳定游标，向上滚动继续加载；同一毫秒的消息按ID排序，不会因翻页漏项。旧页只插入新增卡片，保留现有下载卡片与滚动位置；切月、返回全部及搜索会取消过期分页。月份总数仍显示全月统计，搜索沿用200条请求上限。电脑WebView、浏览器与Android使用同一页面；数据及配对保留在原项目`data/`。

<p align="center">
  <img src="static/screenshot.png" width="800" alt="LinkFlow 界面截图" />
</p>

## 功能特点

- **双向内容时间线**：各设备与电脑双向即时呈现，清晰的时间戳与设备名称标识，设备名称可在设置里修改。
- **免装 App**：电脑启动服务，手机、平板或其他电脑扫码即可在浏览器打开；配对二维码携带随机令牌，支持 PWA「添加到主屏幕」。
- **全格式多媒体支持**：
  - 📝 **文字**：一键复制。其他设备发送的文字会自动同步至 Windows 剪贴板。
  - 🖼️ **图片与各类文件**：图片作为标准文件无损直发并保留原图；大于 300 KB 的 JPG/PNG/BMP 照片还会自动生成一张压缩图（长边最多 1920 px），卡片上可分别打开原图和压缩图，方便粘贴到笔记等处。以极简文件卡片统一呈现，支持一键下载与本地资源管理器定位。
  - 📄 **任意文件**：PDF、视频、音频、ZIP、Word、代码文件等统一展示；单文件上传上限为 256 MB。
  - **批量发送**：文件传输列表显示每个文件的进度和保存结果，失败项可单独重试。
- **快捷交互**：
  - 💻 **截图即发**：在窗口中直接按 `Ctrl + V`，剪贴板中的截图秒速上传。
  - 📂 **拖拽上传**：将任何文件直接拖入浏览器窗口即可投放。
  - 📷 **手机直拍**：手机、平板端点击相机图标直接调用后置/前置摄像头拍照上传。
  - 🔍 **即时搜索**：按回车或输入关键字实时过滤历史记录。
  - 🌓 **深色/浅色模式**：自由切换，夜间使用更舒适。
  - 📌 **系统托盘常驻**：后台常驻任务栏托盘，左键/双击即刻打开主界面；右键菜单支持一键复制连接地址、打开文件目录与优雅退出。
- **本地优先与局域网保护**：
  - HTTP、WebSocket 和文件下载均校验配对令牌，跨站请求会被拒绝。
  - 剪贴板、设置和资源管理器操作只能从 Windows 主机调用。
  - 数据保存在本地 `data/messages.db` 和 `data/files/YYYY-MM/`；配对令牌保存在 `data/config.json`。

## 技术栈 (Tech Stack)

- **C# / .NET 10**，WinForms 窗口外壳 + 系统托盘（原生右键菜单，按显示器真实 DPI 渲染）。
- **WebView2** 承载界面：`static/` 下的网页由各设备和电脑端共用。
- **ASP.NET Core Kestrel** 提供局域网 HTTP / WebSocket 服务；**SQLite** 保存消息记录。

旧版 Python/PyQt 实现保留在 [v0.2.2](../../releases/tag/v0.2.2)。

## 快速开始

可下载 [Windows x64 便携包](../../releases/latest)，解压后运行 `LinkFlow.exe`。便携包需要 .NET 10 Desktop Runtime、ASP.NET Core Runtime（均为 x64）和 WebView2 运行时。升级前退出旧版，将新程序和 `static/` 文件覆盖到原目录，保留原有 `data/`，消息、文件和设备配对会继续保留。

从源码编译需要 Windows 10/11、[.NET 10 SDK](https://dotnet.microsoft.com/download) 和 WebView2 运行时（Windows 11 已自带）。

在项目目录用 PowerShell 7 运行：

```powershell
pwsh -File .\build.ps1
```

脚本会编译到 `dist\`，在桌面创建 **LinkFlow** 快捷方式并启动；之后直接点桌面图标即可。

项目内的 Windows 日用更新使用 `scripts\Update-LocalDaily.ps1`。用 `-Target` 指定现有日用目录可沿用原快捷方式。脚本先暂存和检查完整包，再切换目录，并用 `LinkFlow.root` 固定项目数据位置。传输仍在进行时，优雅退出请求会被拒绝。

- **退出**：右键托盘图标选择「退出」，或运行 `dist\LinkFlow.exe --stop`。
- **查看日志**：右键托盘图标选择「查看运行日志」；日志保存在 `data/linkflow.log`，会自动轮转。
- **防火墙**：首次启动时如 Windows 防火墙询问，需允许 LinkFlow 访问专用网络，其他设备才能连接。

### 其他设备连接：
1. 确保设备与这台电脑连接到同一个 Wi-Fi。
2. 在电脑界面打开右上角菜单，选择 **「配对二维码」**。
3. 使用手机相机或浏览器扫描带配对令牌的二维码（也可复制链接到平板或其他电脑的浏览器打开），即可开始双向传输。

首次配对后，浏览器会保留配对信息。更换电脑或配对失效时，扫描目标电脑当前的二维码即可重新配对。

版本更新记录见 [CHANGELOG.md](CHANGELOG.md)。

上传回滚回归测试：`dotnet run --project tests/UploadRegression/UploadRegression.csproj -c Release`。测试在临时目录创建 SQLite 数据库，并主动拒绝插入；不启动窗口或网络监听，不读取已有 `data/`，也不操作剪贴板。

## 开源协议

本项目采用 [MIT 许可证](LICENSE)。
