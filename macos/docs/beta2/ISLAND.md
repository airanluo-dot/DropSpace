# 灵动岛与摄像头区域

## 紧凑态布局规范

每种内容只定义一次 A、B、C。A 是起始图像，B 是主要信息，C 是末端指示。三个位置允许留空。新功能复用 [IslandCompactContent](../../App/IslandController.swift)，由 [IslandCameraLayout](../../Sources/DropSpaceCore/IslandExclusion.swift) 统一排布。

| 内容 | A | B | C |
|---|---|---|---|
| 音乐 | 封面 | 当前歌词与译文、间奏或无歌词时的曲名 | 音频计 |
| 临时空间 | 文件缩略图 | 文件名或项目数 | 展开箭头 |
| 通知 | 铃铛 | 标题和正文 | 留空 |
| 音量 | 扬声器或静音图标 | 音量信息和进度条 | 留空 |
| 常驻 | 留空 | 时钟、标志、模块或留空 | 留空 |

- 普通横向布局按 A、B、C 从左到右排列。竖向布局按相同顺序从上到下排列。
- **并排**为默认选项。A、C 依次放在摄像头左侧，B 独占右侧。歌曲播放时左侧只放封面和音频计。关闭封面或音频计时收起对应内容。
- **分层**增加整条灵动岛的高度。A、C 分别放在左右，沿整个岛的高度视觉居中。B 位于摄像头和系统活动下方，水平居中。系统活动向下展开时，B 随下沿移动。
- 没有摄像头开口、手动摆放或两侧空间不足时，沿用普通布局。恢复贴合后继续使用已选选项。

## 使用方式

1. 初次显示时优先选用提供摄像头安全区的屏幕。打开“设置 → 灵动岛 → 摄像头与系统活动”切换布局。开启音频计但暂时没有可用音频样本时，贴合布局使用系统波形或暂停图标。
2. 点击任一侧或分层布局的下方内容展开。摄像头左侧显示搜索，进到检索、预览或历史页后显示返回，右侧显示收起。普通屏幕上的搜索与收起按钮在面板右上方。启用全键盘控制或 VoiceOver 时，主面板内也保留这两个按钮，方便按 Tab 操作。页面两侧的系统箭头、左右方向键和触控板横滑按“小组件 → 音乐 → 临时空间 → 剪贴板”切换，到两端停止。展开面板放在系统活动下方。中央上方留给系统操作。将文件直接拖到内容区时，落点保持在指针下方。将本岛列表中的项目拖回同一灵动岛的侧翼不会重复导入。
3. 默认快捷键 `⌘⇧空格` 打开快速检索，也可以点展开面板的放大镜。搜索所有记录、最近文件或固定项，按上下键选择，回车复制。可预览、参照、保留最近文件、复制路径或移除。点击空白取消选中。按 Esc 依次退出预览、取消选择、清除关键词和返回面板。
4. 需要更大间距时，每侧可额外增加 0 至 240 点。系统提供可见窗口时，用户可在设置里另行开启轮廓测量。它会请求屏幕录制权限，与[光学玻璃](OPTICAL-GLASS.md)分开控制，两项均默认关闭。
5. 右键按住紧凑条或展开标题区约 400 毫秒进入位置编辑。拖移或用方向键调整，应用或取消。应用后，只有这块显示器使用保存的位置。重置时直接恢复该屏的布局。竖排沿摄像头下沿向下排列，横向紧凑条使用所选布局。

主界面可切换浅色、深色和跟随系统。灵动岛单独使用“灵动岛材质”选择外观，默认纯黑。选择液态玻璃、墨染玻璃或亚克力时，两侧保留半透明效果，摄像头附近平滑过渡到黑色。旧偏好中的灵动岛浅色选项会被忽略，已选材质保留。系统启用减少透明度或增强对比度时使用黑色底。

## 几何与系统信号

