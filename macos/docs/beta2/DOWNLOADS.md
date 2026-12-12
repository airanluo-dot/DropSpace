# 0.1.0 Beta 2 下载、可选组件和更新核对

以 Windows `v1.4.0-beta.1` 的 `5bc2a79` 为基线，复核至仓库快照 `f0febba`。按设置页、普通下载、共享下载引擎、可选资源、模块运行时、整包更新与 Agent 调用核对。历史迁移以 macOS Beta 1 的日志格式为准。模型选择与歌词显示见[歌词核对](LYRICS.md)，播放器组件见[音乐核对](MEDIA.md)。

| Windows 入口或实现 | macOS 实现 | 行为与边界 |
|---|---|---|
| `Views/Settings/DownloadPanel.cs`、`NativeSettingsEditor.cs` | `DownloadViews`、`DownloadLimitEditor`、`WorkspaceModel` | 自定义下载、目录选择、可选文件名、打开目录、进度与状态、暂停、恢复、取消、重试、定位、移除历史和更多记录。每次增加 50 条终态记录，保留使用中的任务。并发文件 1 至 3 个，手动连接 1 至 256 个，速度 0 至 1024 MiB/s，0 为不限速。拖动和键入共用 400 毫秒合并保存，松开、离开页面和退出时提交。新安装默认自动，旧版已有的手动上限会保留。 |
| `Downloads/DownloadConnectionBudget.cs`、`DownloadConcurrencyController.cs`、`AdaptiveDownloadScheduler.cs`、`DownloadBandwidthLimiter.cs` | `DownloadBudget`、`DownloadConcurrency`、`DownloadRetry`、`DownloadObservation` | 普通文件、模型、模块和整包更新共用任务数、连接池和带宽。自动模式在 256 个连接内分配，参考实时吞吐、活跃任务、限速和服务端拒绝。降低上限时让已有连接完成，提高上限时可拆分尚未写入的区间。仅对暂时性失败重试，识别 HTTP 429、503 和 Retry-After。 |
| `Downloads/RangeDownloadFile.cs`、`HttpRangeDownloader.cs`、`ParallelHttpFileDownloader.cs` | `HTTPDownloader`、`ParallelHTTPDownload`、`DownloadRanges`、`DownloadRangeFile`、`DownloadRangeLedger`、`DownloadStaging` | 通过 URLSession 验证强 ETag、范围与长度，支持的服务器直接写入同一临时文件，按未写区间恢复。慢读者交还已写位置后才重新分配余量，包括最后 1% 的尾段。服务器忽略范围请求时可复用完整响应。普通文件无需合并和整文件 SHA-256 复读，模型、模块和更新仍独立校验摘要。 |
| `DownloadManager.cs`、`OutputReservationService.cs` | `DownloadManager`、`DownloadJournal`、`DownloadOutput`、`WorkspaceItems.finishedDownload` | 在目标卷隐藏目录按任务预留文件名，记录大小、设备、文件标识和修改时间后，以排他重命名发布。外部程序占用名称会换名，移除历史保留成品。分任务记录可单独恢复，迁移 Beta 1 的 `history.json`、连续前缀与旧分段。遇到损坏行保留原记录，回收失败可以重试。只向最近文件登记已发布的普通下载。 |
| `DlcManagerService.cs`、`AiModelPackageService.cs` | `AIModelViews`、`NativeAIModels`、`AIModelStore`、`AIModelCatalog` | 显示模型用途、来源、体积、已安装状态、传输与清理进度，支持确认、取消、继续、修复和删除。分块写入一个临时模型文件，逐块和整文件都校验，许可证单独校验。按模型隔离安装，下载另一个模型不会独占当前模型的推理入口。稀疏文件按实际占用统计。 |
| `FeatureModuleInventoryView.cs`、`OfficialModuleCatalog.cs`、`ModulePackageStore.cs` | `ModuleViews`、`NativeModules`、`OfficialModuleCatalog`、`ModulePackageStore`、`ModuleArchive` | 只在明确刷新时请求官方 Mac 目录。下载进度、取消、兼容性、安装、启停、升级、卸载、清理和确认清除数据各自保留。目录目前没有公开的 Mac 功能模块，界面说明空目录。旧演示模块只允许停用、卸载和清理，不进入启动、菜单和动作。 |
| `FeatureModuleRuntime.cs`、`ModuleContracts.cs`、`ModuleWorkerClient.cs` | `FeatureModuleRuntime`、`ModuleLifecycle`、`ModuleContracts`、`ModuleWorkerClient`、`ModuleGuardian` | 启动先验证各安装包，再从依赖叶节点判定能否使用，循环依赖不会激活。运行中和正在启用的模块保留所需依赖，间接依赖也受保护。下载不阻塞其他模块设置，整页字段一次验证、一次提交，逐字段 Agent 编辑保留其余声明值。新进程握手、设置和状态落盘后才切换版本。清理失败可重试，主记录和备份都损坏时保留数据，等待本机明确清除。 |
| `UpdateService.cs`、`ResilientUpdateSource.cs`、`GitHubReleaseUpdateSource.cs`、`App.xaml.cs` | `MacUpdateSettingsView`、`NativeUpdateService`、`MacUpdateStore`、`Updates` | 显示版本、检查时间、稳定或测试通道、发布说明、下载位置和安装历史。启动先异步恢复可用更新包，自动联网检查每次启动最多一次。官方 Pages 通道失败时从同仓库 GitHub Releases 筛选 Mac 标签。只允许同标签、同平台匹配资产。旧的 Windows 参考版本不再阻止后续合法 Mac 版本。切换通道让旧结果失效，失败安装不自动反复重试。只有用户开启自动安装且刚由自动下载取得的包可以触发自动重启。手动下载、恢复和 Agent 操作均保留待安装状态。 |
| Windows 安装器交接与恢复 | `UpdateArchive`、`DropSpaceUpdateHelper/UpdateHelper.swift`、`UpdateSwap.swift`、`NativeUpdateService.acknowledgeLaunch` | 对私有副本验证大小和摘要，检查 ZIP、App 标识、版本、arm64 可执行文件和本地签名完整性。辅助进程接管后主程序才退出，同卷交换完整 App，正常启动回执到达后保留旧包。新进程启动失败时确认进程已停再回滚。更新和回滚保留原资料目录、钥匙串命名空间、共享后端和接收目录，隔离验证使用传入的测试配置。只读安装位置提供手动 DMG 路径。 |
| `Services/Agent/PackagesAgentDomain.cs` | `AgentPackages`、`AgentMedia`、`NativeAgentAccess` | 对应 7 个普通下载、5 个 DLC、11 个模块和 6 个更新命令，共 29 个。读取和操作均调用原服务。下载或删除模型、连接或断开网易云、清除模块数据、安装更新进入本机确认。在 Agent 发起的检查或下载之后，安装须另行确认。 |

