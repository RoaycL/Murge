# Windows 原生界面

`winui3` 分支用 WinUI 3、C# 和 .NET 10 提供窗口与导航。应用在同一进程内加载 Rust 的 `desktop_core.dll`，复用现有配置存储、内核、托盘、系统代理、TUN 服务和退出恢复流程。后台仍使用 Tauri 的应用生命周期与插件，主窗口和托盘菜单均不创建 WebView。第三方 Sub-Store 控制台在默认浏览器中打开。

## 安装预览版

在 GitHub Actions 的 **WinUI 3 preview** 中选择成功构建，下载对应架构的 `winui-setup-x64` 或 `winui-setup-arm64`。解压后用 `Get-FileHash -Algorithm SHA256` 与同目录的 `.sha256` 比对，再运行安装器。需要 Windows 10 2004 或更高版本。

**这是未签名的整机安装包，会使用与现有桌面版相同的程序目录、服务和用户配置。** 试用前请备份配置并退出原版，建议先在测试系统使用。正式更新通道的安装包可能切回原版界面。不要与原版同时运行。

## 使用

- 从“活动”和“概览”查看流量、连接数、内核与服务状态。连接、进程、设备和策略支持查看实际运行数据。
- 连接中创建的分流规则保存在“规则 → 本地与覆写规则”。新建本地规则放在首位。已经建立的连接仍展示建立时命中的规则。
- “本地与覆写规则”按内核顺位显示本地规则和当前配置实际合成的覆写规则。编号与下方完整列表对应，中间可能有订阅规则。规则模式下先匹配先生效，排在 MATCH 之后的条目不会命中。停用、跳过和内核未确认的条目放在末尾，不分配编号。“编辑覆写”会打开整项覆写。
- 如果前面的精确域名或域名后缀已完整覆盖当前域名规则，页面会标出前面那条规则的编号和策略。这项提示只检查确定的域名覆盖关系，其他类型的规则请以新连接的命中记录为准。搜索后上下移动仅交换可见且状态相同的本地规则，隐藏规则的位置保持不变。
- “配置”管理订阅、文件和手写 YAML。“覆写”和“外部资源”管理订阅外的修改和资源。“更多”提供本地节点、DNS 查询、资源提供方、应用设置、日志及诊断导出。
- “更多 → 外观”可以切换跟随系统、浅色和深色，设置字体、强调色、侧边栏、高对比度和减少动态效果。原版自定义 CSS 会保留，WinUI 不解释网页样式。侧栏隐藏的页面仍可从“更多”访问。
- “磨砂效果”优先使用 Windows 桌面 Acrylic，无法启用时尝试 Mica。抽屉和浮层使用原生 Acrylic 画刷。关闭透明效果、启用高对比度或系统不支持时，窗口使用不透明背景。系统可能因省电、窗口失焦或远程桌面而降低透明度。

## 构建

需要 PowerShell 7.4 或以上、Node.js 22、Go 1.25、.NET 10 SDK、Rust MSVC 工具链、Visual Studio C++ 桌面构建工具及 Windows SDK。ARM64 交叉编译另需 ARM64 C++ 工具。在仓库根目录执行以下命令。

```powershell
$arch = 'x64' # 或 arm64
rustup target add x86_64-pc-windows-msvc aarch64-pc-windows-msvc
npm ci --include=dev
npm run kernel:prepare
node scripts/build-tun-service.mjs $arch
./winui/build.ps1 -Architecture $arch -Configuration Release
node winui/package.mjs $arch
```

`build.ps1` 生成 `out/winui/<架构>` 下的原生应用和运行库。`package.mjs` 补齐内核、服务、地理数据库与托盘资源，使用项目现有 NSIS 安装钩子生成 `out/winui-setup/<架构>`。只执行构建不会安装系统服务。

## 验证

```powershell
Push-Location src-tauri
try {
  $env:TAURI_CONFIG = '{"build":{"frontendDist":null,"devUrl":null},"app":{"windows":[]}}'
  node ../scripts/ci-tauri-tests.mjs --winui
} finally {
  Remove-Item Env:TAURI_CONFIG
  Pop-Location
}
./winui/smoke.ps1 -EvidenceDirectory ./out/winui-evidence
```

第二条命令需要先构建 x64 应用。脚本使用临时用户目录，验证无配置时的报错，并用清单锁定且核对过摘要的内核运行回环连接，检查概览、连接、策略、规则的实际控件数据。

`verify-install.ps1` 仅在全新的 GitHub 托管 Windows x64 环境执行。它验证静默安装、文件摘要和服务身份，启动已安装的程序，导入测试配置并检查规则优先级和策略切换，检查外观偏好保存、关闭透明和高对比度下的回退，在默认窗口和 720 × 540 大字号窗口分别用浅色和深色渲染 26 个页面，检查长错误消息、编辑弹窗、详情抽屉的滚动和收起行为，最后检查卸载清理。策略页单独校验抽屉打开、当前节点和收起状态，并截取策略组详情。小窗还会单独截取连接详情里的保存操作和可滚动设置页的底部。界面截图保存在 `winui-evidence`。`RenderTargetBitmap` 只采集 XAML 树，使用内置渐变底色，无法呈现桌面合成器的实际模糊或系统标题栏按钮。ARM64 执行交叉编译和打包。截图检查不涵盖每个交互，升级旧安装、系统重启以及真实网络的 TUN 数据流仍需单独验收。

### 导航图标

原生导航和工具栏复用 Vue 版的 Lucide 图形及 Sub-Store 标志。WinUI 的 `BitmapIcon` 使用 4 倍分辨率的单色蒙版，颜色随主题变化。蒙版和许可文件位于 `Desktop/Assets/Icons`，常规构建直接使用。更新图标时在安装了项目依赖和 `rsvg-convert` 的开发环境执行 `node winui/icons.mjs`。Sub-Store 标志来源及 GPL-3.0 许可见 `src/renderer/src/components/SubStoreIcon.vue`。
