# 0.1.0 Beta 2 音乐体验核对

基线为 Windows `v1.4.0-beta.1` 的 `5bc2a79`，复核至 `f0febba`。以下列出已接入的代码、平台限制和本次验证范围。播放器与系统授权仍需在真实 Mac 上确认。

| Windows 入口或实现 | macOS 实现 | 行为与边界 |
|---|---|---|
| `Views/Music/MusicPage.cs`、`Services/Media/MediaExperienceService.cs`、`MediaSoftRestartOperation.cs` | `MusicView`、`MusicPreferences`、`NativeMusicRestart`、`WorkspaceModel` | 同一媒体会话供音乐页、岛、歌词和独立窗口使用。刷新等待旧任务退出，保留偏好和歌词缓存。移出音乐页不取消刷新。 |
| `MusicWindowService.cs`、`MusicWindow.cs`、`MusicWindowLayout.cs`、`MusicWindow.FullScreen.cs` | `NativeMusicWindow`、`MusicWindowLayout`、`MusicWindowView`、`MusicWindowControls`、`MusicWindowLyrics` | 单个 AppKit 窗口，重复打开恢复焦点，支持 F11、系统全屏、记忆窗口位置、横向分栏、竖向小封面、隐藏歌词和翻译开关。竖屏静置 4 秒让出控制区，键盘操作和 VoiceOver 保持控件可用。暂停缩放封面，减少动态效果或遮挡时停止背景动画。 |
| `WindowsMediaSessionService.cs`、`MediaSessionOwner.cs`、`MediaApplicationIconService.cs` | `NativeMediaService`、`MediaSourcePolicy`、`MusicApplicationsView` | 列出正在运行的支持应用与已选应用，保留显式空白名单。优先保持正在播放的来源。Apple Music、Spotify 经“自动化”权限读取曲目并控制播放。没有可读取来源时停止每秒轮询，由启动、退出、激活或显式连接事件恢复发现。 |
| `NeteaseEnhancementService.cs`、`NeteaseComponentsDlcProvider.cs` | `NeteaseControlsView`、`NativeNeteaseControls`、`AccessiblePlayerBridge`、`PlayerMetadata` | 音乐页进入组件设置，检查版本、授权、可用命令、连接与移除。网易云、QQ 音乐和酷狗按应用显式开启辅助功能适配。仅读取可识别的播放区域，列表、搜索框和含糊的多首曲目不进入歌词查询。支持后台唯一窗口、迷你播放器和播放菜单。播放器若只发布菜单，可使用菜单暴露的命令。 |
| `DropSpace.Core/Media/MediaPlaybackClock.cs` | `NativePlaybackClock`、`NativeSeekSlider` | 原生滑块支持指针、键盘和辅助功能，提交时核对曲目身份。VoiceOver 读出已播放与总时长，增减操作每次移动一秒。再次拖动或点歌词会保留最新目标，跳过尚未发送的旧请求，并丢弃旧定位的迟到回报。8 秒仍无新进度则标为估算并停用定位。辅助功能滑块必须可写、标识为播放进度，且读数与时间对应。 |
| `MediaArtworkService.cs`、`ArtworkSpectrumColor.cs` | `NativeMediaArtwork`、`MediaArtworkTransport`、`MediaArtworkPalette` | Apple Music 读取本地封面。其他适配器仅对选中曲目从受支持的播放器图片域名读取 HTTPS 封面，沿用下载并发和带宽设置。旧版播放区域提供的受信图片链接先升级到 HTTPS。关闭封面会取消请求并清理图片和色板。岛上频谱可跟随封面色，独立窗口使用原生 MeshGradient，减少动态效果和减少透明度时显示取自封面的不透明静态渐变。 |
| `SpectrumAnalyzer.cs`、`CapsuleSpectrumMotion.cs`、`SpectrumFreshnessPolicy.cs` | `ProcessAudioTap`、`CSpectrumBuffer`、`NativeSpectrumService`、`SpectrumView` | Core Audio 仅捕获选定播放器及已核实进程归属和程序包路径的子进程。2,048 点 FFT，六频段，目标每秒 60 次分析。胶囊弹簧、边缘光和窗口背景共用分析结果。仅有光晕或背景显示时以每秒约 30 次读取结果。没有可见消费者、暂停、屏幕休眠或切换用户时停止采样，释放 PCM 暂存与 FFT 状态。 |
| `WindowsVolumeActivityService.cs`、`Agent/MediaAgentDomain.cs` | `NativeVolumeObserver`、`AgentMedia` | 系统输出音量、静音和设备切换共用监听，固定音量输出限制写入。18 个音乐、播放器增强和音量命令复用窗口与播放服务。状态响应省略封面字节。QQ 登录和歌词命令由歌词模块负责。 |