网易云组件在 DLC 清单中沿用 `netease-music-enhancement` 标识，连接动作复用音乐页的辅助功能权限和播放器允许列表。适配器随 App 内置，传输大小为零，没有可取消的文件下载。断开连接保留用户的播放器和音乐文件。Windows 的 CUDA 和 Visual C++ 运行库不适用于 Apple Silicon。

### 操作和辅助功能

下载、可选组件、功能模块与更新页均使用 SwiftUI 原生按钮及 SF Symbols。取消、移除历史与卸载分别使用叉号、圆圈减号和废纸篓。组件操作和下载进度向 VoiceOver 提供包名。保留模块作者提供的动作标题和标准确认对话框。连接数和带宽可用滑块、数字输入框、步进器、四向方向键和 VoiceOver 逐项调整。打开目录与 Windows 原生目录选择器一致，会创建尚不存在的目录，并直接交给 Finder 显示。已完成的任务优先定位成品。

模型下载、音乐设置和 Agent 确认使用同一套十进制容量和准确字节数，包含各自的许可证文件。检查、安装和删除失败都可以在原组件重试。清理只处理当前卡片的模型，启动恢复仍处理全体待清理记录。

## 本次定向检查

以下使用 Linux 上的 Swift 6.2.3 和临时隔离目录。编译使用实际 Core、下载、模块和更新逻辑，为 Darwin 文件接口、URLSession 流、散列和 App 依赖提供临时适配，更新场景使用合成系统版本。SwiftUI 视图做过语法解析。未向产品添加后台测试或公开演示模块。

