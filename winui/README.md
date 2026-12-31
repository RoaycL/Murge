# Windows 原生应用

`Desktop` 使用 WinUI 3 和 .NET 10。主程序通过 `Desktop/Core.cs` 在同一进程加载 `desktop_core.dll`，后端入口位于 `desktop-core/src/winui/`。Rust 管理配置、托盘、更新与退出恢复，独立的 Go 服务以系统权限运行内核。仅 Sub-Store 管理页按需加载系统 WebView2，显示本机服务提供的页面。运行时不可用时仍可在默认浏览器打开。

## 安装与回退

安装前先导出[加密备份](../docs/CONFIG_BACKUP.md)，尤其要保留升级前的备份。安装器需要管理员权限，默认安装到 `%ProgramFiles%\Murge`。WinUI 和旧版共用程序目录、服务与配置，不要同时运行。

旧版源码保存在 [tauri-legacy](https://github.com/RoaycL/Murge/tree/tauri-legacy)（`04c6b86`）。回退时从托盘退出应用，**完整卸载新版**，再安装 [v1.2.1](https://github.com/RoaycL/Murge/releases/tag/v1.2.1)。需要恢复配置时优先使用升级前的备份。构建产物和已发布版本的区别见[发布流程](../docs/RELEASES.md)。

## 使用

- 「活动」和「概览」显示流量、连接数、内核及服务状态。「更多 → 通用 → 语言」可切换系统语言、简体中文和 English，点击「保存偏好设置」生效。
- 从「连接」创建的分流规则保存在「规则 → 本地与覆写规则」。新建本地规则排在首位。已建立的连接保留原来的命中记录。
- 「本地与覆写规则」按内核顺位显示本地规则和当前配置实际合成的覆写规则。编号与下方完整列表对应，中间可能有订阅规则。规则模式下先匹配先生效，排在 MATCH 之后的条目不会命中。停用、跳过和内核未确认的条目放在末尾，不分配编号。「编辑覆写」会打开整项覆写。
- 如果更靠前的精确域名或域名后缀已完整覆盖当前域名规则，页面会标出前面那条规则的编号和策略。其他类型的规则请以新连接的命中记录为准。搜索后上下移动仅交换可见且状态相同的本地规则，隐藏规则的位置保持不变。
- 「配置」管理订阅、文件和手写 YAML。「覆写」和「外部资源」管理订阅外的修改和资源。「更多」提供本地节点、DNS 查询、资源提供方、应用设置、日志及诊断导出。
- 「更多 → 外观」支持主题、磨砂背景、字体、强调色、侧边栏、高对比度和减少动态效果。隐藏的页面仍可从「更多」访问。旧版自定义 CSS 会保留，WinUI 使用[原生样式](../docs/CUSTOM_STYLE.md)。

## 构建要求

目标系统为 Windows 10 版本 2004（19041）及以上或 Windows 11。请在 Windows 上安装以下工具。

- PowerShell 7.4+、Node.js 22.12 或更高版本、Go 1.25、.NET 10 SDK。
- Rust stable、对应的 Windows MSVC 目标、Visual Studio C++ 桌面构建工具和 Windows SDK（含 x64 SignTool）。交叉构建 ARM64 还需要 ARM64 C++ 工具。
- 独立安装 NSIS 3。打包脚本默认使用 `%ProgramFiles(x86)%\NSIS\makensis.exe`。若安装在其他位置，将 `$env:MAKENSIS` 设为 `makensis.exe` 的完整路径。

## 编译和打包

从仓库根目录执行。准备内核后再构建服务，以便服务模板与本次使用的内核匹配。

```powershell
npm ci
npm run kernel:prepare
npm run tun-service:build
rustup target add x86_64-pc-windows-msvc
./winui/build.ps1 -Architecture x64
node winui/package.mjs x64
```

ARM64 复用上面准备的资源，另行构建以下目标。

```powershell
rustup target add aarch64-pc-windows-msvc
./winui/build.ps1 -Architecture arm64
node winui/package.mjs arm64
```

`build.ps1` 默认执行 Release 构建，先编译 Rust 库，再将 WinUI 程序、运行库和资源索引发布到 `out/winui/<架构>`。重建会替换该目录。`package.mjs` 校验并补齐内核、服务、默认配置、地理数据库和托盘资源，调用 `winui/installer.nsi` 及 `desktop-core/nsis/hooks.nsh`，生成 `out/winui-setup/<架构>` 下的安装器、`.cer` 公共证书和 `.sha256`。编译与打包都不会自行安装系统服务。

上述 Windows 命令使用临时开发证书进行 Authenticode 签名。签名期间证书只放在当前用户的个人证书库，结束后移除。只有[发布流程](../docs/RELEASES.md)使用 `--release` 和固定发布证书。非 Windows 环境的 NSIS 打包仅用于检查安装脚本，产物无 Windows 签名。

导航图标使用 `Desktop/Assets/Icons` 中的单色 PNG 蒙版，原生 `BitmapIcon` 根据主题着色。更新 Lucide 图形或 Sub-Store 标志时请保留相应许可和来源说明。

## 验证

以下命令适用于隔离的 Windows x64 测试环境。Rust 测试依赖清单指定的内核及 Node 测试程序。建议使用单独的 PowerShell 会话，避免测试环境变量影响后续操作。

```powershell
npm test
npm run tun-service:test
node scripts/ci-prepare.mjs
$env:MURGE_KERNEL_FIXTURE_COMMAND = (Get-Command node.exe).Source
cargo test --locked --manifest-path desktop-core/Cargo.toml --lib --profile winui --target x86_64-pc-windows-msvc -- --include-ignored
```

构建 x64 应用后，可在隔离测试环境运行 `./winui/smoke.ps1 -EvidenceDirectory ./out/winui-evidence`。脚本使用临时应用数据目录，先检查空配置，再下载并核对 `resources/mihomo-assets.json` 中指定的 x64 内核大小和 SHA-256，在回环地址测试概览、连接、策略和规则。

`verify-install.ps1` 仅供全新的 GitHub 托管 Windows x64 运行器使用。它检查静默安装、文件摘要、服务身份和卸载清理。安装版测试会启动实际程序，导入隔离配置，核对规则顺序和策略切换，检查不同窗口尺寸、字号和主题下的页面及抽屉，并验证切换英文和切回中文时的导航、控件和用户原文。

截图只包含 XAML 树，不含桌面合成器的实际模糊和系统标题栏按钮。运行 `-Upgrade` 模式时，脚本还会核对 v1.2.1 到候选版本的原地升级、卸载新版后重装 v1.2.1、服务状态与用户文件保留。既有生产配置的迁移、系统重启、ARM64 原生运行和真实 TUN 数据流仍需[单独验收](../docs/WINDOWS_ACCEPTANCE.md)。

首次安装可以选择目录。Program Files 以外的目录必须在本地 NTFS 磁盘上、路径中没有链接，且上级文件夹只有管理员能修改或改名，实际上就是盘符根目录下的文件夹（例如 `D:\Murge`）。安装器会把该目录设为管理员所有，只允许 SYSTEM 和管理员写入，普通用户只能读取和运行，以免特权 TUN 服务信任的文件被替换。升级时沿用已登记的目录并重新加固；已登记目录不满足这些条件时，安装器会询问是否用旧版自带的卸载程序卸载后重新选择位置，配置位于 `%APPDATA%`，不受影响。CI 的 `-Upgrade -CustomDirectory` 模式会在系统盘根目录下的自定义目录中验证 v1.2.1 原地升级与权限加固。
