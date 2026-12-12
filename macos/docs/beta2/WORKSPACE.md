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
- 核对了 [Apple Silicon 隔离窗口记录 48981131297](https://github.com/airanluo-dot/DropSpace/actions/runs/48981131297) 的标准宽度和窄窗口。后续调整了重复文本、行间隔、窄屏标题与搜索栏、文字文件缩略图，以及文本和图片的直接预览入口。第二次检查 [6015a4d 的隔离窗口](https://github.com/airanluo-dot/DropSpace/actions/runs/48982722437) 已能确认这些变化。之后又按界面语言显示字节数，并在接力页补充了可编辑的天数和数量。Finder 承诺文件交互、剪贴板隐私授权、真实磁盘切换、Quick Look、系统分享选择器及跨设备操作仍需要相应 macOS 环境验证。

## 单次安装升级验收

- 用 f0febba 的原始 DropSpaceCore、ItemStore 和 SQLite 编译生成 Beta 1 样本，核实工作区路径、数据库结构、大写 UUID、枚举原始值、日期纪元、固定状态、批次及 settings.json 字段。SQLite 的 created 使用 Unix 秒，JSONEncoder 默认的 createdAt 使用 2001 年起算的秒数。升级后长文本的 UTF-16 长度为 4105，完整正文含 4104 个 Unicode 标量和 4117 个 UTF-8 字节。
- 手动执行的 [review-upgrade.py](../../scripts/review-upgrade.py) 使用以上旧结构和少量旧设置，附加一张 PNG。只读挂载本次候选 DMG 并复制 Release 应用，推出映像后通过 NSWorkspace 启动。两次启动分别传递不同的文件，等待入库后仅向自己的实例请求正常退出，记录独立临时目录中的版本 1 快照及其摘要。旧版 showLogoWhenIdle 的映射由相同构建的 SettingsMerge 验证，设置文件在首次编辑前不应被改写。
- 在 Linux 上复用实际 SettingsMerge、ItemStore 对脚本生成的数据做两次迁移与重开验证，模拟输入 macos-open-files 记录，脚本检查的附件、批次、长文本、URL、设置以及唯一快照摘要均符合预期。Finder 等效投递和映像挂载见下方 Apple 实机记录。该用例不验证带下载隔离标记的应用在 Gatekeeper 中的首次启动。
- [第一次在 Apple Silicon 安装候选包](https://github.com/airanluo-dot/DropSpace/actions/runs/48983653173) 已完成只读挂载、复制推出、首次升级、两次传入文件和正常退出。第二次检查时，文件路径的原始字符串集合不一致。该次日志没有记录两个实际路径，无法据此认定具体别名或文件身份。
- 复核发现，书签解析结果原先会直接覆盖用户指定路径。现在仅当解析路径改变时，用 [Apple 的 fileResourceIdentifier](https://developer.apple.com/documentation/foundation/urlresourcekey/fileresourceidentifierkey) 比较本次解析的两个对象。若为同一对象则保留选用的路径。若原件移动而原处已由另一文件占用，跟随通过卷和类型检查的书签并更新过期书签。不会跨重启保存该标识符。手动导入位于同一挂载点、同名但不同卷的文件时，保留两份独立引用。
- Linux 上用临时文件的设备号和 inode 代替系统文件标识，用路径样本代替原生书签，验证了父目录别名、书签过期、原件移动后原位有同名替代、类型与卷不符。另用实际 SQLite 存储验证相同路径在两个卷分别导入、重拖和撤销期间恢复，保留接力时原始卷失联的状态。并发导入 13 个临时路径的样本按原顺序保留 12 条，去除重复项，保留 Unicode 名称大小写不同的两个文件。
- [cd7977d 的 Apple Silicon 安装迁移检查](https://github.com/airanluo-dot/DropSpace/actions/runs/48987911625) 已通过。只读挂载并复制到独立临时目录，推出映像后两次启动 Release 应用。每次通过 NSWorkspace 向刚启动的实例传递不同的中文文件名，确认进程、入库和正常退出。两次退出后均通过规范路径与 samefile 文件身份检查。日志显示，测试文档从 /private/var/folders 提交，应用保存的 /var/folders 路径实际对应同一文件。第一次退出检查一项，第二次同时检查新旧两项。原始 5 条记录和 2 份新文件均有索引，完整文本、URL 片段、批次、固定数、PNG 数据与旧设置保留。第二次启动未新增或替换版本 1 快照，文件名和 SHA-256 保持一致。
- 同一轮的更新与回滚检查均通过。候选应用正常启动并完成迁移时保留 Beta 1 备份。模拟新版本启动超时后，更新程序终止该实例并恢复 Beta 1 启动，版本 1 工作区仍完好。该轮最后的语言检查因 plain-lyrics-worker 请求能力清单超过 20 秒而失败。

## 5 万个合成外部引用

沿用 [Windows 性能记录](../../../docs/dev/performance-1.4-beta-1.md) 的输入分布，使用 Beta 1 的本地 SQLite 结构。序号为 0 到 49999，每五条有一条剪贴板记录，每十条一组，时间按序号整除三后递增。标题为 Été-資料-Project- 加六位序号和 .txt，路径分布在 15 个目录。只生成文件引用。运行环境为 Linux x86_64、Xeon Platinum 8573C、4 核配额，Swift 6.2.3 的 -O 全模块优化及 SQLite 3.46.1，启用 FTS5。

下表比较 6015a4d 与本轮优化后的相同 Swift 查询。每项预热 1 次，测量 5 次，列出中位数。中断耗时从发出取消请求到查询返回，取消后另做稀有命中查询验证下一请求可用。结果仅衡量数据访问，不推算 Apple Silicon 整机或 UI 帧率。

| 操作 | 优化前 ms | 优化后 ms |
|---|---:|---:|
| 原始路径命中 | 37.523 | 0.526 |
| 临时空间前 200 条 | 5.191 | 4.239 |
| 全来源前 200 条 | 7.049 | 3.926 |
| ete 前 200 条 | 167.313 | 5.970 |
| 資料前 200 条 | 6.650 | 4.469 |
| Project-042421.txt 稀有命中 | 6.503 | 2.133 |
| 跳，单字无匹配 | 46.816 | 14.913 |
| 空间跳过 25,000 条取 50 条 | 3.120 | 2.998 |
| 运行中的单字查询取消 | 0.183 | 0.150 |

- 文件路径先查索引再读取候选，NFC 与 NFD 等价。Beta 1 未记录卷的大小写规则，折叠后的索引只用于找候选。大小写不同的路径仅在已知卷不区分大小写且没有相反的卷信息时复用。复测覆盖已知敏感卷上的大小写同名双文件、两端都未知、跨卷、删除与撤销。已知不敏感卷的大写重拖未新增第 50,001 条。
- 密集前缀按时间线取足一页即停，稀有包含命中复用已找到的索引键。单字无命中时只顺序读索引，省去每条记录的主表查找。按返回 ID 顺序核验上述查询，另检验「資料」第二页与第一页跨同秒分界的顺序。
- 28,073,984 字节的 v1 样本，首次备份并迁移从 18.82 秒降到 6.42 秒。迁移改为顺序读取、复用插入语句、仅改写需要拆分长文本的记录，最后批量生成索引。此版本重开已升级库约 2.00 毫秒，上表使用此版本测量。
- 在同一样本上，规范化文本时直接处理 ASCII 字母与空白，保留 Unicode 分解、去重音和重组，首次备份并迁移用时 3.15 秒。三个迁移耗时均为单次测量。按 ID 逐一对比两次优化的结果，50,000 条搜索文本与路径索引完全一致，SQLite、外键与 FTS5 完整性检查通过。另核对 7 个首行标题边界（含 CRLF、空白、代理对与 160 个 UTF-16 单元的截断）及 5 组大小写、组合字符、Hangul、空白和 ASCII 归一化结果。
- 在另一份相同样本上，临时进程于未提交的 WAL 超过 512 KiB 时自行退出。恢复时旧库和第一份快照均为 v1、各 50,000 条、无半成品索引。用优化后的实现重试，v2 和两份不同名称的 v1 快照都保留 50,000 条，完整性与外键检查通过，FTS5 与内容表一致。此场景模拟进程中断，没有在物理设备上断电。

## 设备入口与剪贴板的隔离检查

- 发送到设备要求设置已开启，且设备服务确实在运行。网络权限不足或设备服务未启用时不再给出可执行的发送按钮。设备与共享设置入口始终保留。
- 手动发送到对端剪贴板还要求启用跨设备剪贴板、只有一条选中内容，以及设备服务允许发送该类型。
- 文件传输、局域网分享、加密分享的宿主随导航保持挂载。隐藏按钮同时停用键盘焦点、鼠标命中和辅助功能，避免 Tab 激活不可见入口。
- [ReviewClipboard.swift](../../scripts/ReviewClipboard.swift) 仅由手动 Debug 窗口审查编译。检查启动前验证独立资料目录、命名板、暂停状态、关闭跨设备同步及空历史。用同一命名板输入中文笔记、重复笔记与网址，预览和复制较早的笔记，验证回写后存储与岛内列表仍各有两项。命名板分支不初始化系统通用剪贴板。[eaf4004 的 Apple 窗口审查](https://github.com/airanluo-dot/DropSpace/actions/runs/48984461605) 通过了命名剪贴板原生采集、重复抑制、预览与回写检查。workspace-clipboard、clipboard-preview 和 island-clipboard 三张截图分别记录了主列表、预览和岛内历史。
- [7f428fc 的 Apple 窗口审查](https://github.com/airanluo-dot/DropSpace/actions/runs/48985488024) 再次完成原生剪贴板检查。复核正常与窄宽度工作区、接力偏好、剪贴板列表和预览。选中行只保留 macOS 的圆角高亮，预览以整个工作区的 1024 × 640 尺寸截取。主列表中插入到顶部的网址仍有一部分被裁剪。随后改为由 ScrollViewReader 在用户处于顶部、首项发生变化时显示第一项。浏览历史或者单纯变更选择时不干预滚动位置。
- 在 Linux 上直接使用 SettingsStore 和 SettingsMerge 向临时资料目录保存恢复采集、接力保留 17 天及 123 项的设置。用新建的 SettingsStore 读回，恢复暂停及原保留设置，再次重载后保留中文界面和偏好页可见性。
- [5e7f916 的 Apple 窗口审查](https://github.com/airanluo-dot/DropSpace/actions/runs/48987340318) 确认工作区为 1024 × 674、窄窗口为 810 × 512。剪贴板列表的原生可见区域从 (0, 0) 开始，大小为 927 × 443，与文档区域一致。两个条目和第一行的网址都完整可见。脚本通过采集、预览、复制回写以及剪贴板与接力偏好的保存、读盘、还原检查，随后在输入中文查询的步骤超时。
- 用相同四个临时空间样本与两条剪贴板样本，在 Linux 的实际 ItemStore 验证「灯塔」跨来源查询恰好命中手记，返回剪贴板后仍有两条。修正了搜索框只依赖目标动作、字段更新可能覆盖编辑器内容的问题。窗口审查会从未聚焦状态请求焦点，再分别验证字段、查询、匹配条目与 Esc 清除。
- [f3eb73c 的 Apple 窗口审查](https://github.com/airanluo-dot/DropSpace/actions/runs/48988012575) 通过。先让焦点离开搜索框，再通过应用内查找命令恢复焦点。在原生字段编辑器中插入「灯塔」，模型同步后唯一命中手记。触发 Esc 对应的系统命令后，字段和查询清空，剪贴板恢复两条。此次同时通过偏好保存、重载、恢复，以及命名板采集、去重、原生预览和自复制。没有模拟全局按键或拼音输入法选词。
- 复核 f3eb73c 的 space、space-narrow、workspace-clipboard、clipboard-preview 四张原生窗口截图。1024 和 810 点宽的窗口均完整显示首个文件、查找框和带图标的操作名，窄窗口列表可滚动。剪贴板列表的两项完整可见，只有单层原生选中底色，预览保留原文分段。
- 该次截图中，多行笔记已显示的标题仍占用列表摘要。随后在 [ItemPresentation.swift](../../Sources/DropSpaceCore/ItemPresentation.swift) 中分开处理卡片副标题和已存储的预览。在 Linux Swift 6.2.3 验证中文、代码、单行、非完整单词、延迟读取的长文本、移除凭证和片段的网址。列表省略完整首行，保留原文供预览和复制。
- [8391ff8 的 Apple 窗口审查](https://github.com/airanluo-dot/DropSpace/actions/runs/48989376905) 再次通过偏好、中文查找、Esc 和命名剪贴板检查。对照 workspace-clipboard、island-clipboard 与 clipboard-preview 确认主列表和岛内的手记摘要均从「沿着木栈道」开始，预览正文仍从「旅行手记」开始，换行完整。

## 工作区的原生控件和符号

- [WorkspaceLayout.swift](../../App/WorkspaceLayout.swift) 的导航、模块入口使用 SwiftUI 侧边栏和系统选中态。传输、附近分享和加密分享的宿主独立保留。工作区的 [NSSearchField](https://developer.apple.com/documentation/appkit/nssearchfield) 由 [NativeBridges.swift](../../App/NativeBridges.swift) 接入，交给 AppKit 绘制查找、清除与焦点控件，组合输入期间保留字段编辑器中的标记文本。
- [QuickActionLabels.swift](../../App/QuickActionLabels.swift) 统一 14 个快捷操作的符号和标签。WorkspaceItemRow 的快捷按钮、菜单，MainView、WorkspaceNotices 的关闭，NativeReferenceWindow 的缩放均使用具名系统控件。图标单独显示时保留本地化操作名与帮助。原生文件图标、Quick Look 缩略图、真实颜色样本和传输数量按各自内容显示。
- 静态清单在 dafc785 的上述工作区文件及 NativeDragSource 中找到 54 个不同的 SF Symbols 名称，共 79 处引用。用 Swift 编译快捷操作映射，核对 14 项均有十种语言的标题。[该次独立执行的 Mac 符号检查](https://github.com/airanluo-dot/DropSpace/actions/runs/48987054128) 使用 [review-symbols.py](../../scripts/review-symbols.py) 确认全应用 142 个名称均可在 AppKit 加载。同次窗口编译因设置页键盘重载失败，后续另行核验。导航和空白状态统一使用 tray、clipboard、pin、clock，空白、无匹配和查询失败使用系统 ContentUnavailableView。
- f3eb73c 中的工作区使用 55 个不同系统符号，共 80 处引用。上述 Apple 审查在 AppKit 中成功加载全应用 366 处引用对应的 141 个符号。工作区条目优先显示图标与操作名，空间不足时依次切换至仅文字或仅图标。
