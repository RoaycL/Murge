# Windows 发布

当前源码只构建 WinUI 3 应用。开发分支的构建产物用于验证，已发布的安装包请在 [Releases](https://github.com/RoaycL/Murge/releases) 核对版本和说明。

## 工作流

| 入口 | 用途 |
| --- | --- |
| `.github/workflows/ci.yml` | 仓库检查及自动化测试 |
| `.github/workflows/winui-build.yml` | Windows x64 和 ARM64 构建、NSIS 打包及 Windows 验证 |
| `.github/workflows/release.yml` | 从版本标签生成安装包、签名和发布材料 |

应用版本在 `package.json` 与 `desktop-core/Cargo.toml` 中保持一致，同时更新 `package-lock.json` 和 `desktop-core/Cargo.lock` 中的应用版本。在 `docs/CHANGELOG.md` 写入对应版本的发布说明，从 `main` 的目标提交创建带 `v` 前缀的版本标签。发布前请在目标提交核对 CI 和 Windows 构建结果，另行记录[Windows 实机验收](WINDOWS_ACCEPTANCE.md)中实际完成的项目。

提交到 `main` 的拉取请求使用临时密钥验证签名流程。在 `main` 手动触发 `release.yml` 会调用正式签名流程，但不会创建 Release 或移动更新源。推送版本标签才会执行发布步骤。

## Windows 代码签名

正式版和 Beta 的两个架构共用 [Windows 发布证书](../winui/publisher.crt)。Windows 构建先对主程序、应用 DLL、Rust DLL 和 TUN 服务做 SHA-256 Authenticode 签名，NSIS 在嵌入卸载器之前对其签名，最后签安装器。第三方程序保持原样。签完后再计算安装包摘要和应用更新签名。

发布步骤通过 Actions Secrets 读取 `MURGE_WINDOWS_PFX`（含私钥的加密 PFX 的单行 Base64）和 `MURGE_WINDOWS_PASSWORD`。轮换时应一起更新两个密钥和仓库中的公开证书，在 `main` 演练并核对两种架构的证书指纹。缺少密钥、证书不匹配、过期或验签失败都会阻止发布。私钥、密码和 PFX 不应放在仓库或构建输出中。

自签证书不会自动获得 Windows 信任，系统仍可能提示未知发布者。安装器不会将证书加入信任库。下载页的 `Windows-Signer.cer` 仅用于核对签名者。可用下列命令比较证书指纹，文件完整性另请核对 `SHA256SUMS.txt`。更新客户端始终独立验证 `.sig`。

```powershell
Get-FileHash .\Windows-Signer.cer -Algorithm SHA256
Get-ChildItem *-setup.exe | ForEach-Object { (Get-AuthenticodeSignature $_.FullName).SignerCertificate.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256) }
```

## 生成和检查安装包

按 [WinUI 构建说明](../winui/README.md)分别编译和打包 x64、ARM64。每个架构在 `out/winui-setup/<架构>` 下生成 `<产品名>_<版本>_<架构>-setup.exe`、`.cer` 和 `.sha256`。正式更新还要求发布签名。

独立 Rust 命令行工具 `tools/release-signer` 负责安装包签名。`scripts/release-assets.mjs` 调用它，核验两种架构的安装器并生成 `.sig`、`latest.json` 与 `SHA256SUMS.txt`。在仓库根目录可以用临时密钥演练这一步。请先构建两个架构，再将两个安装器复制到同一个全新目录。

```powershell
$version = (Get-Content -Raw package.json | ConvertFrom-Json).version
$stage = New-Item -ItemType Directory -Path "out/signing-test-$version"
Copy-Item out/winui-setup/x64/*-setup.exe,out/winui-setup/arm64/*-setup.exe -Destination $stage
cargo build --locked --release --manifest-path tools/release-signer/Cargo.toml
node scripts/release-assets.mjs --version $version --tag "v$version" --dir $stage.FullName --dry-run
```

演练使用一次性密钥，不读取正式签名密钥。演练文件仅用于核对流程，不能发布到正式或 Beta 更新源。发布工作流使用与 `desktop-core/updater.json` 中公钥匹配的发布密钥。应用更新签名与 Windows Authenticode 是不同的机制。

## 更新渠道

| 标签 | GitHub Release | 更新源 |
| --- | --- | --- |
| `vX.Y.Z` | 正式版 | `update-stable`，以及尚无更高版本的 `update-beta` |
| `vX.Y.Z-beta.N` | 预发布 | `update-beta` |

`desktop-core/src/updates.rs` 和 `desktop-core/src/updates/native.rs` 实现 Rust 原生更新。安装版在「更多 → 关于」中选择是否包括 Beta 版本。客户端检查版本顺序、安装包签名以及签名绑定的版本与文件名。关闭 Beta 后，只有高于当前版本的正式版才会触发升级。

`scripts/release-feeds.mjs` 决定哪些固定更新源需要更新，包括旧客户端兼容渠道。下载应用时请选择明确版本的 Release。固定更新源中的 `latest.json` 供客户端读取。

## 历史版本与回退

旧版界面源码保存在 [tauri-legacy](https://github.com/RoaycL/Murge/tree/tauri-legacy)（`04c6b86`）。更早的 Electron 代码保存在 [electron-legacy](https://github.com/RoaycL/Murge/tree/electron-legacy)，最后一个版本为 v0.9.38。各版本记录见[更新日志](CHANGELOG.md)。

切换前先[导出并保留升级前的备份](CONFIG_BACKUP.md)。需要回到旧版时，从托盘退出应用，**完整卸载新版后安装 [v1.2.1](https://github.com/RoaycL/Murge/releases/tag/v1.2.1)**。不要覆盖降级。
