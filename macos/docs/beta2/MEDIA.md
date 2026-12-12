# 0.1.0 Beta 2 音乐体验核对

基线为 Windows `v1.4.0-beta.1` 的 `f0febba`。以下列出已接入的代码、平台限制和本次验证范围。播放器与系统授权仍需在真实 Mac 上确认。

| Windows 入口或实现 | macOS 实现 | 行为与边界 |
|---|---|---|
| `Views/Music/MusicPage.cs`、`Services/Media/MediaExperienceService.cs`、`MediaSoftRestartOperation.cs` | `MusicView`、`MusicPreferences`、`NativeMusicRestart`、`WorkspaceModel` | 同一媒体会话供音乐页、岛、歌词和独立窗口使用。刷新等待旧任务退出，保留偏好和歌词缓存。移出音乐页不取消刷新。 |
| `MusicWindowService.cs`、`MusicWindow.cs`、`MusicWindowLayout.cs`、`MusicWindow.FullScreen.cs` | `NativeMusicWindow`、`MusicWindowLayout`、`MusicWindowView`、`MusicWindowControls`、`MusicWindowLyrics` | 单个 AppKit 窗口，重复打开恢复焦点，支持 F11、系统全屏、记忆窗口位置、横向分栏、竖向小封面、隐藏歌词和翻译开关。竖屏静置 4 秒让出控制区，键盘操作和 VoiceOver 保持控件可用。暂停缩放封面，减少动态效果或遮挡时停止背景动画。 |
| `WindowsMediaSessionService.cs`、`MediaSessionOwner.cs`、`MediaApplicationIconService.cs` | `NativeMediaService`、`MediaSourcePolicy`、`MusicApplicationsView` | 列出正在运行的支持应用与已选应用，保留显式空白名单。优先保持正在播放的来源。Apple Music、Spotify 经“自动化”权限读取曲目并控制播放。 |
| `NeteaseEnhancementService.cs`、`NeteaseComponentsDlcProvider.cs` | `NeteaseControlsView`、`NativeNeteaseControls`、`AccessiblePlayerBridge`、`PlayerMetadata` | 音乐页进入组件设置，检查版本、授权、可用命令、连接与移除。网易云、QQ 音乐和酷狗按应用显式开启辅助功能适配。仅读取可识别的播放区域，列表、搜索框和含糊的多首曲目不进入歌词查询。播放器若只发布菜单，可使用菜单暴露的命令。 |
| `DropSpace.Core/Media/MediaPlaybackClock.cs` | `NativePlaybackClock`、`NativeSeekSlider` | 原生滑块支持指针、键盘和辅助功能，提交时核对曲目身份。再次拖动或点歌词会保留最新目标，跳过尚未发送的旧请求，并丢弃旧定位的迟到回报。8 秒仍无新进度则标为估算并停用定位。辅助功能滑块必须可写、标识为播放进度，且读数与时间对应。 |
| `MediaArtworkService.cs`、`ArtworkSpectrumColor.cs` | `NativeMediaArtwork`、`MediaArtworkTransport`、`MediaArtworkPalette` | Apple Music 读取本地封面。其他适配器仅对选中曲目从受支持的播放器图片域名读取 HTTPS 封面，沿用下载并发和带宽设置。关闭封面会取消请求并清理图片和色板。岛上频谱可跟随封面色，独立窗口使用原生 MeshGradient。 |
| `SpectrumAnalyzer.cs`、`CapsuleSpectrumMotion.cs`、`SpectrumFreshnessPolicy.cs` | `ProcessAudioTap`、`CSpectrumBuffer`、`NativeSpectrumService`、`SpectrumView` | Core Audio 仅捕获选定播放器及已核实进程归属和程序包路径的子进程。2,048 点 FFT，六频段，目标每秒 60 次分析。胶囊弹簧、边缘光和窗口背景共用分析结果。采样中断后逐渐归零。 |
| `WindowsVolumeActivityService.cs`、`Agent/MediaAgentDomain.cs` | `NativeVolumeObserver`、`AgentMedia` | 系统输出音量、静音和设备切换共用监听，固定音量输出限制写入。18 个音乐、播放器增强和音量命令复用窗口与播放服务。状态响应省略封面字节。QQ 登录和歌词命令由歌词模块负责。 |

## 平台差异

- macOS 的应用间控制取决于播放器公开的脚本或辅助功能接口。没有通用的 Windows SMTC 枚举。未使用私有 MediaRemote、插件注入、OCR 或全系统音频回退。
- 网易云的“增强”连接本机播放器，不部署 Windows InfLink-rs。先前的 [3.1.12 实机记录](../MEDIA-PLAYERS.md) 仅证实菜单命令，尚未证实该版本能提供曲目、封面或进度。播放器没有发布的字段会保持缺失，不能据菜单操作推断完整元数据或精确时间轴。
- 窗口背景由 SwiftUI 合成。状态接口报告实际窗口、动画、音量和采样状态，不提供 Windows 渲染后端的逐帧计数。此前 [采样记录](../MEDIA-TAPS.md) 和 [刷新记录](../MUSIC-RUNTIME.md) 对应早期版本。

## 本次验证

Linux 上使用 Swift 6.2.3 对上述 Swift 源文件执行语法解析。使用实际 Core 文件及从同一源码提取的媒体、设置数据结构进行一次临时定向检查，曲目与封面来源识别、播放进度与音量滑块区分、白名单、乱序定位回报与恢复、取色、四组窗口尺寸均通过。48 kHz 单声道 937.5 Hz 信号持续 1 秒产生 60 帧，峰值位于第 4 个频段，断流与暂停后归零。Linux 走可移植 FFT 分支。

另以临时播放器替身模拟首个定位延迟，依次请求 71、56 和 19 秒。原生适配器只收到已在执行的 71 秒和最终的 19 秒，界面在收到 71 秒的迟到回报后仍保持 19 秒。Swift 6 严格检查通过了媒体服务、控制器、窗口交互状态与代理命令的衔接。

Apple Silicon 构建任务 `48981131297` 编译了 `8c7fa4c` 的 `DropSpacePlatform` 与应用并以独立配置启动，生成了音乐岛（560 × 340）和音乐窗口（1024 × 677）的检查图。该配置使用空白名单，没有连接真实播放器。后续连续定位的变化由上述临时播放器验证。仍待在真实 Mac 上确认五个播放器的权限恢复和曲目信息、切换输出设备、进程音频捕获、全屏与竖屏交互、VoiceOver 和减少动态效果。

系统接口参考 [Core Audio 进程采样](https://developer.apple.com/documentation/coreaudio/capturing-system-audio-with-core-audio-taps)、[NSAppleScript](https://developer.apple.com/documentation/foundation/nsapplescript)、[Electron 辅助功能](https://www.electronjs.org/docs/latest/tutorial/accessibility/) 与 [Chromium 辅助功能](https://www.chromium.org/developers/design-documents/accessibility/)。