## 播放来源和紧凑歌词

- Apple Music 和 Spotify 在“自动化”权限尚未决定时，允许用户在“媒体应用”中逐项打开本机只读预览。开关默认关闭，设置代理无法修改。仅订阅白名单允许、正在运行且只有一个实例的播放器。下一次播放通知到来后，通过 [DistributedNotificationCenter](https://developer.apple.com/documentation/foundation/distributednotificationcenter) 接收标题、歌手、专辑和播放状态。通知名称和字段由播放器提供，版本间可能变化。
- 广播不提供可信发送方凭据。预览只在本机界面展示，不能触发封面下载、歌词查询、音频采样或播放控制，代理命令不返回预览文字。系统拒绝、播放器退出、停用预览或排除来源时清除订阅和内容。已连接的真实会话优先。已明确拒绝自动化访问时提供系统设置入口。
- [macOS 26 非资料库曲目报告](https://developer.apple.com/forums/thread/798267)说明 `current track` 可能返回 -1728。AppleScript 适配器分别获取可选字段，保留独立返回的时长与位置。Apple Music 能报告电台节目名时使用 `current stream title`。连曲名也不可用时仅保留来源和播放或暂停操作，不虚构曲目。
- `CompactLyricsView` 共用一次时间定位和缓存的文字测量。原文、译文或间奏变化触发紧凑岛重新布局，同一轮多次变化合并。未播放或没有歌词时停止帧时钟。静态长句按字素边界省略，竖向阿拉伯语和希伯来语混排符号按阅读方向定位。悬停提示和 VoiceOver 使用未截断的原文、译文和间奏状态。
- `IslandGlow` 在减少动态效果时释放光晕使用的音频采样请求，亮度和形状过渡完成后停止计时。播放状态、动态效果偏好、窗口可见性和译文可见区域变化会重新判断是否需要显示。仅 AI 译文模式按译文所属窗口及滚动区域判断，包含镜头两侧单独的面板。

## 平台差异

- macOS 的应用间控制取决于播放器公开的脚本或辅助功能接口。没有通用的 Windows SMTC 枚举。未使用私有 MediaRemote、插件注入、OCR 或全系统音频回退。
- 网易云的“增强”连接本机播放器，不部署 Windows InfLink-rs。先前的 [3.1.12 实机记录](../MEDIA-PLAYERS.md) 仅证实菜单命令，尚未证实该版本能提供曲目、封面或进度。播放器没有发布的字段会保持缺失，不能据菜单操作推断完整元数据或精确时间轴。
- 窗口背景由 SwiftUI 合成。状态接口报告实际窗口、动画、音量和采样状态，不提供 Windows 渲染后端的逐帧计数。此前 [采样记录](../MEDIA-TAPS.md) 和 [刷新记录](../MUSIC-RUNTIME.md) 对应早期版本。

## 本次验证

Linux 上使用 Swift 6.2.3 对上述 Swift 源文件执行语法解析。使用实际 Core 文件及从同一源码提取的媒体、设置数据结构进行一次临时定向检查，曲目与封面来源识别、播放进度与音量滑块区分、白名单、乱序定位回报与恢复、取色、四组窗口尺寸均通过。48 kHz 单声道 937.5 Hz 信号持续 1 秒产生 60 帧，峰值位于第 4 个频段，断流与暂停后归零。Linux 走可移植 FFT 分支。

另以临时播放器替身模拟首个定位延迟，依次请求 71、56 和 19 秒。原生适配器只收到已在执行的 71 秒和最终的 19 秒，界面在收到 71 秒的迟到回报后仍保持 19 秒。Swift 6 严格检查通过了媒体服务、控制器、窗口交互状态与代理命令的衔接。

临时播放器和授权替身验证了只读预览手动开启、拒绝清除、迟到通知丢弃、白名单移除、无轮询与控制隔离。模拟授权恢复后，暂停状态的相同观察不会重复通知，定位和权限撤销仍会更新。模拟 Apple Event 描述符验证了缺失字段、电台、仅提供控制的会话，以及停止或状态未知时不会创建会话。辅助功能输入覆盖中英文标签、反序时长、音量排除和受信封面升级。采样替身验证了多消费者复用、停止失败后回收、切换用户与屏幕休眠重叠、只读预览、暂停和退出。几何调度替身将 240 次相同输入合并为一次，暂停时新增译文另触发一次。中、日、阿拉伯语、希伯来语、组合音标和家庭表情的分段与 UTF-16 范围核对通过。

Apple Silicon 任务 `48981131297` 和 `48982722437` 在独立配置中启动应用并检查音乐岛（560 × 340）和音乐窗口（1024 × 677）。后者使用仅审阅构建包含的合成封面、固定曲目和本机 LRC 文件，对照无会话与播放状态。

[构建 `eaf4004` 的第三次隔离检查](https://github.com/airanluo-dot/DropSpace/actions/runs/48984461605)在 macOS 26.7.3 上确认了以下结果。

- 音乐窗口、音乐页和深浅色展开岛均显示《海风来信》，当前行是“六月的海风穿过窗台”，已播放 1:06，剩余 2:42。窗口背景取自封面，播放与音量滑块都清晰可见。无会话时显示 Apple Music 启用和音乐设置入口。
- 横向（224 × 40）与竖向（40 × 248）紧凑岛均完整显示同一句歌词和封面。
- `NSAppleScript.compileAndReturnError` 编译通过八份实际生成的 Apple Music 脚本，覆盖观察、封面、播放、上一首、下一首、定位到 66.5 秒、暂停和电台标题匹配。检查仅在 `DEBUG && DROPSPACE_WINDOW_REVIEW` 下启用，未执行这些脚本。

[构建 `f3eb73c` 的隔离窗口检查](https://github.com/airanluo-dot/DropSpace/actions/runs/48988012575)在 macOS 26.7.3 上使用纯黑岛、浅色主窗口和“减少透明度”。读取脚本已改为直接比较播放和暂停枚举值。八份 Apple Music 脚本再次编译通过。AppKit 解析全应用的 366 处符号引用，141 个不同的 SF Symbols 均可用。

- 独立音乐窗口的空闲画面可见占位唱片、Apple Music 启用和音乐设置入口。播放画面可见封面、同步歌词、上一首、暂停、下一首、进度、音量、歌词及翻译开关。音乐页和展开岛使用同一组原生播放按钮。未连接时的展开岛提供打开音乐窗口和音乐设置两项操作。
- 三张播放截图按顺序显示已播放和剩余时间 1:06 与 2:42、1:07 与 2:41、1:08 与 2:40，均合计 3:48。横竖紧凑岛完整显示“六月的海风穿过窗台”。模拟系统活动将中间预留宽度从 192 点增至 391 点，左右两侧分别显示封面与歌手、当前歌词。
- 该构建中两个窗口开关的蓝色图标与底色对比度约为 2.2:1 和 2.4:1，来源名称在浅色音乐页和纯黑岛上约为 1.9:1 和 2.0:1。之后将开关改用白色系统着色和选中勾号，提高了播放器来源与歌手文字对比度。

[构建 `8391ff8` 的原生窗口复核](https://github.com/airanluo-dot/DropSpace/actions/runs/48989376905)使用同一合成曲目及“减少透明度”。八份 Apple Music 脚本编译通过。AppKit 解析全应用的 377 处符号引用，143 个不同的 SF Symbols 均可用。

- 在独立音乐窗口中，歌词开关带选中勾号，翻译开关未选中。两个白色图标与底色的对比度约为 6.4:1 和 8.5:1。浅色音乐页与纯黑岛的来源文字约为 5.5:1 和 7.2:1，歌手文字约为 7.9:1 和 9.8:1。三处的上一首、暂停和下一首图标均完整。两次对比度均按对应截图中的前景实色和相邻底色的 sRGB 像素估算，仅代表该画面。
- 音乐窗口、音乐页和展开岛的进度分别为 1:06、1:08、1:08，均合计 3:48，当前歌词一致。岛内下一句为“我们把星光收进口袋”。

之后在 Linux 上用 Swift 6、实际光晕包络与计时决策代码、模拟窗口和译文可见性进行定向检查。每步 33 毫秒，减少动态效果时初始渐入、切换简化、暂停淡出和从动态切换至静态分别在 10、8、32 和 34 步停表。稳定后连续 300 次刷新未重新启动。模拟译文移出、移回、来源变化、窗口隐藏与恢复时均按预期切换。该检查未触发真实 AppKit 悬停、滚动通知或 Metal 绘制。

以上窗口检查使用合成曲目和本机歌词，未执行 Apple Music 脚本或连接用户播放器。真实 Apple Event 返回、五个播放器的权限恢复和曲目信息、切换输出设备、进程音频捕获、全屏与竖屏窗口交互、VoiceOver 和减少动态效果仍待实机确认。

系统接口参考 [Core Audio 进程采样](https://developer.apple.com/documentation/coreaudio/capturing-system-audio-with-core-audio-taps)、[NSAppleScript](https://developer.apple.com/documentation/foundation/nsapplescript)、[Electron 辅助功能](https://www.electronjs.org/docs/latest/tutorial/accessibility/) 与 [Chromium 辅助功能](https://www.chromium.org/developers/design-documents/accessibility/)。
