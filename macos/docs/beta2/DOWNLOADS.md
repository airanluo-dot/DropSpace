# 0.1.0 Beta 2 下载、可选组件与更新

## 从 Beta 1 升级

**请用 Mac DMG 手动升级。** 公开 Beta 1 要求清单中的 Windows 基线为 `v0.3.2-beta.7`，会拒绝采用 `v1.4.0-beta.1` 的 Beta 2。Beta 2 的助手只安装比自身更新的版本。

1. 退出 DropSpace，备份整个 `~/Library/Application Support/DropSpace/macOS` 目录。使用自定义资料目录时，备份实际目录。
2. 按[安装说明](../DISTRIBUTION.md)核对同一构建的摘要，将应用复制到“应用程序”，推出磁盘映像后启动。此版本使用本地临时签名，未使用 Developer ID 签名，也未获 Apple 公证。
3. 首次启动会迁移工作区。SQLite 快照不含附件。退回 Beta 1 前须退出两个版本，并恢复完整的旧资料目录。

后续自动安装为实验功能，默认关闭。在“设置 → 更新 → 安装记录”中，成功更新后可以定位旧版本备份。安装失败或已回滚，且未安装的候选包仍在原处时，另有“在访达中显示未安装的候选包”按钮。它只定位文件，不会启动或删除应用。恢复应用包不会还原数据库。

## Windows 对照

以 Windows `v1.4.0-beta.1` 的 `5bc2a79` 为基线，复核至 `f0febba`。模型选择见[歌词](LYRICS.md)，播放器组件见[音乐](MEDIA.md)。

