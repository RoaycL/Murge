# 品牌与重命名

`brand.config.json` 定义公共标识，字段约束见 `docs/schemas/brand.schema.json`。

| 字段 | 用途 |
| --- | --- |
| `productName`、`shortName` | 窗口标题、安装器名称和紧凑界面的显示名 |
| `appId` | 用户数据目录、通知标识、启动任务，以及服务名称等稳定标识的来源 |
| `executableName` | Windows 可执行文件基本名，服务模板与安装器使用同一名称 |
| `protocolScheme` | 保留的协议标识 |
| `companyName`、`copyright` | 安装器发布者和元数据 |
| `repositoryUrl`、`supportUrl` | 关于页与项目支持链接 |
| `legacyProductNames`、`legacyAppDataNamespaces` | 历史名称和可迁移的数据目录 |

## 重命名检查

1. 更新品牌配置，核对 `resources/icon.ico`、`resources/tray/`、`desktop-core/icons/icon.ico` 等图标。运行 `npm run brand:check`。
2. 先决定是否保留 `appId`、可执行文件名和协议标识。仅更换显示名称时应保持数据命名空间稳定。变更 `appId` 会影响已有配置和服务标识，需要单独设计迁移并记录回退方式。
3. 按 [Windows 构建说明](../winui/README.md)重新生成内核资源、服务模板与安装包。核对进程名、标题、通知、托盘和安装目录，验证服务接受本次安装的主程序。
4. 使用隔离测试环境验证升级、用户数据保留及卸载，检查旧安装器遗留的快捷方式和服务。

业务代码、IPC 通道和存储键应保持与品牌无关。仓库地址和数据目录使用显式配置，避免通过产品显示名称推断。
