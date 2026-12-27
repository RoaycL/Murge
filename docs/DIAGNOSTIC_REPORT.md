# 本地诊断报告

点击「更多 → 日志 → 问题排查 → 导出诊断」或「更多 → 关于 → 诊断 → 导出诊断报告」，Murge 会在本机生成相同的 JSON 文件，不自动上传。

报告包含一次应用启动的阶段耗时、当前内核/系统代理/TUN 状态、Windows 登录任务与核心服务状态、配置端口的监听 PID、系统代理注册表的启用状态与本机端口，以及最近两份应用日志中的错误**类别和次数**。启动耗时从应用进程初始化开始计算，不能直接等同于 Windows 开机耗时或外网恢复耗时。端口 PID 是采集瞬间的快照；端口若被其他程序重新占用，应重新导出报告。

报告不包含配置 YAML、订阅 URL、控制器密钥、原始日志、目标域名/IP 或网络请求。主机检查因权限或系统组件不可用而失败时，相关字段可能为 `unavailable` 或 `null`；`collectionWarnings` 单独标记日志采集问题。该操作只读，不启动/停止内核，也不修改系统代理或 TUN。

冷启动排查时，应同时查看 `startup.marks`、`runtime` 和 `host`：`kernel-ready` 只证明控制器已验证；`system-proxy-enabled` 与 `tun-active` 分别证明相应模式已完成启用；这些时间点本身不证明外网一定可达。应用当前只记录首次启动阶段，之后手动切换模式不会被误计入冷启动耗时。

## 五分钟排障：切换后断网、页面卡住或显示已开启但没生效

1. **先保留现场。** 记下出错时间（含时区）、应用版本、最后一次操作。若界面还在，先导出诊断，不要连续点开关。断网影响工作时，优先按[网络恢复](NETWORK_RECOVERY.md)恢复连接。
2. **区分开关与实际状态。** 对照 `runtime.systemProxy.desired`、`runtime.tun.desired` 和各自的 `phase`，再看 `runtime.kernel.phase`。期望开启但运行阶段不对，先查启动或回滚，不要先换节点。
3. **定位哪一层没接上。** 对系统代理，核对 `host.systemProxyRegistry` 是否指向本机，以及对应 `host.ports` 项的 `ownedByKernel`。若端口有人监听但明确不是当前内核，记下 PID，不要盲目结束进程。对 TUN，检查 `host.coreService` 与 `host.tunAdapterPresent`。遇到 `null` 或 `unavailable` 视为未知，不等于没有服务或适配器。
4. **把错误对到同一分钟。** 查看 `recentErrors[].lastAt`；`controller-auth`、`controller-unreachable`、`tun`、`system-proxy` 分开排查。若有 `collectionWarnings`，或日志时间早于故障，不能用空列表证明没报错。反馈时附上诊断 JSON、当时的操作及结果；不要附订阅链接、密钥或原始日志。

这些字段只能定位故障层，不能证明外网可达，也不能单靠摘要确认根因。恢复后如需重试，先一次只开一种模式。

## 核心服务升级或修复后仍无法启动

先按故障时间查本机应用日志里的 `[core-recovery]`，再对照诊断中的 `host.coreService` 和 `runtime.kernel.phase`。同一条恢复日志分别记录服务安装结果 `service` 和内核启动结果 `kernel`。具体原因见 `serviceDetail` 和 `kernelDetail`。

| 日志或提示 | 下一步 |
| --- | --- |
| `proxy restore blocked repair` | 代理还原失败，服务重装尚未开始。先核对系统代理原值和当前归属。 |
| `service=installed kernel=failed` | 服务已装好。按启动错误检查配置、端口和控制器，处理后点「重试启动」。 |
| `service=skipped` | 本次只重试启动内核。用 `kernel=running` 或 `kernel=failed` 判断结果。 |
| `service=previousRunning` | 升级未完成，旧服务已确认运行。另查 `kernel` 判断内核是否可用，按服务错误安排修复。 |
| `service=failed` | 查安装失败原因。即使 `kernel=running`，也不能据此判断服务已更新。 |
| `service=busy` 或 `service=cancelled` | 等另一项安装或卸载结束，或确认管理员授权后再试。 |
| `service=unconfirmed` | 安装程序可能还在运行。先核实服务状态，避免重复安装。 |
| `backup service before replacement` | 未覆盖现有程序。检查服务目录权限、文件占用和硬链接支持。 |
| `backup retained at` | 未能确认新服务已停止，或恢复旧程序失败。保留日志指向的 `.previous` 或 `.previous-*` 文件，检查 Windows 事件查看器的应用程序日志。不要清理服务目录。 |

安装包和应用内修复共用 `tun-service.exe --install`。只有退出码 `10` 和 `12` 表示本次失败原因已写入安装目录下的 `resources/tun-service/install-failure.txt`。安装包遇到以下三种情况会停止自动重装。

- `11` 表示另一个安装或卸载操作正在进行。
- `12` 表示旧服务已恢复运行，失败原因已记录。
- `13` 表示旧服务已恢复运行，但记录写入失败。不要用旧记录判断本次失败的原因。

## 日志缺失时的五分钟排查顺序

1. 先看 `collectionWarnings`，不要把空的 `recentErrors` 当作没有事故。`host-inspection-unavailable` 表示有系统状态未采到；`app-log-summary-unavailable` 表示目录或部分日志不可读，现有汇总可能不完整。
2. 出现 `log-write-failed` 时，查看 `logWriteFailure`。按 `stream` 确认是应用、内核还是 Sub-Store；`stage=directory` 检查日志目录是否被同名文件占用、父目录能否写入，`stage=write` 检查文件占用、写权限和剩余空间。`osCode` 为最近一次失败的系统错误码，可能为空。不要要求用户发送原始日志或订阅凭据。
3. `failedWrites` 是本次进程累计未确认的写入次数，`lastAt` 为最近一条失败记录的 UTC 时间。修复目录后触发正常操作，再导出一次比较两项；旧告警不会消失，未写入的旧记录也不会补写。
4. `log-flush-timeout` 表示队列未在 30 秒内处理完，`log-writer-closed` 表示写入任务已退出。保留当前报告，先查磁盘及应用进程，再决定是否重启。队列确认不等于断电持久化。
