# Murge

<div align="center">

**Another [Mihomo](https://github.com/MetaCubeX/mihomo) GUI**

[![Release](https://img.shields.io/github/v/release/RoaycL/Murge)](https://github.com/RoaycL/Murge/releases/latest)
[![License](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)

</div>

Murge 是一款 Windows 桌面客户端，用于管理 Mihomo 配置、代理策略和网络连接。当前源码只构建 WinUI 3 原生界面，已发布安装包的界面和功能请以对应版本的发布说明为准。

[下载与版本切换](#下载与版本切换) · [配置备份](docs/CONFIG_BACKUP.md) · [网络恢复](docs/NETWORK_RECOVERY.md) · [Windows 构建与验证](winui/README.md)

## 项目近况与反馈

目前 Murge 的功能已经满足我个人的日常使用需求，后续会围绕实际使用中的问题和大家的反馈持续改进。如果你发现 Bug，或希望添加新功能，欢迎提交 [Issues](https://github.com/RoaycL/Murge/issues)。Codex 和 Claude 老师会第一时间一起研究，排查问题、评估需求并推进开发。

反馈 Bug 时，请尽量附上应用版本、复现步骤、相关日志或截图；提出新功能时，也欢迎说明使用场景和期望效果，方便我们更快理解和处理。

欢迎加入 [Telegram 交流群](https://t.me/murgeapp)，分享使用体验、交流配置和讨论新功能。Bug 与功能请求建议同时提交 Issues，方便跟踪处理进度。

## 旧版演示

以下视频和截图来自旧版 Tauri 界面，供了解功能流程。WinUI 的页面布局、菜单和外观设置已有调整。点击下图观看约 40 秒的演示。

<a href="docs/media/murge-promo.mp4">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/media/promo-poster-dark.webp">
  <img alt="Murge 宣传视频" src="docs/media/promo-poster-light.webp">
</picture>
</a>

## 旧版界面截图

### 活动

查看网络延迟、实时上传下载速率、活动连接与应用流量。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/activity-dark.webp">
  <img alt="活动页面" src="docs/screenshots/activity-light.webp">
</picture>

### 概览

集中管理系统代理、TUN 模式、嗅探覆写和 DNS 覆写。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/overview-dark.webp">
  <img alt="概览页面" src="docs/screenshots/overview-light.webp">
</picture>

### 连接

查看活动与已关闭连接，按进程、域名、IP 或策略搜索，检查连接路径。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/connections-dark.webp">
  <img alt="连接页面" src="docs/screenshots/connections-light.webp">
</picture>

### 进程

按应用查看流量、连接数和程序路径。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/processes-dark.webp">
  <img alt="进程页面" src="docs/screenshots/processes-light.webp">
</picture>

### 策略

切换出站模式，查看策略组及当前选中的节点。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/policies-dark.webp">
  <img alt="策略页面" src="docs/screenshots/policies-light.webp">
</picture>

### 节点选择

展开策略组，查看节点延迟并切换节点。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/policy-nodes-dark.webp">
  <img alt="策略组节点选择" src="docs/screenshots/policy-nodes-light.webp">
</picture>

## 特性

### 代理与网络

- **系统代理** — 一键接管 / 还原 Windows 系统代理，记住接管前的设置，可选代理守护防止被其他软件改掉
- **TUN 模式** — 由独立的 Windows 核心服务创建虚拟网卡，让不使用系统代理的程序也能走代理
- **网关模式** — 开启后自动打开 IPv4 转发，把局域网设备的网关指向本机即可接管；「设备」页查看这些设备和它们的流量
- **局域网代理** — 向局域网提供 HTTP / SOCKS5 代理端口
- **DNS 与嗅探覆写** — 在不改订阅的前提下覆盖 DNS 和域名嗅探设置

### HTTP 解密与重写

- **HTTPS 解密（MitM）** — 生成并安装本机根证书，按主机名逐个开关
- **重写与映射** — 支持 Surge 模块语法，兼容 Loon、Quantumult X、Stash、Egern 的常见写法；URL 重写、请求头 / 响应体改写（含 jq）、本地映射
- **脚本** — 内置 JavaScript 引擎运行请求 / 响应脚本，模块参数可在界面中修改

### 配置与订阅

- **订阅管理** — 显示服务商提供的用量、剩余流量、到期时间与更新建议，可为每个订阅设置更新周期和提醒
- **覆写** — 逐步预览各项覆写，查看规则增删和顺序变化，对照出站模式、进程识别、TUN 和规则数的内核运行值
- **外部资源** — 统一查看并更新代理集合、规则集合、模块、脚本与地理数据库
- **Sub-Store** — 内置 Sub-Store，管理与转换订阅
- **配置备份** — 密码加密导出配置、订阅和 Sub-Store 数据，可上传到 HTTPS WebDAV；恢复前预览并检查版本兼容性

### 观察与诊断

- **活动与连接** — 延迟、实时速率、活动 / 已关闭连接、命中规则与策略链，规则和连接双向筛选，可从连接详情添加全局或仅当前配置的规则并观察新连接命中
- **进程与流量历史** — 按时段查看应用排行，按配置、策略或设备筛选流量趋势。策略和设备只统计采样到的连接，设备详情可核对历史标识
- **策略组** — 支持置顶、卡片与完整名称列表、国旗、延迟排序和筛选测速，保留手动选择、自动测速与故障转移
- **网络诊断** — 从活动、概览或关于页核对内核、Windows 监听进程、系统代理和 TUN 网卡。按诊断提示前往对应设置或日志，也可导出本次报告
- **日志与诊断报告** — 筛选并导出脱敏日志；诊断报告包含启动耗时、服务状态和端口归属，不含配置与订阅密钥

### 应用

- **签名自动更新** — 发现新版时显示更新说明和下载进度，签名校验通过后可重启安装。选择「稍后」会关闭该版本的自动弹窗，仍可在「关于」查看，正常退出时自动安装。GitHub 镜像只负责传输，可选「包括 Beta 版本」提前体验新功能
- **通用设置** — 分别选择切换节点、配置或出站模式时是否断开连接，可按需启用网页订阅导入
- **网络场景** — 默认切换前询问。能识别接入点或网关时，可逐个网络开启自动切换配置。场景仅保存在本机，托盘运行时也生效
- **全局快捷键** — 选用 Ctrl + Shift 或 Ctrl + Alt 搭配字母或数字，快速切换模式、系统代理和 TUN，或打开主窗口、诊断、连接和策略页
- **终端代理** — 从托盘复制 PowerShell、CMD 或 Git Bash 的设置和清除命令
- **开机自启与静默启动**，关闭窗口后可留在托盘
- **外观** — 浅色、深色、跟随系统，支持磨砂背景、强调色、字号与侧边栏布局
- **界面语言** — 在「更多 → 通用 → 语言」选择跟随系统、简体中文或 English，保存偏好设置后切换

## 下载与版本切换

前往 [Releases](https://github.com/RoaycL/Murge/releases) 选择版本，再按 Windows 系统架构下载 x64 或 ARM64 安装包。正式版标为 Latest，Beta 标为预发布版本。WinUI 构建要求 Windows 10 版本 2004（内部版本 19041）或更高版本，包括 Windows 11。安装包自带运行库，主窗口不需要 WebView2。

**切换版本前先[导出加密备份](docs/CONFIG_BACKUP.md)，保留升级前的备份和口令。** 两版共用程序目录、核心服务和用户配置。切换前请从托盘退出应用。旧版自定义 CSS 会保留，WinUI 使用[原生外观设置](docs/CUSTOM_STYLE.md)。

新版沿用原来的配置、规则、字号、强调色和窗口大小。原来存放在网页本地存储中的主题、侧栏顺序和活动页布局，需要在新版首次使用时重新设置。

如需回到旧版，请先从 Windows「已安装的应用」完整卸载新版，再安装 [v1.2.1](https://github.com/RoaycL/Murge/releases/tag/v1.2.1)。不要直接覆盖降级。若旧版无法读取新版导出的备份，请使用升级前保留的备份。旧界面源码保存在 [tauri-legacy](https://github.com/RoaycL/Murge/tree/tauri-legacy)。

目前不提供 macOS 版本。如需 macOS 客户端，可使用 [Surge](https://nssurge.com)。

## 技术栈

- **界面** 使用 WinUI 3、C# 和 .NET 10，源码位于 `winui/Desktop`。
- **桌面后端** 由 Rust 实现，主程序在同一进程加载 `desktop_core.dll`。配置、托盘和应用更新由 `desktop-core` 管理。
- **核心服务** 位于 `native/tun-service`，由 Go 编写，负责以系统权限运行 [Mihomo](https://github.com/MetaCubeX/mihomo) 和 TUN。

## 开发

在 Windows 上准备 PowerShell 7.4+、Node.js 22.12 或更高版本、Go 1.25、Rust stable（MSVC 目标）、.NET 10 SDK、Visual Studio C++ 桌面构建工具和 Windows SDK。打包还需独立安装 NSIS。以下命令在仓库根目录运行。

```powershell
npm ci
npm run kernel:prepare
npm run tun-service:build
npm test
./winui/build.ps1 -Architecture x64
node winui/package.mjs x64
```

安装器和校验文件位于 `out/winui-setup/x64`。ARM64 构建请将最后两条命令的架构都改为 `arm64`。具体工具链、Rust 测试和隔离验证步骤见 [Windows 构建说明](winui/README.md)。

另见 [发布流程](docs/RELEASES.md)、[多语言维护](docs/I18N.md)、[Windows 验收](docs/WINDOWS_ACCEPTANCE.md) 和 [HTTPS 解密与重写设计](docs/MITM_REWRITE.md)。

## 许可证

Murge 依据 [GNU General Public License v3.0](LICENSE) 开源发布。

第三方组件许可证详见 [THIRD_PARTY_NOTICES.md](resources/THIRD_PARTY_NOTICES.md)。

## 致谢

- [MetaCubeX/mihomo](https://github.com/MetaCubeX/mihomo) 
- [Surge](https://nssurge.com) 
- [mihomo-party-org/clash-party](https://github.com/mihomo-party-org/clash-party) 
- [clash-verge-rev/clash-verge-rev](https://github.com/clash-verge-rev/clash-verge-rev) 
- [xishang0128/sparkle](https://github.com/xishang0128/sparkle) 
