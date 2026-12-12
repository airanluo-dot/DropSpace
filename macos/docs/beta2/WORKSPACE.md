# 0.1.0 Beta 2 工作区与文件中转核对

以 Windows v1.4.0 Beta 1 的 5bc2a79 为基线，复核到 f0febba。下表按操作路径列出对应实现。系统托盘和停靠状态栏的 Windows 专用行为不在本表范围。

| Windows 入口或实现 | macOS 入口或实现 | 操作与数据行为 |
|---|---|---|
| MainPage.xaml.cs、MainViewModel.Navigation.cs、MainViewModel.ItemSelection.cs、KeyboardShortcutPolicy.cs | MainView、WorkspaceLayout、WorkspaceProjection、NativeBridges、WorkspaceItemRow | 临时空间、剪贴板、已固定、最近文件共用原生列表。单选、多选、范围选择、回车、删除、退出搜索和快捷键按焦点路由，文本编辑保留系统行为。预览、文件定位、复制路径、保留到空间、移除和分享也可从上下文菜单访问。 |
| ItemProjectionService.cs、ItemCardViewModel.cs、SqliteItemRepository.Reads.cs | WorkspaceProjection、ItemQueries、ItemStorage、ItemContent、ItemPresentation | 搜索默认跨来源，支持再按来源、类型、可用状态、固定筛选。每页 200 项，接近底部自动加载，也可手动继续。按完全匹配、前缀、包含排序，以时间和 ID 决定同分项目的顺序。查询更换时取消旧请求。列表只读取摘要和小文本，复制、导出和拖出按需读取完整内容。 |
| ItemSelectionResolver.cs、MainViewModel.ItemSelection.cs、SqliteItemRepository.Removals.cs | BatchProjection、WorkspaceItemRow、WorkspaceItems、WorkspaceDragging、ItemStore | 批次折叠、展开、全批固定或取消固定、全批移除、拖出。搜索命中部分成员或列表尚未翻完时，全批操作仍按数据库实际成员计算。显式多选按可见顺序处理。 |
| OleFileDataClassifier.cs、VirtualFileMaterializer.cs、CardTextDrag.cs、LocalFileReferenceService.cs | NativeBridges、NativePromisedFiles、NativeDragSource、FileIntake、FileReferenceService、WorkspaceDragging | 普通文件和文件夹保留外部引用。Finder 拖入优先使用现有文件 URL，其次处理延迟交付的文件、图片、网址和文字。拖入时不预先展开承诺文件。拖出时验证文件或读取完整正文。失效引用可手动重新定位。从快速预览发起的重新定位在修复后继续预览。 |
| ClipboardCaptureService.cs、ClipboardAccessPolicy.cs、ClipboardImageReadLifetime.cs、ClipboardCaptureDiagnostics.cs | ClipboardCapture、WorkspaceNotices、WorkspaceModel | 暂停、恢复、拒绝读取提示与重试、按类型捕获、大小和数量限制、连续去重。屏蔽声明保密、瞬时、自动生成标记的数据以及本应用的回写。支持文件、文字和 PNG、JPEG、HEIC、GIF、WebP、TIFF 图片表示。跨设备收发与系统分享见 [设备与分享](CONNECT.md)。 |
| UndoCoordinator.cs、RetentionPolicy.cs、SqliteItemRepository.Removals.cs | WorkspaceItems、WorkspaceNotices、ItemStore、Storage | 最近一小时、今天、全部三个清理范围，按确认时的记录清单执行，保留固定项和之后到达的记录。移除和固定操作支持 8 秒撤销。应用重新启动可恢复有效撤销记录。到期清理分页处理归应用所有的载荷，外部文件只移除记录。 |
| FileRelayPanel.cs、RecentItemsService.cs、RecentFilePolicy.cs、SqliteItemRepository.Recent.cs | FileRelaySettingsView、RecentFiles、NativeFileRelay、RelayEventStream、RelayFileProbe、ItemRecentStore | 仅观察用户启用的本地文件夹直属项目。支持逐目录暂停、恢复、访问异常提示、过期和数量上限。发现新文件后间隔 900 毫秒复核写入稳定性，忽略临时文件。下载和本地动作完成后登记结果，同路径合并。保留到空间沿用原 ID。替换挂载卷后原引用可重新定位。 |
| QuickPreviewService.cs、PreviewProviderRegistry.cs、ReferenceWindow.cs、ReferenceWindowService.cs | WorkspaceLayout、WorkspaceActions、Dialogs、NativeReferenceWindow、ReferencePreview | Quick Look、文字预览、独立参考窗口、置顶、缩放、适应窗口、复制。从隐藏的工作区触发主窗口对话框时保留当前筛选和选择。Quick Look 支持复制、在 Finder 中显示、转入参考及保留最近项目。更换内容后旧异步结果失效。窗口打开时保留对应记录，源文件变化后复核。文本预览上限 2 MiB，图片按长边至多 4096 像素解码。存储文本可复制完整原文，外部文字文件复制显示部分。 |
| ItemActionRegistry.cs、QuickActionPreferencePolicy.cs、QuickActionDialogService.cs、HashActionService.cs、ZipActionService.cs、QrCodeActionService.cs | QuickActionRules、WorkspaceItemRow、WorkspaceActions、NativeActionJobs、NativeImageExport、Dialogs | 常用及更多动作按偏好排序，按所选项目决定可用性。支持 SHA-256、ZIP、二维码、图像转换、缩放、去除元数据、原图片导出和网址下载。打开、Finder 定位、系统分享、发送到设备或其剪贴板、局域网和加密分享复用各自的服务。 |
| ContentAgentDomain.cs | AgentContent、AgentStoredContent、AgentItemProjection | 37 个命令名逐项比对。查询只返回摘要，分段读取支持 UTF-16 和二进制偏移。清理、覆盖导出、打开和复制复用权限与确认流程。命令名对齐不代表每条命令都经过实机调用。 |

