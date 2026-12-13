# Windows 回退验收：把「想开」「已保存」「正在生效」分开

适用于一次性 Windows VM 的正式构建。**没有实机结果时只报告“未验收”。** `tools/windows-acceptance/check.mjs` 只读仓库或指定的本地 JSON，不启动应用、不查注册表、不修改网络。自测只写临时文件，测试用 PE 只有头部，不是可执行程序。不要把安装器、服务或 `scripts/tun-runtime-evidence.ps1` 放在日常使用的机器上跑。

## 先确认构建的确是这份代码

- 第一轮基线：`982942e6b3cbe873134106323c938288794ea7b6`。若从**第一轮单独补丁**还原，在 LF 干净检出上先 `git apply --check` 再 `git apply --index`，`git diff --cached --check` 应无输出，`git write-tree` 应是 `504c437d42576332c7af2a7e1e9c14825acc7c66`（59 个文件）。后续或合并补丁的树不同；不要叠加两次。记录待测提交、工作树差异和包 SHA-256，不能仅看版本号。
- 在含本工具的候选树根目录执行：

```sh
node tools/windows-acceptance/check.mjs source
node --test tools/windows-acceptance/check.test.mjs
```

`source` 只核对 Node 版本、直接依赖锁、应用标识、版本、安装方式和桥接入口。它不会安装依赖，也不代表能编译。`npm run tauri:bridge` 本轮已改为跑运行时契约测试；`npm run build` 只检查品牌、类型并构建网页，**不是安装包**。

### 一次性构建机，非宿主

1. 对照 `.github/workflows/tauri-build.yml` 配置 Node 22.12+、Go 1.25.x、稳定 Rust、所需 Windows MSVC 目标、对应架构的 C++ 工具链与 SDK。在还没产生 Rust 输出的干净目录运行 `npm ci --include=dev`、`npm run tauri:bridge`、`npm test`、`npm run build`；逐步检查退出码。完整 Rust 验证另按 `tauri-rust.yml` 准备绝对路径测试替身和资源，在 `src-tauri` 运行 `node ../scripts/ci-tauri-tests.mjs`，不要把只编译、跳过 ignored 或交叉编译算作执行通过。
2. **两版必须使用同一内核和地理库。** `npm run kernel:prepare` 通过 `releases/latest` 动态解析，不是固定使用仓库里的版本。只在受控构建机准备一次，核验并保留 `resources/` 下的 `mihomo-resolved.json`、`SOURCE_CODE.resolved.md`、`bin/<arch>/` 和 `geodata/`（含 `resolved-assets.json`），两版从同份资源构建。在各自源码下运行 `npm run tun-service:build`。不要再运行会重新准备内核的 `npm run package:tauri`。
3. 对每个架构分别执行以下命令；旧版可将检查工具单独复制到相同相对目录，只作核验。比较同架构两版的 `kernel` 和 `geodata` 指纹；`service` 也要留档，变更须可解释。检查器复用打包资源映射，核对 ZIP、服务模板、地理库完整性和服务 PE 架构，不验证上游签名、完整 PE 可执行性或构建来源。

```sh
node tools/windows-acceptance/check.mjs payload x64
node scripts/tauri-package.mjs x64
```

ARM64 改用 `arm64`。按 `ci-tauri-artifact.mjs` 在已配置 `RUNNER_TEMP` 的构建机复核主程序 PE 和 NSIS 校验和；目标分别是 `x86_64-pc-windows-msvc` 和 `aarch64-pc-windows-msvc`。打包不等于已签名或已验证更新。x64 运行结果不能替代 ARM64 真机或原生架构 VM。

## 一次性运行环境与证据

**软隔离不够。** `tauri dev` 使用临时存储和模拟代理；GUI smoke 将两个意图置为关。改 `APPDATA` 不会隔离当前用户代理、SYSTEM 服务、网卡或转发。使用具有本地控制台、与宿主和生产网隔离的 VM；不通过待测网络远程控制 VM。预置 WebView2、受控测试端点和无凭据假订阅，停用共享凭据、宿主目录和业务 VPN。先做干净快照 S0，安装后使用一次性普通账户与全新配置；保留第二份可回到“两个开关都关、已保存、内核运行”的快照 S1。每个用例从独立克隆开始。

