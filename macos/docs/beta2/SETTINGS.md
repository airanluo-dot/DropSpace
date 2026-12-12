# macOS 0.1.0 Beta 2 设置与智能体核对

以 Windows `v1.4.0-beta.1` 对应提交 `5bc2a79ebeb024bd0ddedbd14368f20086b1395b` 为基准。核对范围覆盖 `src/DropSpace.Core/Models` 中 `AppSettings.cs`、`NativeIslandSettings.cs` 和 `RecentItems.cs` 内七个设置类型的全部 121 个公开可初始化字段。Windows 旧版兼容项和任务栏专属项也列入表中。

Mac 字段用声明类型加属性名标识。声明位于 `macos/Sources/DropSpaceCore` 中的 `Settings.swift`、`Widgets.swift` 和 `RecentFiles.swift`。各条状态描述源代码接入范围。实际验证范围单列在文末。

- `wired` 表示在本机配置和使用端找到了相应逻辑。
- `native-equivalent` 表示用 macOS 框架、单位或生命周期承接同一用途。
- `platform-limited` 表示系统公共接口只覆盖部分场景。
- `retired` 表示来源字段仅供迁移或已停用。若有现行设置，第二列列出承接者。
- `windows-only` 表示依赖 Windows 任务栏且本次明确排除。