| Windows 入口或实现 | macOS 实现 | 行为与边界 |
|---|---|---|
| `Views/Settings/DownloadPanel.cs`、`NativeSettingsEditor.cs` | `DownloadViews`、`DownloadLimitEditor`、`WorkspaceModel` | 自定义下载、目录选择、可选文件名、打开目录、进度与状态、暂停、恢复、取消、重试、定位、移除历史和更多记录。每次增加 50 条终态记录，保留使用中的任务。并发文件 1 至 3 个，手动连接 1 至 256 个，速度 0 至 1024 MiB/s，0 为不限速。拖动和键入共用 400 毫秒合并保存，松开、离开页面和退出时提交。新安装默认自动，旧版已有的手动上限会保留。 |
| `Downloads/DownloadConnectionBudget.cs`、`DownloadConcurrencyController.cs`、`AdaptiveDownloadScheduler.cs`、`DownloadBandwidthLimiter.cs` | `DownloadBudget`、`DownloadConcurrency`、`DownloadRetry`、`DownloadObservation` | 普通文件、模型、模块和整包更新共用任务数、连接池和带宽。自动模式在 256 个连接内分配，参考实时吞吐、活跃任务、限速和服务端拒绝。降低上限时让已有连接完成，提高上限时可拆分尚未写入的区间。仅对暂时性失败重试，识别 HTTP 429、503 和 Retry-After。 |
| `Downloads/RangeDownloadFile.cs`、`HttpRangeDownloader.cs`、`ParallelHttpFileDownloader.cs` | `HTTPDownloader`、`ParallelHTTPDownload`、`DownloadRanges`、`DownloadRangeFile`、`DownloadRangeLedger`、`DownloadStaging` | 通过 URLSession 验证强 ETag、范围与长度，支持的服务器直接写入同一临时文件，按未写区间恢复。慢读者交还已写位置后才重新分配余量，包括最后 1% 的尾段。服务器忽略范围请求时可复用完整响应。普通文件无需合并和整文件 SHA-256 复读，模型、模块和更新仍独立校验摘要。 |
| `DownloadManager.cs`、`OutputReservationService.cs` | `DownloadManager`、`DownloadJournal`、`DownloadOutput`、`WorkspaceItems.finishedDownload` | 在目标卷隐藏目录按任务预留文件名，记录大小、设备、文件标识和修改时间后，以排他重命名发布。外部程序占用名称会换名，移除历史保留成品。分任务记录可单独恢复，迁移 Beta 1 的 `history.json`、连续前缀与旧分段。遇到损坏行保留原记录，回收失败可以重试。只向最近文件登记已发布的普通下载。 |
| `DlcManagerService.cs`、`AiModelPackageService.cs` | `AIModelViews`、`NativeAIModels`、`AIModelStore`、`AIModelCatalog` | 显示模型用途、来源、体积、已安装状态、传输与清理进度，支持确认、取消、继续、修复和删除。分块写入一个临时模型文件，逐块和整文件都校验，许可证单独校验。按模型隔离安装，下载另一个模型不会独占当前模型的推理入口。稀疏文件按实际占用统计。 |
| `FeatureModuleInventoryView.cs`、`OfficialModuleCatalog.cs`、`ModulePackageStore.cs` | `ModuleViews`、`NativeModules`、`OfficialModuleCatalog`、`ModulePackageStore`、`ModuleArchive` | 只在明确刷新时请求官方 Mac 目录。下载进度、取消、兼容性、安装、启停、升级、卸载、清理和确认清除数据各自保留。目录目前没有公开的 Mac 功能模块，界面说明空目录。旧演示模块只允许停用、卸载和清理，不进入启动、菜单和动作。 |
| `FeatureModuleRuntime.cs`、`ModuleContracts.cs`、`ModuleWorkerClient.cs` | `FeatureModuleRuntime`、`ModuleLifecycle`、`ModuleContracts`、`ModuleWorkerClient`、`ModuleGuardian` | 启动先验证各安装包，再从依赖叶节点判定能否使用，循环依赖不会激活。运行中和正在启用的模块保留所需依赖，间接依赖也受保护。下载不阻塞其他模块设置，整页字段一次验证、一次提交，逐字段 Agent 编辑保留其余声明值。新进程握手、设置和状态落盘后才切换版本。清理失败可重试，主记录和备份都损坏时保留数据，等待本机明确清除。 |
| `UpdateService.cs`、`ResilientUpdateSource.cs`、`GitHubReleaseUpdateSource.cs`、`App.xaml.cs` | `MacUpdateSettingsView`、`NativeUpdateService`、`MacUpdateStore`、`Updates` | 显示版本、检查时间、稳定或测试通道、发布说明、下载位置和安装历史。启动先异步恢复可用更新包，自动联网检查每次启动最多一次。官方 Pages 通道失败时从同仓库 GitHub Releases 筛选 Mac 标签。只允许同标签、同平台匹配资产。从 Beta 2 起，合法的 Mac 更新清单可以采用较新的 Windows 参考版本。切换通道让旧结果失效，失败安装不自动反复重试。只有用户开启自动安装且刚由自动下载取得的包可以触发自动重启。手动下载、恢复和 Agent 操作均保留待安装状态。 |
| Windows 安装器交接与恢复 | `UpdateArchive`、`DropSpaceUpdateHelper/UpdateHelper.swift`、`UpdateSwap.swift`、`NativeUpdateService.acknowledgeLaunch` | 对私有副本验证大小和摘要，检查 ZIP、App 标识、版本、arm64 可执行文件和本地签名完整性。辅助进程接管后主程序才退出，同卷交换完整 App，正常启动回执到达后保留旧包。新进程启动失败时确认进程已停再回滚。更新和回滚保留原资料目录、钥匙串命名空间、共享后端和接收目录，隔离验证使用传入的测试配置。只读安装位置提供手动 DMG 路径。 |
| `Services/Agent/PackagesAgentDomain.cs` | `AgentPackages`、`AgentMedia`、`NativeAgentAccess` | 对应 7 个普通下载、5 个 DLC、11 个模块和 6 个更新命令，共 29 个。读取和操作均调用原服务。下载或删除模型、连接或断开网易云、清除模块数据、安装更新进入本机确认。在 Agent 发起的检查或下载之后，安装须另行确认。 |

网易云组件在 DLC 清单中沿用 `netease-music-enhancement` 标识，连接动作复用音乐页的辅助功能权限和播放器允许列表。适配器随 App 内置，传输大小为零，没有可取消的文件下载。断开连接保留用户的播放器和音乐文件。Windows 的 CUDA 和 Visual C++ 运行库不适用于 Apple Silicon。

### 操作和辅助功能

下载、组件、模块和更新页使用原生 SwiftUI 按钮和 SF Symbols。VoiceOver 会读出模型操作对应的包名。连接数和带宽支持滑块、数字框、步进器、方向键及 VoiceOver 调整。“打开文件夹”会创建缺失的目录，已完成的任务优先在访达中定位文件。