## 存储升级与边界

- v1 数据库转换前在数据目录创建独立 SQLite 快照，原始载荷仍在原位置。快照可能含剪贴板历史，需按用户数据保护。使用支持 FTS5 的 SQLite 时启用三元组索引，短查询及不支持该索引的环境仍可检索。
- 系统剪贴板的隐私标记由来源应用声明。未标记的敏感内容无法仅凭标记识别，用户可暂停或关闭捕获。文件锁按 macOS 协作锁语义工作，写入者可以不参与锁定。
- 文件中转不扫描历史目录。系统报告事件丢失时显示提示，不根据整目录扫描猜测遗漏项目。网络目录、根目录、符号链接目录和应用自身数据目录不作为观察源。参考窗口随本次应用会话关闭。

## 实际核验

- Linux 上用 Swift 6.2.3 对改动入口做语法检查，并编译相关 Core 与 SQLite 实现。在独立临时目录使用含 2 万余字符的旧记录核验迁移、快照、重开、重音和中文检索、同时间分页、长文本延迟加载、内嵌空字符、网址摘要、清理时新到项目与固定项保留、撤销。
- 使用临时 SQLite 记录核验 UTF-16 代理对边界、二进制分段读取、部分成员命中的批次统计与固定、撤销期间重新加入单个成员、参考窗口保留、278 条待清理记录分页、文件重定位和重复缺失事件。验证清理队列时未删除外部原件。
- 以临时文件及替代事件源验证等待到可用的两次采样、暂停后的旧回调、输出与观察合并、保留到空间、书签保留和挂载卷替换状态。替代事件源不覆盖 Apple FSEvents 的实际投递。
- 核对了 [Apple Silicon 隔离窗口记录 48981131297](https://github.com/airanluo-dot/DropSpace/actions/runs/48981131297) 的标准宽度和窄窗口。后续调整了重复文本、行间隔、窄屏标题与搜索栏、文字文件缩略图，以及文本和图片的直接预览入口。该次记录对应 8c7fa4c，早于这些调整。Finder 承诺文件交互、剪贴板隐私授权、真实磁盘切换、Quick Look、系统分享选择器及跨设备操作仍需要相应 macOS 环境验证。

## 单次安装升级验收

- 用 f0febba 的原始 DropSpaceCore、ItemStore 和 SQLite 编译生成 Beta 1 样本，核实工作区路径、数据库结构、大写 UUID、枚举原始值、日期纪元、固定状态、批次及 settings.json 字段。SQLite 的 created 使用 Unix 秒，JSONEncoder 默认的 createdAt 使用 2001 年起算的秒数。升级后长文本的 UTF-16 长度为 4105，完整正文含 4104 个 Unicode 标量和 4117 个 UTF-8 字节。
- 手动执行的 [review-upgrade.py](../../scripts/review-upgrade.py) 使用以上旧结构和少量旧设置，附加一张 PNG。只读挂载本次候选 DMG 并复制 Release 应用，推出映像后通过 NSWorkspace 启动。两次启动分别传递不同的文件，等待入库后仅向自己的实例请求正常退出，记录独立临时目录中的版本 1 快照及其摘要。旧版 showLogoWhenIdle 的映射由相同构建的 SettingsMerge 验证，设置文件在首次编辑前不应被改写。
- 在 Linux 上复用实际 SettingsMerge、ItemStore 对脚本生成的数据做两次迁移与重开验证，模拟输入 macos-open-files 记录，脚本检查的附件、批次、长文本、URL、设置以及唯一快照摘要均符合预期。此处没有模拟 Finder 投递、挂载或 Gatekeeper。这些步骤以真实运行的 Apple 构建记录为准。