- [IslandHousing](../../Sources/DropSpaceCore/IslandExclusion.swift) 读取 [safeAreaInsets](https://developer.apple.com/documentation/appkit/nsscreen/safeareainsets)、[auxiliaryTopLeftArea](https://developer.apple.com/documentation/appkit/nsscreen/auxiliarytopleftarea-uglc) 和右侧辅助区域。按显示器原点和实际点数计算中间空隙，支持左侧、上方和下方的副屏。无空隙的显示器保持单面板。
- 普通屏幕以 `visibleFrame` 和安全区域的交集为工作区。`IslandViewport` 取工作区短边与空闲紧凑条半径的几何平均值的八分之一作为间距，限制在半径的 1.5 倍和短边的十六分之一以内，再按 `backingScaleFactor` 对齐像素。间距跟随当前屏幕、系统缩放和紧凑条缩放。更换歌词、切页、展开或拖放使用同一个顶部锚点。没有按机型或物理分辨率列出的间距表。
- 两侧可用区域的间距小于顶部安全区高度的三倍时，按悬浮摄像头布局。如果用户同意轮廓测量且系统返回可用形状，悬浮摄像头以上沿实测位置为准。无实测值时，顶部偏移按 40 点菜单栏对应 6.5 点等比计算。较宽的刘海贴近上沿。比例取自[公开实机记录](https://github.com/vorssaint/vorssaint-utils/issues/3998)，不依赖机型字符串。这里的阈值是推断值。
- 系统可能把录屏指示器直接合成在显示器上。一份 Mac17,13 的测量记录中，40 点菜单栏最宽收拢状态的左右范围约为 65.5 和 76.5 点。无权读取或看不到系统轮廓时，两侧以较宽值上取整后按菜单栏高度缩放，并各留 6 点边距。媒体、输入设备工作、输出音量变化及接通电源可暂时扩大保留范围。
- [IslandSystemRegion](../../Sources/DropSpacePlatform/IslandSystemRegion.swift) 在需要避让的悬浮摄像头周围读取相邻系统窗口的矩形。仅在已有辅助功能授权时查询系统宿主邻近元素的位置和尺寸。Core Audio 只读取输入和输出的运行标志。这里不采集音频。电源来自 IOKit。默认观察间隔约半秒，屏幕休眠、用户会话离开、切换空间或隐藏时停止或重建。
- [IslandContourMonitor](../../Sources/DropSpacePlatform/IslandContourMonitor.swift) 通过 [ScreenCaptureKit](https://developer.apple.com/documentation/screencapturekit) 选择当前屏幕、与镜头区域相交的苹果菜单栏宿主窗口，只请求顶部局部区域。关闭指针、音频和麦克风。后台按每秒最多 15 帧读取透明度分量，[IslandContour](../../Sources/DropSpaceCore/IslandContour.swift) 寻找跨越镜头的连续轮廓，只将矩形传回主线程。全透明、整个区域不透明、远处的状态图标和没有可用窗口的情形不会触发整屏采样。没有图像存盘和上传。
- 系统窗口、可用轮廓、活动估计和摄像头区域取并集。左右各取自己的边界。若一侧可用宽度低于 42 点，紧凑条移到保留区下方。横向紧凑条从悬浮外边距中扣去摄像头区域已有的空间。系统卡片向下展开时，并排布局仍在上沿，分层布局加高。展开、拖放和竖排主体紧贴保留区下方，摄像头两侧的控件继续显示。拖放时显示文件与接收图标，竖排显示当前内容的类别与展开按钮。
- [NativeIslandController](../../App/NativeIslandController.swift) 管理紧凑条和展开后的顶栏。两种布局共用左右两个 [NSPanel 子窗口](../../App/IslandWings.swift)。分层布局为 B 增设一个紧贴系统区域下沿的子窗口。各内容区都可点击和拖放，背景不拦截系统操作。系统区域扩大时先更新中央间隔。宽度弹簧只作用于两侧，避免动画中途横穿系统内容。展开和收起在原有窗口宽度中换算内容宽度，避免重复计入中央预留区。使用 AppKit 公开窗口级别和 Space 行为。屏幕锁定、切换显示器、退出或收起时注销对应观察。

## 交互对照

| Windows 实现 | Mac 入口 | 对应操作 |
|---|---|---|
| OverlayWindowService、OverlayMotionOrchestrator | [IslandExperience](../../Sources/DropSpaceCore/IslandExperience.swift)、[IslandMotion](../../Sources/DropSpaceCore/IslandMotion.swift) | 居留、手动呼出、通知和音量优先级、文件和媒体竞争、独立音乐窗口抑制、延迟隐藏、减少动态效果 |
| OverlayPlacementEditSession、DisplayTopologyWatcher | [IslandSettings](../../App/IslandSettings.swift)、NativeIslandController | 主屏、自动、指定屏幕、按显示器保存位置、断开显示器时取消未提交编辑 |
| DragSessionDetector、OleDropTargetNative | [SmartDragObserver](../../Sources/DropSpacePlatform/SmartDragObserver.swift)、[NativeBridges](../../App/NativeBridges.swift) | 智能文件拖放、传统顶边、禁用、排除应用、跨屏临时跟随。只检查本次拖动的类型，松手后读取文件或兑现文件承诺 |
| QuickRetrievalView、IslandRetrievalViewModel | [IslandRetrieval](../../App/IslandRetrieval.swift) | 180 毫秒合并输入、100 条窗口、保留被动刷新顺序和溢出选择、输入法组合与拖动暂停刷新、Quick Look 与可选中文本预览 |
| MediaCompactView、VerticalLyricColumn | [CompactLyricsView](../../App/CompactLyricsView.swift)、[VerticalLyricRun](../../App/VerticalLyricRun.swift) | 歌词、译文、逐字、间奏、竖排、动态宽度、长句滚动和辅助功能。见[媒体核对](MEDIA.md) |
| ReleaseHistoryView | [IslandReleaseHistory](../../App/IslandReleaseHistory.swift) | 关于页打开 Mac 更新记录，通道过滤、本地化日期、分组、加载更多和当前通道无记录提示 |

## 验证边界

[验证记录](VERIFICATION.md) 区分合成几何、真实 AppKit 窗口与物理设备。Apple 的[屏幕布局指南](https://developer.apple.com/videos/play/tech-talks/111467/)说明了摄像头安全区域。没有找到能返回每种正在展示的系统活动实时边界的公开 AppKit 接口。系统可以只公开整块宿主窗口，也可能完全隐藏某种合成层，因而任何可选授权都无法保证逐帧识别所有活动。

实机验收应覆盖空闲、悬停、音量、充电、麦克风、录屏、媒体、触控和全屏。在系统活动变化时检查左右内容、直接拖入、中央系统按钮及展开位置。分别在开启和关闭测量时确认行为，并用外接显示器验证传统刘海、普通屏幕和自定义位置。