- 本地 HTTP 服务器发送 16,777,219 字节，刻意减慢最后 128 KiB。后继请求从未写入位置继续。输出 SHA-256 为 `aa4b9bb6fe503123df159e5cef142033e8561b9361dd41f0ea241e15242dbfb6`。同名外部文件保留，下载改名，移除历史后文件仍在。另一个请求遇到 12 次 HTTP 429 后完成校验，连接和任务占用均归零，切回手动恢复上限 1。
- 传输至 1,441,792 字节时暂停并关闭下载服务。新实例从同一偏移恢复，传输途中从手动单连接改为自动，多段完成后的摘要一致。旧记录中同时放入一个坏行和 4 个各 96 KiB 的旧分段，可读任务恢复成功。模拟发布后、写入完成状态前的中断，再次打开服务只登记一次完成。
- 通过符号链接访问资料目录时，旧历史可迁移、移除，已校验的更新包可离线恢复。指向外部文件的历史记录链接仍会被拒绝，外部文件未改变。分别限定 0、1、50、51 和 500 条历史，较早的暂停及失败任务均保留。
- 在临时模型清单中，将单块和双块模型分别缩小到 16,777,219 和 33,554,438 字节，同时恢复稀疏临时文件。两者都保留最后一块开头的 1 MiB，除范围探测外没有重取这些字节。每块校验一次，双块模型另做一次全文件校验。许可文件另从测试服务器取得，进度总量始终包含许可字节。独立复算成品摘要一致。用独立的 Agent 适配验证原版两项模型、内置网易云连接清单、取消确认和未安装播放器时拒绝接入。
- 用合成模块验证合法依赖链、循环及其下游、缺失依赖、整页未知字段、非法布尔值和超过 4096 个 UTF-16 单元的输入。损坏的状态文件在明确清除前保持原样，旧示例可以退役。未启动实际 Mac 模块进程。
- 用混合版本列表和本地 ZIP 验证稳定版与测试版筛选、错误版本的摘要拒绝、越界解压路径拒绝、离线恢复、切换通道和同长度文件被修改后的拒绝。用合成安装记录验证正常资料目录不会带上测试标记，隔离目录在更新与回滚后保持原字符串，旧回执和口令不会传递。未替换真实应用。
- 运行打包脚本中的 ZIP 和清单生成逻辑，用应用的 Info.plist 模板、合成 arm64 头与 DMG 数据核对辅助进程的 `--verify-release` 校验路径。校验通过后原应用和目录结构不变。分别修改 DMG、ZIP、原可执行文件中的一个字节，三次均拒绝。此处以 Python 代替 `ditto`，未运行 Security.framework。正式打包命令还会在 Mac 上用同一辅助进程验证发布包，校验阶段不挂载 DMG、不启动或替换应用。
- 用可控的更新来源替代联网与安装进程，分别验证恢复、手动下载、Agent、新自动下载和超时。只有新自动下载进入自动安装准备阶段，检查超时仍记录时间。
- 检查公开 Beta 1 与首份 Beta 2 候选包的实际 ZIP 目录，核对双版本配置解析，并在独立进程退出时完成助手交接。用拒绝退出的进程替身模拟启动回执等待被取消，助手保留恢复记录、返回 75，未发起第二次交换。
- 同时为两套模型制造零字节临时文件和清理失败，分别重试。第一份清理完成且旧错误消失时，第二份待清理记录和文件仍保留。另核对只剩请求元数据的删除、文件异常修复后重新检查及原生 Agent 取消同意流程。验证新建多级中文目录、拒绝普通文件、相对路径和空字符，原文件内容不变。未在 Linux 调用 Finder。

## Apple Silicon 定向记录

- 构建 `9c51a0e` 的 [原生打包任务](https://github.com/airanluo-dot/DropSpace/actions/runs/48981996091) 在 Mac 上完成 DMG 校验，并通过 `DropSpaceUpdateHelper --verify-release` 检查清单、资源摘要、系统解压和签名。此流程没有替换已安装的应用。
- 构建 `6015a4d` 的 [隔离窗口核对](https://github.com/airanluo-dot/DropSpace/actions/runs/48982722437) 中查看了下载、DLC 和更新三页。根据截图调整下载地址提示、并发数对齐、限速刻度和更新页重复状态。上述记录对应指定构建，不代表未实测的后续改动。

## 从 Beta 1 升级

公开 Beta 1 的校验器要求 Windows 基线为 `v0.3.2-beta.7`，Beta 2 的实际基线为 `v1.4.0-beta.1`。旧助手会拒绝新版清单。Beta 2 的助手只允许安装比自身更新的版本，也会拒绝把 Beta 2 用作本次自动更新目标。升级请先退出并备份完整资料目录，再按[分发说明](../DISTRIBUTION.md)手动安装。数据库迁移后若要退回旧版，还需要恢复与旧版匹配的完整资料。

在打包后的临时 Apple Silicon 托管环境，可将公开 Beta 1 ZIP 放入 `RUNNER_TEMP`，显式执行 `python3 macos/scripts/review-swap.py --beta1-zip "$RUNNER_TEMP/DropSpace-macOS-beta1.zip"`。脚本对照[原始发布记录](../evidence/beta1-public-release-2026-10-21.json)核实下载内容，检查两版未修改的正式助手各自的拒绝结果。独立审查程序复用正式助手的父进程交接、原子交换、启动回执和失败恢复代码。成功场景核对新资料库及旧应用备份。失败场景在临时配置中给 Beta 2 新增的布尔字段传入错误类型，让启动在数据库迁移前中断，随后核对旧应用重启、配置、原工作区及附件。这个检查不覆盖公开更新源到安装的完整路径，也不能证明迁移后的降级可用。

## Mac 验收边界

仍需在 Apple Silicon 上实测拖动和键盘交互、Finder 外部卷、真实模型和官方模块进程、网络中断，以及两个不同版本间的应用替换、回执、失败回滚与 Gatekeeper 行为。Mac 安装使用本地临时签名，没有 Developer ID 签名或 Apple 公证。该方式只验证本地文件完整性。自动安装为实验功能，默认关闭。手动安装路径见[分发说明](../DISTRIBUTION.md)。