1. 在 VM 内记下操作时刻、入口、预期模式、包哈希、设备架构、切换前后结果；用本地只读系统工具对比三个代理值 `ProxyEnable/ProxyServer/ProxyOverride` 的存在性、类型、内容，另核对服务子进程、端口归属、相关网卡、路由、DNS、转发和测试流量。敏感值只在 VM 内比对，不附原文。
2. UI 稳定后，从「关于」或「日志」导出诊断，复制同一时刻 `%APPDATA%\<brand.appId>\app-settings.json` 到隔离证据目录，期间不操作开关。用同一会话再取一对样本确认不反跳；不要混用不同时间或版本的数据。只交付固定分类的结果和证据编号，不上传完整设置、诊断、URL、代理值、密钥、原始日志。
3. 在同一候选源码树运行示例（将模式和架构替换为本轮预期）：

```sh
node tools/windows-acceptance/check.mjs state x64 proxy report.json app-settings.json
```

退出码：0 仅表示本次静态检查一致；1 为不一致或证据有告警；2 为参数错误、文件缺失、结构无效或资源检查阻断。缺证据一律不放行。模式为 `off|proxy|tun|both`，只用于**初始无系统代理、无同名网卡、服务和内核均运行**的稳态。工具不验证证据来源、时间配对、控制器可达性、实际流量、退出后恢复或原有外部代理值。

- `desired`：对照操作目标与 `runtime.*.desired`。诊断从 `SettingsStore.get()` 取值，可能来自内存，不是第二次读盘。
- `persisted`：独立核对磁盘的 `systemProxyDesired/tunDesired`，缺文件不默认判为关闭。最终还要重启实测。
- `proxy-phase/registry/mixed-owner`：启用须为 `enabled`，代理回环端口、mixed 监听和内核 PID 一致；关闭须为 `disabled` 且基线代理仍关闭。监听正确不代表请求成功。
- `tun-phase/service-or-adapter`：启用须为 `active` 且网卡可见；关闭须为 `configured` 且无残留网卡。服务本身可继续运行。另用隔离测试端点验证流量确实经过目标路径；本地回环或被规则绕过的 LAN 请求不能证明 TUN 生效。
- `incomplete-diagnostics`：先看 [诊断手册](DIAGNOSTIC_REPORT.md)。告警或缺日志不能解释成“没有失败”。

## 故障注入与回退判据

| 用例（各从 S1 开始） | 合格条件；未满足即保留证据并停止放行 |
| --- | --- |
| 页面启用、托盘停用；反向再做；两入口快速交叉 | 依次核对四种稳态。重复设值不反转，过期结果不能盖过最后一次已接受的操作；两处状态与写盘、实况一致。 |
| 延迟假订阅响应到人工放行；同时停用并改配置；再模拟断线、回包乱序和超时 | 停用不排在下载完成之后，晚到的旧响应不覆盖新内容。应用动作超时只算未确认，须读回；不盲重试、不报成功。 |
| 在 VM 测试夹具里仅使设置文件替换失败；分别测试开启、紧急关闭 | 开启未保存不得报告成功。关闭不能因写盘失败而留下流量接管；若旧意图仍在盘上，必须提示未保存与重启风险。恢复写条件后确认两开关确已关并写盘，再做重启验证。 |
| 模拟服务不可用、启用失败、回退失败；另测代理由独立测试程序接管 | 保留第一次失败原因和恢复结果；恢复未确认不能停掉仍被依赖的监听或丢掉恢复记录。已有外部代理不能被覆盖。本项按真实基线人工核对，不套用干净 VM 的 `off` 判据。 |
| 在暂存、写盘、应用后未回包三个边界分别中断，恢复或重启 | 只允许一份完整可解释状态，配置指针与实际内容相符；确认没有重复子进程、旧网卡、旧路由或错误重放。没有可控注入点则记未测，不能靠猜时序算通过。 |
| 保持开启从托盘退出；另测明确关闭后退出、再次启动、卸载 | 在**重启前**核对代理原值、无孤儿内核、路由/DNS/转发恢复。正常退出释放系统接管，不等于清除用户意图；重启按已保存意图恢复，明确关闭后不得再开启；卸载后另核对服务移除。 |
| 日志目录写失败后恢复 | 诊断记录失败阶段和计数，不含日志正文；恢复后新日志可写，旧告警可保留，失败记录不得伪装成已补写。 |

若断网、退出卡死、代理残留或出现不明系统状态，用 VM 控制台留存脱敏证据，停止该轮并回滚整个克隆到 **S0**。不用覆盖安装旧版来代替系统恢复，不批量停止匹配通配符的服务。回滚后与初始网络快照逐项核对；无法确认就销毁克隆。真实用户环境另见 [网络恢复](NETWORK_RECOVERY.md)，这份清单不是对宿主机操作的授权。