模型卡片、音乐设置和 Agent 确认显示含许可证的精确下载量。两款模型分别为 1,908,539,831 和 7,981,940,531 字节。检查、安装和删除失败可在原组件重试。手动清理只处理当前模型，启动时恢复全部待清理记录。

## 定向检查

### Apple Silicon

- [9c51a0e 打包](https://github.com/airanluo-dot/DropSpace/actions/runs/48981996091)通过 DMG 和 `DropSpaceUpdateHelper --verify-release` 检查，覆盖清单、摘要、系统解压与签名。校验过程没有替换应用。
- [6015a4d 窗口](https://github.com/airanluo-dot/DropSpace/actions/runs/48982722437)核对下载、DLC 和更新页面，用于调整网址提示、并发数对齐、限速刻度与重复状态。后续构建的验证范围见[验证记录](VERIFICATION.md)。

### 隔离的替换与回滚

[review-swap.py](../../scripts/review-swap.py) 仅在 GitHub 托管的 Apple Silicon 构建机上按需运行。打包成功后，将公开 Beta 1 ZIP 放入 `RUNNER_TEMP`，执行 `python3 macos/scripts/review-swap.py --beta1-zip "$RUNNER_TEMP/DropSpace-macOS-beta1.zip"`。

脚本按[原始发布记录](../evidence/beta1-public-release-2026-10-21.json)验证旧包，检查两个正式助手各自拒绝此次更新。独立程序使用临时父进程和两份合成的旧资料，直接调用助手的[交换事务](../../Sources/DropSpaceUpdateHelper/UpdateSwap.swift)。

- 成功场景检查新应用启动回执、旧包备份、数据库迁移、文本和附件。
- 失败场景把 Beta 2 新增的布尔字段写成字符串，让启动在打开数据库前中断。等待 45 秒无回执后，助手须先确认新进程已停止，再恢复并启动旧应用。脚本核对原始配置、五条记录和附件。

这两个场景不经过公开更新源，不验证迁移后自动降级或浏览器下载后的 Gatekeeper 弹窗。

### Linux 隔离检查

使用 Swift 6.2.3 和临时目录。Darwin 文件接口、URLSession 流、散列和系统版本使用临时适配。没有运行 AppKit、Finder 或 Security.framework。

| 范围 | 结果 |
|---|---|
| 传输 | 16,777,219 字节文件的末尾 128 KiB 限速后，其他请求从未写入位置继续。SHA-256 为 `aa4b9bb6fe503123df159e5cef142033e8561b9361dd41f0ea241e15242dbfb6`。另一次请求遇到 12 次 HTTP 429 后完成，连接和任务占用归零。 |
| 恢复和历史 | 在 1,441,792 字节暂停并关闭后，从同一位置恢复。手动单连接切到自动后摘要一致。已验证损坏行、四个旧分段、同名冲突、发布中断、目录别名、移除历史保留成品与 0、1、50、51、500 条分页。 |
| 模型 | 用 16,777,219 和 33,554,438 字节的缩小样本验证稀疏文件、已写入的 1 MiB、分块与整包摘要和许可字节。两个模型同时清理失败后，逐项重试互不影响。零字节临时文件及单独遗留的请求记录仍能清除。 |
| 模块和 Agent | 合成模块覆盖依赖链、循环、缺失依赖、未知字段、无效布尔值、超过 4096 个 UTF-16 单元的输入和损坏状态。Agent 适配覆盖两项模型、网易云内置组件、用户取消及未安装播放器。 |
| 更新包 | 混合版本筛选、通道切换、离线恢复、越界路径与摘要不符均按预期处理。用合成 arm64 头、DMG 与 Python 解压分别验证修改 ZIP、DMG、可执行文件后被拒。模拟更新来源时仅新自动下载进入自动安装准备阶段。 |
| 交接与恢复 | 检查两份实际 ZIP 目录和双版本配置解析，验证父进程退出。若等待回执时取消且新进程拒绝退出，助手返回 75，保留恢复记录，不再次交换。十种阶段中仅失败与回滚可定位未安装候选目录，移走的目录、普通文件和符号链接均不显示。 |
| 打包 | 用模拟返回值核对 `cd7977d` 的磁盘映像创建流程。仅当系统报告资源忙时，分别等待 2 秒、4 秒重试，最多尝试三次。其余错误立即停止。 |

仍需在相应环境验证真实外部卷、网络中断、官方模块进程及浏览器下载后的安装与权限迁移。