| Windows 字段 | Mac 字段 | 状态 | 入口、用途或差异 |
|---|---|---|---|
| AppSettings.Version | AppSettings.version | native-equivalent | 版本策略分开维护。Windows 配置架构为 15，Mac 为 1。SettingsMerge 读取旧 Mac 配置并补齐新增值。 |
| AppSettings.IslandActivity | AppSettings.islandActivity | wired | 音乐设置、播放器监听和紧凑态共用同一份活动设置。 |
| AppSettings.Lyrics | AppSettings.lyrics | wired | 音乐设置控制歌词来源、翻译、缓存、滚动和样式。 |
| AppSettings.IslandAppearance | AppSettings.islandAppearance | wired | 材质、尺寸、方向和自动隐藏策略由 IslandController 应用。 |
| AppSettings.IslandContentPriority | AppSettings.islandContentPriority | wired | 音乐与临时空间同时存在时按所选优先级显示。 |
| AppSettings.SystemActivities | AppSettings.systemActivities | wired | 活动页面分别控制 DropSpace 通知、可见系统横幅和系统输出音量。 |
| AppSettings.Widgets | AppSettings.widgets | wired | 由编辑器与展开页面共同读取，计时状态归会话所有。 |
| AppSettings.AutomaticDownloadConnections | AppSettings.automaticDownloadConnections | wired | 全新安装自动分配连接。未保存此项的旧配置继续使用手动上限。 |
| AppSettings.MaxDownloadConnections | AppSettings.maxDownloadConnections | wired | 每项下载设 1 至 256 个连接上限，下载计划和共享预算再按服务器能力分配。 |
| AppSettings.MaxConcurrentDownloads | AppSettings.maxConcurrentDownloads | wired | 共享调度器允许同时执行 1 至 3 项下载。 |
| AppSettings.DownloadSpeedLimitBytesPerSecond | AppSettings.downloadSpeedLimitBytesPerSecond | wired | 以字节每秒存储。界面按 MiB 每秒编辑，0 表示不限速。 |
| AppSettings.DefaultDownloadDirectory | AppSettings.defaultDownloadDirectory | native-equivalent | 使用 Mac 绝对路径。留空回到系统下载目录。 |
| AppSettings.RecentFiles | AppSettings.recentFiles | wired | 新文件接力由 NativeFileRelay 启动和重新配置。默认不监视任何文件夹。 |
| AppSettings.PrivacyChoicesCompleted | AppSettings.privacyChoicesCompleted | wired | 首次启动提供明确选择和两项都关闭的入口。持久化成功后结束引导。 |
| AppSettings.ClipboardPaused | AppSettings.clipboardPaused | wired | 暂停状态随设置保存。未完成初次选择时也暂停读取。 |
| AppSettings.CaptureImages | AppSettings.captureImages | wired | 图像录入受格式、字节数和像素上限约束。 |
| AppSettings.CaptureFiles | AppSettings.captureFiles | native-equivalent | Finder 复制的文件保留引用。外部原件不搬移。 |
| AppSettings.CaptureFolders | AppSettings.captureFolders | wired | 随文件录入选项控制目录引用。录入时不递归复制文件夹。 |
| AppSettings.StartWithWindows | AppSettings.startAtLogin | native-equivalent | 由 SMAppService 注册当前用户登录项。需系统批准时提供系统设置入口。 |
| AppSettings.RetentionDays | AppSettings.retentionDays | wired | 保留 1 至 3650 天。启动、录入及调整设置后执行未固定记录过期策略。 |
| AppSettings.RetentionItemCount | AppSettings.retentionItemCount | wired | 未固定记录上限为 10 至 100000 条。与时间阈值同时生效。 |
| AppSettings.MaxImageBytes | AppSettings.maxImageBytes | wired | 图像上限 1 至 256 MiB，默认 25 MiB。 |
| AppSettings.MaxImagePixels | AppSettings.maxImagePixels | wired | 图像上限 100 万至 2 亿像素，默认 5000 万。 |
| AppSettings.MaxClipboardFileBytes | AppSettings.maxClipboardFileBytes | wired | 单个文件 1 MiB 至 1 TiB，按以 2 为底的对数调节，保存整数 MiB。 |
| AppSettings.MaxClipboardFileTotalBytes | AppSettings.maxClipboardFileTotalBytes | wired | 一次录入 1 MiB 至 4 TiB。总量低于单文件上限时拒绝本次修改。 |
| AppSettings.MaxClipboardFileItems | AppSettings.maxClipboardFileItems | wired | 每次录入最多 1 至 1000 项，默认 100。 |
| AppSettings.MaxTextCharacters | AppSettings.maxTextCharacters | wired | 支持精确输入 1024 至 16777216 个字符。默认 2097152。 |
| AppSettings.Theme | AppSettings.theme | native-equivalent | 主界面使用 NSAppearance，可跟随系统或切换浅色、深色。修改主界面不改变灵动岛材质。 |
| AppSettings.Language | AppSettings.language | wired | 跟随系统或选择十种语言之一。界面文本与歌词翻译目标分别保存。 |
| AppSettings.LyricsTranslationTarget | AppSettings.lyricsTranslationTarget | wired | 在音乐设置里选择中文或英文，翻译与缓存使用相同目标。 |
| AppSettings.LyricsTranslationTargetExplicit | AppSettings.lyricsTranslationTargetExplicit | wired | 显式选择优先。没有手动选择时，中文界面默认中文，其余默认英文。 |
| AppSettings.CloseBehavior | AppSettings.closeBehavior | native-equivalent | 关闭窗口后留在菜单栏或退出。Dock 再打开命令回到主窗口。 |
| AppSettings.CloseExplanationShown | AppSettings.closeExplanationShown | wired | 首次关闭先说明后台行为，保存确认结果，避免反复提醒。 |
| AppSettings.LaunchPage | AppSettings.launchPage | wired | 支持临时空间、剪贴板、固定项目、最近与音乐。 |
| AppSettings.OverlayMotion | AppSettings.overlayMotion | native-equivalent | 可选系统、完整或减少动态效果。系统档跟随 macOS 辅助功能偏好。 |
| AppSettings.OverlayMonitor | AppSettings.overlayMonitor | native-equivalent | 自动模式跟随交互屏幕。支持主屏或指定已连接的持久显示器。 |
| AppSettings.FileDragWakeMode | AppSettings.fileDragWakeMode | native-equivalent | 智能模式先确认本次手势的文件或文件承诺类型。经典模式要求拖至顶部 8 点。关闭时卸载监听。 |
| AppSettings.OverlayPlacementMode | AppSettings.overlayPlacements | retired | 只用于 Windows 架构 8 迁移。当前值由每屏位置决定。 |
| AppSettings.CustomOverlayPlacements | AppSettings.overlayPlacements | retired | 旧坐标字典已被每屏配置取代。 |
| AppSettings.OverlayPlacements | AppSettings.overlayPlacements | native-equivalent | 以显示器 UUID 保存自动或自定义坐标。X 是距左边缘的中心位置，Y 是距上边缘的顶端位置，单位为点。 |
| AppSettings.QuickActionPreferences | AppSettings.quickActionPreferences | wired | 文件、图片、文本和网址分别设置三个槽位。保留空位和已保存的历史动作。可单独或全部重置。 |
| AppSettings.QuickPanelHotkey | AppSettings.quickPanelHotkey | native-equivalent | 默认 ⌘⇧空格。Carbon 注册全局按键，打开岛上的检索面板。 |
| AppSettings.MusicWindowHotkey | AppSettings.musicWindowHotkey | native-equivalent | 初始未绑定。单独注册、清空并校验与其他全局及窗口快捷键的冲突。 |
| AppSettings.KeyboardShortcuts | AppSettings.keyboardShortcuts | wired | 八个可改主窗口命令。录制期间暂停全局组合，保存或取消后恢复。固定上下文按键单列。 |
| AppSettings.SmartDragExcludedProcesses | AppSettings.smartDragExcludedProcesses | native-equivalent | 按应用名或 Bundle ID 排除。来源识别取决于按下时的前台应用，可能无法判断。 |
| AppSettings.AutoCheckForUpdates | AppSettings.autoCheckForUpdates | wired | 由 NativeUpdateService 负责定期检查 Mac 发布源。 |
| AppSettings.AutoDownloadUpdates | AppSettings.autoDownloadUpdates | wired | 按现有通道和可用版本自动下载更新。 |
| AppSettings.AutoInstallUpdates | AppSettings.autoInstallUpdates | native-equivalent | Mac 更新助手按应用关闭和替换流程执行。智能体发起检查和下载时禁止自动安装。 |
| AppSettings.UpdateChannel | AppSettings.updateChannel | wired | 正式版或 Beta。新装 Mac 测试版默认 Beta，旧通道选择沿用。 |
| AppSettings.LastUpdateCheckUtc | AppSettings.lastUpdateCheck | wired | 保存检查日期，并在更新页按本地时区显示。 |
| AppSettings.ShowFileRelaySettingsPage | AppSettings.showFileRelaySettingsPage | wired | 初始隐藏。启用任一监视文件夹时保持显示。显式打开可临时访问。 |
| AppSettings.ShowDeviceSharingSettingsPage | AppSettings.showDeviceSharingSettingsPage | wired | 初始隐藏。接力、跨设备剪贴板、附近分享或网络分享启用时保持显示。 |
| AppSettings.EnableDeviceHandoff | AppSettings.enableDeviceHandoff | wired | 设备页统一开启接力，运行时由 NativeDevices 管理配对与会话。 |
| AppSettings.EnableCrossDeviceClipboard | AppSettings.enableCrossDeviceClipboard | wired | 开启跨设备剪贴板时同步开启设备接力。关闭接力时停止同步。逐设备策略单独保存。 |
| AppSettings.EnableNearbySharing | AppSettings.enableNearbySharing | wired | NativeShares 管理本地链接、可用状态和撤销。 |
| AppSettings.EnableInternetSharing | AppSettings.enableInternetSharing | native-equivalent | NativeInternetShares 使用部署方提供的 HTTPS 后端和加密对象。需要可用的服务地址。 |
| AppSettings.DefaultClipboardSyncMode | AppSettings.defaultClipboardSyncMode | wired | 缺省模式分为关闭、手动、文字与网址、文字网址和图片。 |
| AppSettings.ClipboardPeerModes | AppSettings.clipboardPeerModes | wired | 按已配对设备 UUID 保存单独的同步级别。 |
| IslandActivitySettings.EnableMediaActivity | IslandActivitySettings.enableMediaActivity | wired | 音乐活动可关闭。IslandController 把可用性、播放状态及开关交给显示策略。 |
| IslandActivitySettings.ShowArtwork | IslandActivitySettings.showArtwork | wired | 紧凑播放信息按所选项展示封面。 |
| IslandActivitySettings.ShowProgress | IslandActivitySettings.showProgress | wired | 播放进度与控制权由本机媒体快照决定。 |
| IslandActivitySettings.ShowSpectrum | IslandActivitySettings.showSpectrum | native-equivalent | 通过 Core Audio 进程音频采集生成频谱。依赖所选应用及系统授权。 |
| IslandActivitySettings.UseArtworkSpectrumColor | IslandActivitySettings.matchSpectrumToArtwork | wired | 依据当前封面配色绘制频谱。 |
| IslandActivitySettings.ShowLyricsInCompact | IslandActivitySettings.showLyricsInCompact | wired | 可关闭紧凑态歌词并保留其他播放信息。 |
| IslandActivitySettings.CompactDynamicWidth | IslandActivitySettings.compactDynamicWidth | wired | 根据内容、屏幕与遮挡区域计算紧凑态宽度。 |
| IslandActivitySettings.AllowedMediaSourceAppIds | IslandActivitySettings.allowedMediaSourceAppIDs | native-equivalent | 以 Mac 应用 Bundle ID 代替 Windows 应用标识。 |
| IslandActivitySettings.UseMediaSourceAllowList | IslandActivitySettings.useMediaSourceAllowList | wired | 可切换允许列表，保留已选来源。 |
| LyricsSettings.CacheMaximumBytes | LyricsSettings.cacheMaximumBytes | wired | 歌词缓存额度 0 至 10 GB。与清理和读取策略共用同一上限。 |
| LyricsSettings.AiTranslationEnabled | LyricsSettings.aiTranslationEnabled | wired | 本机翻译需要先安装所选模型。缺少组件时打开 DLC 管理页。 |
| LyricsSettings.AiLyricsGpuAccelerationEnabled | LyricsSettings.gpuAccelerationEnabled | native-equivalent | 按本机可用的 Metal 或 CPU 后端执行。 |
| LyricsSettings.AiLyricsGpuBackend | LyricsSettings.gpuBackend | native-equivalent | 自动、Metal 或 CPU。保留出错回退与重新尝试 GPU 的入口。 |
| LyricsSettings.AiModelId | LyricsSettings.aiModelID | wired | 使用 1.8B 或 7B 本机翻译模型，安装状态由组件清单核验。 |
| LyricsSettings.AiSelectionModelId | — | retired | Windows 标为 JsonIgnore 的历史诊断槽位，无独立选词模型。 |
| LyricsSettings.GlowMode | LyricsSettings.glowMode | wired | 关闭、AI 歌词或音乐光晕，与播放和翻译策略联动。 |
| LyricsSettings.SimplifiedGlow | LyricsSettings.simplifiedGlow | wired | 可切换精简光晕样式。 |
| LyricsSettings.FontSize | LyricsSettings.fontSize | wired | 原文字号 12 至 28 点。译文字号按比例派生。 |
| LyricsSettings.Enabled | LyricsSettings.enabled | wired | 总开关控制歌词查询与展示。 |
| LyricsSettings.Mode | LyricsSettings.localOnly | wired | 在在线提供方和本地 LRC 读取之间切换。 |
| LyricsSettings.Provider | LyricsSettings.provider | wired | 在线首选支持网易云音乐、QQ 音乐、酷狗、LRCLIB 和 AMLL。 |
| LyricsSettings.BackupProvider | LyricsSettings.backupProvider | wired | 备用来源可留空。不会再次选择首选来源。 |
| LyricsSettings.SearchRemainingProviders | LyricsSettings.searchRemainingProviders | wired | 允许继续检索其他来源。关闭后保留已选择的首选与备用来源。 |
| LyricsSettings.SelectionMode | — | retired | Windows 已固定使用规则匹配。历史诊断开关不参与读写。 |
| LyricsSettings.ShowMusicWindowNextLyric | LyricsSettings.showMusicWindowNextLine | wired | 独立音乐窗口可选择显示下一句。 |
| LyricsSettings.SecondaryLyrics | LyricsSettings.secondaryLyrics | wired | 控制第二行歌词或翻译显示。 |
| LyricsSettings.ShowAiLyricsLabel | LyricsSettings.showAiLyricsLabel | wired | 控制本机翻译来源标记。 |
| LyricsSettings.WordSyncedHighlighting | LyricsSettings.wordSyncedHighlighting | wired | 有逐字时间信息时支持逐字高亮。 |
| LyricsSettings.DelayMilliseconds | LyricsSettings.delayMilliseconds | wired | 提前或延后最多 30 秒，设置按 100 毫秒调整。 |
| LyricsSettings.Scrolling | LyricsSettings.scrolling | wired | 长行滚动开关作用于紧凑态歌词。 |
| LyricsSettings.ScrollingMaxWidth | LyricsSettings.scrollingMaxWidth | wired | 受限滚动宽度范围 80 至 600 点，仍受屏幕可用宽度约束。 |
| LyricsSettings.UnlimitedScrollingWidth | LyricsSettings.unlimitedScrollingWidth | wired | 可放开用户设定的滚动宽度上限。 |
| LyricsSettings.LocalLrcDirectory | LyricsSettings.localLrcDirectory | native-equivalent | 使用 Mac 文件夹选择器或直接输入本机路径。 |
| IslandAppearanceSettings.MaterialStyle | IslandAppearanceSettings.glassStyle | native-equivalent | 默认纯黑。可选亚克力、墨染玻璃、上下反转墨染和液态玻璃。系统减少透明度时使用黑色表面。 |
| IslandAppearanceSettings.LiquidGlassBlur | IslandAppearanceSettings.liquidGlassBlur | native-equivalent | 高级玻璃模式下调整取样模糊，0 至 30，默认 2。 |
| IslandAppearanceSettings.LiquidGlassRefraction | IslandAppearanceSettings.liquidGlassRefraction | native-equivalent | 高级玻璃折射强度 0% 至 400%，默认 100%。 |
| IslandAppearanceSettings.LiquidGlassRefractionWidth | IslandAppearanceSettings.liquidGlassRefractionWidth | native-equivalent | 展开态折射宽度界面为 25% 至 150%，持久化值沿用两倍单位。 |
| IslandAppearanceSettings.LiquidGlassDispersion | IslandAppearanceSettings.liquidGlassDispersion | native-equivalent | 高级玻璃色散 0 至 100，默认 75。 |
| IslandAppearanceSettings.LiquidGlassDarkOverlay | IslandAppearanceSettings.liquidGlassDarkOverlay | native-equivalent | 高级玻璃暗色叠层 0% 至 200%，默认 0%。 |
| IslandAppearanceSettings.GlassTint | IslandAppearanceSettings.glassStyle | native-equivalent | 墨色、反向墨色和清透玻璃映射到三种外观。原生着色强度另存。 |
| IslandAppearanceSettings.LiquidGlassRefreshRate | IslandAppearanceSettings.liquidGlassRefreshRate | native-equivalent | 高级模式可选 30、60、120 帧或跟随显示器。实际帧率取决于设备。 |
| IslandAppearanceSettings.Theme | IslandAppearanceSettings.glassStyle | native-equivalent | Mac 按材质决定外观。移除灵动岛独立的浅色和跟随系统选项。Beta 1 旧主题值忽略，已选玻璃材质保留。 |
| IslandAppearanceSettings.Resident | IslandAppearanceSettings.resident | wired | 无播放和文件时也可常驻，默认关闭。 |
| IslandAppearanceSettings.IdleDisplay | IslandAppearanceSettings.idleContent | wired | 空闲显示留空、应用标志或时钟。 |
| IslandAppearanceSettings.ForceShowOverFullscreen | IslandAppearanceSettings.forceShowOverFullscreen | native-equivalent | 开启时允许覆盖全屏空间。关闭时按前台窗口和隐藏延时处理。 |
| IslandAppearanceSettings.HideWhileMusicWindowVisible | IslandAppearanceSettings.hideIslandWhenMusicWindowVisible | wired | 独立音乐窗口可见时抑制悬浮岛，窗口状态改变后重新计算。 |
| IslandAppearanceSettings.AutoHide | IslandAppearanceSettings.hideDelayMilliseconds | retired | Windows 忽略旧自动隐藏开关，当前行为由常驻与隐藏延时共同决定。 |
| IslandAppearanceSettings.HideDelayMilliseconds | IslandAppearanceSettings.hideDelayMilliseconds | wired | 以整秒选择 0 至 10 秒，保存为毫秒，默认 3 秒。 |
| IslandAppearanceSettings.CompactScale | IslandAppearanceSettings.compactScale | wired | 紧凑尺寸支持 0.5 至 2 倍，按屏幕可用区域约束。 |
| IslandAppearanceSettings.ExpandedScale | IslandAppearanceSettings.expandedScale | wired | 展开尺寸独立支持 0.5 至 2 倍。 |
| IslandAppearanceSettings.FloatingVertical | IslandAppearanceSettings.orientation | wired | 切换横向或竖向悬浮布局。与 Windows 任务栏停靠分开处理。 |
| IslandAppearanceSettings.ShowVerticalTaskbarLyrics | — | windows-only | 仅用于竖向 Windows 任务栏，未迁入。 |
| IslandAppearanceSettings.CenterOnLeftAlignedTaskbar | — | windows-only | 仅用于图标靠左的 Windows 任务栏，未迁入。 |
| IslandAppearanceSettings.TaskbarLeft | — | windows-only | Windows 任务栏停靠按用户要求排除。 |
| IslandAppearanceSettings.RightClickHoldToMove | IslandAppearanceSettings.rightClickHoldToMove | wired | 长按鼠标右键进入位置编辑，确认后才保存。 |
| SystemActivitySettings.ShowWindowsNotifications | SystemActivitySettings.mirrorVisibleBanners | platform-limited | 经用户单独授权，可短暂显示当前可见的通知横幅文字。适配依赖 macOS 的辅助功能标签，可见性或标签无法确认时跳过。 |
| SystemActivitySettings.ShowVolumeChanges | SystemActivitySettings.showVolumeChanges | native-equivalent | Core Audio 监听默认输出设备、音量与静音变化。固定音量设备可能不提供读写接口。 |
| SystemActivitySettings.SuppressOverFullscreen | IslandAppearanceSettings.forceShowOverFullscreen | retired | Windows 项已由架构 15 迁移为统一的全屏展示设置。 |
| WidgetSettings.Enabled | WidgetSettings.enabled | wired | 关闭后保持布局与本次计时会话，停止面板的系统指标采样。 |
| WidgetSettings.Layout | WidgetSettings.layout | wired | 4 行 8 列展开布局和左、中、右三个紧凑槽位。17 种小组件支持点击添加、拖放、同尺寸交换和撤销。 |
| RecentFileSettings.Directories | RecentFileSettings.directories | native-equivalent | 用户主动选择本机目录，每个目录独立暂停。最多 16 项，路径规范化时保留区分大小写的语义。 |
| RecentFileSettings.RetentionDays | RecentFileSettings.retentionDays | wired | 最近文件的保留期限为 1 至 365 天，默认 30 天。 |
| RecentFileSettings.CountLimit | RecentFileSettings.countLimit | wired | 最近条目上限为 10 至 5000 项，默认 500 项。过期策略保留受保护记录和外部原件。 |

