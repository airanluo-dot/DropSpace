# Windows 原生界面与 Mac 操作入口

对照 [Windows 1.4.0 Beta 1 界面源码](https://github.com/airanluo-dot/DropSpace/tree/v1.4.0-beta.1/src/DropSpace.App) 和 [Mac App](../../App)。下表按用户能到达的界面分组，Windows 列合并同名的 XAML 和 C#，含窗口、Views 和 ViewModels。`audit-beta2.py` 逐个核对文件归属和 Mac 入口是否存在。行为、验证程度和系统限制见[总表](PARITY.md)。

| Windows 文件主名 | Mac 入口 | 操作 |
|---|---|---|
| App MainWindow | [DropSpaceApp](../../App/DropSpaceApp.swift) | 启动、关闭时保留菜单栏、再次打开、Finder 文档与系统服务 |
| MainPage MainViewModel MainViewModel.Navigation | [MainView](../../App/MainView.swift) · [WorkspaceLayout](../../App/WorkspaceLayout.swift) | 窗口导航、窄栏、来源、筛选、添加和反馈 |
| MainViewModel.ItemSelection ItemCardViewModel | [WorkspaceItemRow](../../App/WorkspaceItemRow.swift) · [WorkspaceProjection](../../App/WorkspaceProjection.swift) | 多选、折叠批次、固定、移除、缺失文件处理 |
| QuickActionButtonViewModel | [QuickActionLabels](../../App/QuickActionLabels.swift) · [WorkspaceActions](../../App/WorkspaceActions.swift) | 快捷动作槽位、本地操作与结果回流 |
| ReferenceWindow | [NativeReferenceWindow](../../App/NativeReferenceWindow.swift) · [ReferencePreview](../../App/ReferencePreview.swift) | 独立参照、切换与释放 |
| ContentDialogLifetime | [Dialogs](../../App/Dialogs.swift) · [WorkspaceNotices](../../App/WorkspaceNotices.swift) | 预览、确认、取消、关闭前处理面板 |
| DesignTokens | [SettingsLayout](../../App/SettingsLayout.swift) · [WorkspaceLayout](../../App/WorkspaceLayout.swift) | SwiftUI 字体、圆角、材质、间距和自适应框架 |
| MainPage.Hotkeys | [ShortcutRecorder](../../App/ShortcutRecorder.swift) · [DropSpaceApp](../../App/DropSpaceApp.swift) | 录制组合键、冲突处理和恢复 |
| MainPage.Settings NativeSettingsEditor | [SettingsView](../../App/SettingsView.swift) · [WorkspaceModel](../../App/WorkspaceModel.swift) | 设置分组、查找入口、保存与回退 |
| SettingsForm SettingsEditBehavior SettingsValueSlider | [SettingsLayout](../../App/SettingsLayout.swift) · [SettingTextField](../../App/SettingTextField.swift) | 文本编辑、数值滑动、提交和取消 |
| AgentConnectionsPanel | [AgentConnectionsView](../../App/AgentConnectionsView.swift) | 生成密钥、复制安装说明和 MCP 配置、检查与撤销 |
| FileRelayPanel | [FileRelaySettingsView](../../App/FileRelaySettingsView.swift) | 选择文件夹、启停、排除、数量和保留时间 |
| MainPage.Shares | [NativeShares](../../App/NativeShares.swift) · [NativeInternetShares](../../App/NativeInternetShares.swift) · [NativeSystemShare](../../App/NativeSystemShare.swift) | 本地链接、互联网加密分享及系统分享 |
| MainPage.Transfers | [DeviceSettingsView](../../App/DeviceSettingsView.swift) · [NativeFileTransfers](../../App/NativeFileTransfers.swift) | 设备、配对、传输、取消和历史 |
| MainPage.Modules FeatureModulePage FeatureModuleInventoryView | [ModuleViews](../../App/ModuleViews.swift) · [NativeModules](../../App/NativeModules.swift) | 模块目录、启停和已验证的模块页面 |
| DlcPage | [AIModelViews](../../App/AIModelViews.swift) · [NeteaseControlsView](../../App/NeteaseControlsView.swift) | 模型、播放器适配和组件进度 |
| DownloadPanel DownloadActionPanel | [DownloadViews](../../App/DownloadViews.swift) · [DownloadLimitEditor](../../App/DownloadLimitEditor.swift) | 任务、记录、限速、自动连接和自定义下载 |
| OverlayWindow OverlayViewModel | [NativeIslandController](../../App/NativeIslandController.swift) · [IslandController](../../App/IslandController.swift) · [IslandWings](../../App/IslandWings.swift) | 唤起、展开、切换、放置、避让及收起 |
| OverlayWindow.Retrieval QuickRetrievalView IslandRetrievalViewModel MainViewModel.Retrieval | [IslandRetrieval](../../App/IslandRetrieval.swift) | 快速检索、选中、复制、预览和返回 |
| ClipboardIslandView ClipboardIslandViewModel | [IslandController](../../App/IslandController.swift) | 暂停、恢复、复制、固定、移除和完整历史 |
| ReleaseHistoryView | [IslandReleaseHistory](../../App/IslandReleaseHistory.swift) | 从关于页面打开 Mac 版本历史，按通道分组 |
| WidgetsExpandedView WidgetViewModel | [WidgetViews](../../App/WidgetViews.swift) | 组件网格、计时和实时指标 |
| WidgetEditorView WidgetEditorView.Layout | [WidgetEditor](../../App/WidgetEditor.swift) | 增删、拖移、调大小和还原布局 |
| SystemActivityViewModel | [SettingsView](../../App/SettingsView.swift) · [IslandController](../../App/IslandController.swift) | 应用通知、授权后可见的横幅、音量和静音 |
| MusicPage MediaViewModel | [MusicView](../../App/MusicView.swift) · [MusicApplicationsView](../../App/MusicApplicationsView.swift) | 播放信息、来源、应用选择及刷新 |
| MusicWindow MusicWindow.FullScreen MusicWindowGlyphs MusicWindowLayout MusicWindowVisuals | [NativeMusicWindow](../../App/NativeMusicWindow.swift) · [MusicWindowView](../../App/MusicWindowView.swift) · [MusicWindowControls](../../App/MusicWindowControls.swift) | 独立窗口、横竖屏、原生全屏、音量和控制区域 |
| ExpandedIslandMusicView MediaExpandedView MediaTimeline MediaRenderQueue | [IslandMusicView](../../App/IslandMusicView.swift) · [NativeSeekSlider](../../App/NativeSeekSlider.swift) | 时间轴、曲目切换、进度和控制能力 |
| MediaCompactView CompactMusicMetrics CompactStackLayout | [CompactLyricsView](../../App/CompactLyricsView.swift) · [NativeIslandController](../../App/NativeIslandController.swift) | 紧凑歌词、译文和动态宽度 |
| VerticalLyricColumn | [VerticalLyricRun](../../App/VerticalLyricRun.swift) | 字素级排列、组合字符和混合方向 |
| CapsuleSpectrumView | [SpectrumView](../../App/SpectrumView.swift) | 六段频谱、封面取色与无信号状态 |
| LyricInterludeDots LyricsRowCollection MusicLyricRow | [LyricsView](../../App/LyricsView.swift) · [MusicWindowLyrics](../../App/MusicWindowLyrics.swift) · [LyricWordFill](../../App/LyricWordFill.swift) | 间奏、原文与译文、逐字填充和点击定位 |
| LyricsFontSizeControl LyricsFontSizeEditSession LyricsGlowModeControl | [LyricsFontControl](../../App/LyricsFontControl.swift) · [MusicPreferences](../../App/MusicPreferences.swift) · [IslandGlow](../../App/IslandGlow.swift) | 编辑字号、还原、发光模式和减少动态效果 |
| AiLyricsSettingsCard | [MusicPreferences](../../App/MusicPreferences.swift) · [AIModelViews](../../App/AIModelViews.swift) | 原文判定、翻译目标、模型与硬件选项 |
| NeteaseEnhancementCard NeteaseEnhancementViewModel | [NeteaseControlsView](../../App/NeteaseControlsView.swift) | 检查本地播放器、按需连接、能力提示和断开 |
| QqMusicLoginCard | [QQMusicLogin](../../App/QQMusicLogin.swift) | 官方登录界面、明确保存、检查和退出 |
| OverlayWindow.Taskbar OverlayWindow.TaskbarCompact | Windows 专属 | Windows 任务栏停靠及其紧凑变体不移植 |
| MainPage.Diagnostics OverlayWindow.Diagnostics WidgetsExpandedView.Diagnostics | [ReviewWindows](../../scripts/ReviewWindows.swift) | 仅供开发审查，隔离样本和应用自身的窗口截图 |
