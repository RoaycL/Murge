# Windows 原生预览

使用 WinUI 3 和 C# 实现原生窗口。应用通过同进程的 `desktop_core.dll` 调用 Rust，与现有桌面版共用控制器客户端、返回值校验和品牌配置。预览包独立运行，不会覆盖现有安装、接管特权服务或修改系统代理。

## 试用

1. 保持现有桌面版和内核运行，在 GitHub Actions 的 **WinUI 3 preview** 中下载与机器一致的 `winui-preview-x64` 或 `winui-preview-arm64`。
2. 在 Windows 10 2004 或更新版本的系统中完整解压，用同一 Windows 用户启动 `Desktop.exe`。这是未签名的独立预览包。
3. 在概览核对内核版本、模式、端口、流量与连接数。连接页可按域名或进程搜索，选中后可查看命中规则和策略链，也可以关闭该连接。
4. 策略页支持切换手动选择组的节点。关闭连接和切换节点会改变正在运行的内核，操作后会回读确认。这里不会写入原桌面版的节点偏好。
5. 规则页显示内核实际加载的规则及匹配顺序，支持搜索。当前版本没有本地规则编辑器。要编辑规则或管理系统代理、TUN、服务、订阅及更新，请继续使用现有桌面版。

预览版只读取当前用户 `%APPDATA%\<brand.appId>\core-settings.json` 的控制器端口和认证配置。每次请求重新读取，只访问回环地址，不使用系统代理，不接受重定向。未找到设置或内核离线时显示错误。不会启动第二个内核。

## 从源码构建

在 Windows 上安装 .NET 10 SDK、Rust MSVC 工具链、Visual Studio C++ 桌面构建工具和 Windows SDK。交叉编译 ARM64 还需安装 ARM64 C++ 工具。仓库根目录执行以下命令。

```powershell
rustup target add x86_64-pc-windows-msvc aarch64-pc-windows-msvc
./winui/build.ps1 -Architecture x64
./winui/build.ps1 -Architecture arm64
```

独立发布目录为 `out/winui/<架构>`。请使用脚本生成匹配架构的 Rust DLL 和 Windows App SDK 运行库。

## 验证

```powershell
cargo test --locked --manifest-path native/winui-core/Cargo.toml
pwsh -File ./winui/smoke.ps1 -EvidenceDirectory ./out/winui-evidence
```

第二条命令需要先构建 x64 包。它在独立的临时用户目录中依次验证无配置和真实内核已启动两种状态，逐一实例化四个原生页面并读取数据。测试下载仓库清单指定的内核，验证文件大小和 SHA-256，仅绑定回环地址，退出时清理测试进程和目录。可选参数 `-EvidenceDirectory` 指定测试画面的保存目录。CI 单独上传四张 PNG 到 `winui-evidence`。ARM64 仅交叉编译。真实服务安装、开机启动和原位升级不在此预览的验证范围内。