## 原生设置与应用入口

- `MainPage.Settings.cs` 的十二个页面按相同顺序接入 `SettingsView`。顶部导航保留当前选中的页面，其余超出可用宽度的页面进入菜单。设备分享与新文件接力默认隐藏，存在活动服务时显示。显式打开隐藏页只影响当前设置会话。
- `Dialogs.swift` 中的 `OnboardingView` 默认不勾选剪贴板和登录时打开。选择跳过会将两项都关闭。编辑通过 `WorkspaceModel` 的串行设置队列与 `SettingsMerge` 保存。旧配置继续保留已有手动下载上限和翻译目标。
- `GeneralSettings` 包含剪贴板采集、保留、语言、启动、关闭窗口、快捷操作和本地存储。清理近一小时、今天或全部历史时，确认框展示本次候选数量。确认只处理快照中的未固定记录，可从撤销入口恢复。存储统计在独立执行上下文中读取应用目录，不跟随符号链接。
- `ShortcutRecorder` 对应 `MainPage.Hotkeys.cs` 的两个全局快捷键、八个主窗口命令和固定上下文键位。录制限于当前对话框。Escape 取消，Return 保存，音乐窗口支持清空。重复组合会显示不可用。
- `IslandSettings` 对接 `IslandController` 和 `SmartDragObserver`。移动模式支持拖动、方向键每次 10 点及取消。兼容报告记录耗时分位数、移动速度区间、超时、误唤醒代理计数和接收次数。报告不包含文件路径、内容或进程名。
- `WidgetEditor`、`WidgetGrid` 和 `WidgetRuntime` 对应组件编辑、展示和操作。倒计时及专注计时使用相互独立的连续时钟截止时间。滚动或收起面板不重置会话。只有显式打开小组件页才启动系统资源采样。紧凑槽位不会自行唤醒空闲的悬浮岛。
- 关于页面中的应用图标打开灵动岛版本历史。音乐窗口、歌词、下载、DLC、设备和更新页面仍由各自的运行时负责实际操作。

## Mac 专有配置与边界

- 灵动岛使用当前显示器的安全区域、摄像头两侧可用区域和相邻系统窗口计算位置。紧凑内容分列两侧，竖排与展开卡片位于保留区下方。普通屏幕的留白按工作区和缩放自动计算。用户可为每台显示器单独指定位置和恢复默认。播放、输入和供电事件可以补充未公开完整边界的活动。可用 `IslandAppearanceSettings.nativeIslandPadding` 在两侧各增加 0 至 240 点。见[摄像头与屏幕布局](ISLAND.md)。
- `IslandAppearanceSettings.measureNativeIsland` 默认关闭。开启并获得录屏权限后，`IslandContourMonitor` 仅在目标屏幕上匹配系统 MenuBarAgent 窗口，读取摄像头周围局部的透明度以测量轮廓。未找到窗口时保留几何估计。轮廓测量不读取横幅标签、音频或麦克风数据。默认音量输出事件产生短暂的额外避让，用户关闭音量提示时，避让仍可工作。
- `IslandAppearanceSettings.glassTint` 控制原生玻璃着色。`IslandAppearanceSettings.opticalGlassEnabled` 默认关闭。用户亲自启用高级效果时才请求屏幕录制权限。ScreenCaptureKit 只在使用玻璃材质时取样面板背后的局部区域及模糊边缘。摄像头两侧的光学效果分别限定在各自的区域，Metal 在本机处理。权限不足时继续使用原生材质。
- `IslandActivitySettings.accessibilityPlayerIDs` 保存用户为播放控制选择的应用。`IslandActivitySettings.previewPlayerIDs` 仅记录本机用户逐项选择的 Apple Music 或 Spotify 只读状态预览。在用户尚未决定自动化权限时，可显示播放器广播的标题、艺术家及播放状态。这两组权限都不允许 Agent 读取或修改。`LyricsSettings.translationScrollMode` 支持按时长与宽度自适应滚动及固定速度。原文与译文字号由一个持久化值计算。旧的诊断来源选择模型和选择模式均已退役。
- `AppSettings.internetShareBackendURL` 是部署方的本机配置。智能体读写投影排除该地址、播放器授权列表及配对凭据。`RecentFileSettings.hasEnabledFolders` 从当前目录列表计算，无需保存。

### 系统通知

`SystemActivitySettings.showApplicationNotifications` 使用 UserNotifications 发送 DropSpace 及其模块自身的通知。来自其他应用的可见横幅由 `SystemActivitySettings.mirrorVisibleBanners` 单独控制，默认关闭。只有在本机设置页选择启用并明确确认后才请求辅助功能权限。关闭后卸载观察器并清除当前投影。

`NativeBannerMirror` 对系统通知中心进程注册 [AXObserver](https://developer.apple.com/documentation/applicationservices/1460133-axobservercreate)。新窗口与布局变化均可触发读取。只匹配通知横幅组内带有 title、subtitle 或 body 标记的静态文本。在读取值前，核对屏幕、横幅内的坐标以及[屏幕位置的最上层辅助功能元素](https://developer.apple.com/documentation/applicationservices/1462077-axuielementcopyelementatposition)。系统提供可见字符范围时仅请求该范围内的文字。预览隐藏、被遮挡、叠放内容无法区分或无法识别的布局均可能跳过。系统界面标签会随版本改变，参考 [macOS 26 横幅复用观察](https://github.com/NotWadeGrimridge/PingPlace/issues/44) 和 [通知横幅文本标识记录](https://github.com/chessper53/NotificationNanny/blob/main/docs/ARCHITECTURE.md)。

灵动岛只读取其当前屏幕上的可见标签，切换屏幕、退出会话或休眠时清空投影。[镜像显示](https://developer.apple.com/documentation/coregraphics/cgdisplayisinmirrorset(_:))时暂停。macOS 的[通知设置](https://support.apple.com/guide/mac-help/notifications-settings-mh40583/mac)还允许在共享屏幕时显示预览。Apple 将 [NSWindow.SharingType.none](https://developer.apple.com/documentation/appkit/nswindow/sharingtype-swift.enum/none) 列为已失效的旧值。启用提示明确说明录屏或共享时其他人仍可能看到私人消息。未在真实 macOS 27 设备验证所有布局。

可见横幅文字仅在本机短暂显示，标题最多 160 字，正文最多 512 字，最多五秒。没有读取通知数据库、通知历史或截图，也没有发送新的系统通知。智能体无法启用该设置，读取活动时只返回 DropSpace 自有通知或系统音量。

## 本机智能体接入

详见[本机连接、MCP 配置与命令行示例](AGENT.md)。

Windows 的 `AgentConnectionsPanel`、`AppAgentHost`、`AgentAuthorizationStore`、`AgentSkillPackageService` 与脚本客户端分别对应 `AgentConnectionsView`、`LocalAgentHost`、`AgentAuthorization`、随应用分发的 `Resources/Agent/dropspace-agent` 和原生 `DropSpaceAgentClient`。设置页负责建立或撤销授权。未授权且没有待配对请求时不启动监听。

1. 在智能体连接页面填写名称并创建一次性配对密钥。该密钥 30 分钟后失效。复制的设置提示标识应用包内的本机助手、绑定 ID 和发现文件。粘贴板写入限制在本机，并带有临时及隐藏标识。
2. 原生助手通过标准输入接收一次性密钥，再将已配对凭据交给钥匙串。应用用摘要验证请求。授权目录和发现文件只允许当前账户访问。回环端点拒绝浏览器来源和外部来访。接口包括健康状态、配对、目录及执行。
3. 已配对的记录支持直接复制 MCP 配置，内容与终端命令一致。客户端支持 `--help`、`--version`、`pair`、`status`、`catalog`、`execute`、`mcp-config` 和 `mcp`。MCP 使用标准输入输出，支持 `2026-07-28` 的发现流程和 `2025-11-25` 的初始化流程。授权撤销会取消该连接上的执行和确认窗口。已经提交的更改与已交给应用管理的后台任务可能保留。

核对 Windows 五个命令域中的 136 个命令，同名、入参名称、必选性、类型和读写标志在 Mac 目录中均能对应。Mac 使用七个执行入口。

- `AgentContent` 负责 37 个内容、剪贴板、最近、引用窗口及产物命令。
- `AgentWindows` 负责 12 个应用、主窗口、灵动岛和系统活动命令。`windows.navigate` 额外接受 Mac 的 `Recent` 页面。
- `AgentPreferences` 负责 8 个设置、小组件和储存命令。拒绝未声明字段及修改高级玻璃授权、系统辅助功能授权、配对凭据和后台服务地址的请求。设备接力与跨设备剪贴板按设置页规则联动。同一请求显式关闭接力又开启同步时整次拒绝。每台设备的同步模式按 UUID 合并，不区分大小写，同一请求不得重复指定同一设备。缺少目标 AI 模型时只打开 DLC 并返回待确认状态。
- `AgentLyrics` 负责 10 个歌词、翻译及 QQ 音乐命令，`AgentMedia` 负责 18 个播放器、网易云音乐与音量命令。登录、辅助功能授权和实际可用的控制项依赖播放器。
- `AgentPackages` 负责 29 个下载、组件、模块及更新命令。安装和卸载按对应原生流程确认。
- `AgentTransfer` 负责 22 个配对设备、传输及链接分享命令。创建链接等动作仍受用户设置与原生确认约束。

## 本次验证范围

- 对照了 11 个固定的 macOS 菜单和文本编辑快捷键，分别在灵动岛、音乐视窗、主窗口三类绑定中验证冲突。录制器使用的校验、保存合并和 Agent 补丁都拒绝这 33 个新冲突。逐个用旧组合加载本地资料后，修改无关选项与重新绑定快捷键仍能成功。
- 用模拟存储延迟检查数值、文本和滑块共用的写入顺序。连续三次修改同一项并回到原值，分别让第一、第二和最后一次写入失败。每次任务结束后都能取到最后实际保存的值。键盘导航另用 3 种可用宽度和两组标签检查选中页、顺序、正反向切换及首尾循环。
- 逐项对照 Windows 标签中的 121 个设置字段、Mac 端声明和 136 个命令的注册参数。确认每个命令都能在对应适配器找到处理路径。单项的接口对应关系不代表已执行全部 136 个操作。
- 使用 Swift 6.2.3 严格并发模式做定向检查。验证独立计时、暂停后的亚秒精度、布局交换与紧凑槽位去重、全部 17 种组件的库布局、拖放统计分位数、重复 JSON 字段和受保护设置拒绝、快捷键冲突、存储统计跳过符号链接。单独检查剪贴板同步补丁时，128 条记录已满仍能按小写 UUID 关闭该设备同步，原有大小写别名一并消失，其他设备的选项不受影响。
- 本地临时目录验证配对一次性、到期、重启后授权、持久化撤销及写入中断后的恢复。Linux 检查将 POSIX 导入换为 Glibc，SHA-256 由 OpenSSL 提供。使用内存传输和密钥存储替身，验证实际主机与客户端的协议处理、命令目录、执行中撤销、停止监听以及 MCP 发现、初始化和错误返回。
- macOS 26.7.3 arm64 在构建 `eaf4004` 上通过了 `macos/scripts/check-native.sh --review-windows` 的定向检查（运行 `48984461605`，Xcode 26.6）。`ReviewAgent` 在临时资料中启动实际回环服务。已签名的助手从标准输入接收一次性密钥并配对，后续独立进程从钥匙串读取授权，确认能经 `windows.navigate` 打开 `Recent`，尝试修改系统横幅授权时收到 `invalid_arguments`。第二条待配对邀请使端点在撤销期间保持可用。原绑定再次请求时收到 `unauthorized`。检查结束时已撤销临时绑定、删除该次创建的钥匙串项目并关闭回环服务。检查入口与清理命令仅编入启用 `DROPSPACE_WINDOW_REVIEW` 的 Debug 构建。
- 定向 AX 替身覆盖可见标签、被遮挡标签、其他屏幕、通知中心历史组、重复标签、错误进程、未授权以及长度上限。模拟同时发生可见横幅、音量和应用消息时，`NativeSystemActivities.agentVisible` 从未返回横幅内容。代理设置读写检查覆盖高级玻璃、原生岛轮廓、播放器辅助功能、本机预览和系统横幅。使用内存传输和替身窗口，通过实际 `AgentWindows` 路径核对 `Recent` 导航、同页清空旧查询、参数大小写及活动分流。命令行配置测试使用带空格和中文的端点路径。连接指南中的 zsh 示例用本地替身确认了参数边界与输入格式。
- 复核 macOS 构建 `6015a4d`、`eaf4004` 和 `f3eb73c` 的窗口截图。运行 `48988012575` 中，820×660 的中文设置窗口在启用“设备与共享”页后同排显示全部 12 个原生切换按钮。常规页滑块、文件接力步进器、Agent 信任提示和名称输入框、系统活动的隐私说明均完整可见。560×340 的灵动岛小组件面板中，时钟、CPU 和内存数值与搜索、折叠按钮互不遮挡。
- 同次运行在 720×592 的窗口中分别检查了德语灵动岛设置、中文快捷键和关于页。窄窗口的当前页保持选中，溢出菜单可见，德语页签和快捷键符号未截断。关于页的应用图标、版本号、更新历史按钮和 GitHub 链接保持居中。截图只验证布局，键盘焦点移动和语音辅助仍需在设备上体验。
- 用辅助功能、显示器和工作区替身执行 `NativeBannerMirror` 生命周期。初始关闭和未授权时无自动请求。切换显示器、快速移动后取消、镜像状态暂停以及关闭后停止读取均符合预期。
- 初次 Apple SDK 类型检查发现视图状态声明、提交回调标签和按键事件隔离错误，已修正。仍需在真实 Mac 上检查登录项、系统权限、可见横幅与叠放预览、更新签名后旧钥匙串项目的访问、跨应用拖放、多屏摄像头区域、全屏切换、快捷键冲突、语音辅助和实时材质性能。
