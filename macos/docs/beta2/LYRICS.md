# 0.1.0 Beta 2 歌词、QQ 音乐与本地翻译核对

本次按 Windows `v1.4.0-beta.1`（`5bc2a79`，复核至 `f0febba`）的可用入口与实际调用路径核对。播放器、窗口和音频参见[音乐体验](MEDIA.md)。文末区分了本次检查和还需在 Mac 实测的部分。

| Windows 入口或实现 | macOS 实现 | 行为与边界 |
|---|---|---|
| `MusicPage.cs`、`LyricsFontSizeControl.cs`、`LyricsGlowModeControl.cs` | `MusicPreferences`、`LyricsFontControl`、`LyricsView` | 音乐页设置主来源、备用来源、继续搜索、本地目录、缓存、翻译、延迟、逐字、滚动、发光、封面配色和音乐窗口下一句。字号按当前地区格式编辑，支持键盘、预览、还原和译文等比例调整。明确选定翻译目标后切换界面语言会保留目标。 |
| `LyricsMatcher.cs`、`ArtistCreditOrthography.cs`、`LyricsNameAliases.cs`、`LyricsCandidateSelection.cs` | `LyricsMatcher`、`LyricsNameAliases`、`LyricsSelection`、`LyricsTextPolicy` | 比较原名和别名、演唱者及合作署名、专辑、时长、语言、现场版等录音差异。沿用 Windows 的 153 组中英文歌名数据。按证据选取候选，给有分歧的版本留出核实位置，正文最多检查六个候选。Windows 当前用户路径为规则匹配，未启用诊断用的 AI 排名。 |
| `LyricsService.cs`、`LyricsRequestHealth.cs`、`LyricsHttpClient.cs`、`LyricsCandidateRequests.cs` | `LyricsLookup`、`LyricsSearchSession`、`LyricsRequestHealth`、`LyricsHTTP` | 先查缓存，保留 24 秒总预算、单来源 8 秒预算、150 毫秒错峰查询和短暂的正文质量比较。限流遵守 Retry-After，手动重试可解除短时故障等待。录音冲突无法消解时报告来源，已显示的录音只接受同一录音的改进。匿名 QQ 拒绝访问与查无歌词分开报告。 |
| `NetEaseLyricsProvider.cs`、`QqMusicLyricsProvider.cs`、`KugouLyricsProvider.cs`、`LrclibLyricsProvider.Originals.cs`、`AmllLyricsProvider.cs` | `NetEaseLyricsProvider`、`QQMusicLyricsProvider`、`KugouLyricsProvider`、`LRCLibLyricsProvider`、`AMLLLyricsProvider` | 分别处理源站结果、翻译和时间信息。LRCLIB 在首次展示前核对跨文字别名冲突，需要另一条独立记录的原文片段支持。纯音乐必须有明确依据。 |
| `LocalLrcLyricsProvider.cs`、`LyricsCache.cs` | `LocalLyricsProvider`、`LyricsCache`、`LyricsLookup` | 本地模式只检查指定目录，最多枚举 8192 项、读 512 份候选，预留同名和歌手加歌名文件。末个空标签恢复对应文件名信息。冲突不自动选歌。本地结果不写在线缓存。在线匹配和时间线版本升级后复核旧记录，允许有充分证据的旧 LRCLIB 纯文本在断网时回退。 |
| `LyricsParser.cs`、`LyricsPlaybackTimeline.cs`、`LyricsDisplayPolicy.cs`、`LyricsRowCollection.cs` | `LyricsParser`、`LyricsPlaybackTimeline`、`LyricsDisplay`、`CompactLyricsView`、`MusicWindowLyrics`、`LyricWordFill` | 处理 LRC 偏移与重复时间、TTML 主唱和嵌套和声、逐字和重叠。三处共用播放位置、延迟和选句。音乐窗口用 TextKit 随换行绘制字形进度，空档显示间奏点，可单独开启下一句。手动滚动与惯性期间暂停跟随，停止 5 秒后恢复。点击按偏移反算原播放位置，只有曲目未变且进度可靠时允许定位。 |
| `QqMusicLoginCard.cs`、`QqMusicLoginService.cs`、`QqMusicSession.cs` | `QQMusicLoginWindow`、`QQMusicSession`、`QQMusicCookiePolicy`、`NativeLyricsService` | 单个原生窗口内用临时 WKWebView 访问官方页面。只在明确保存时从该临时会话选取允许的 Cookie 字段，写入本机钥匙串。支持验证、过期、拒绝、限流、退出及旧结果失效。主动验证使用固定公开检索词 Happier，避免发送当前曲目信息。 |
| `AiLyricsSettingsCard.cs`、`AiLyricsModelCatalog.cs`、`AiModelPackageService.cs` | `MusicPreferences`、`AIModelViews`、`AIModelCatalog`、`NativeAIModels`、`AIModelStore` | Hy-MT2 1.8B、7B 的 Q8 纯文本模型。支持授权说明、安装、进度、取消、续传、启用、修复、删除和清理。Mac 推理路径使用 Metal 与 CPU。 |
| `LyricsWholeTrackAdmission.cs`、`LyricsTranslationCoordinator.cs`、`PlainLyricsSegmentMemo.cs`、`AiLyricsService.cs` | `LyricsLanguagePolicy`、`PlainHyLyrics`、`PlainHyLyricsTranslator`、`NativeLyricsService`、`PlainHyTranslationWorker` | 原文已为目标语言时免翻译且不提示缺少译文。先确定最终来源，再按整首原文和源站译文判定能否本地翻译。优先当前位置、重复句复用、逐段显示，切歌或改目标会丢弃旧结果。清缓存时停止在途写入并在完成后恢复当前请求。 |
| `MediaAgentDomain.cs` | `AgentLyrics` | 接入 `lyrics.get`、`lyrics.clear_cache`、`ai.status`、`ai.resume`、`ai.retry_gpu`、`ai.model_inspect` 和四个 `music.qq_*` 命令。清缓存需本机确认，登录命令只打开确认窗口。会话内容不返回给调用方。 |

## 可选模型和会话权限

| 组件 | 安装与启用 | 本次状态 |
|---|---|---|
| Hy-MT2 1.8B Q8_0 | 清单 `hy-mt2-18-q8-plain-beta`，1 份模型文件，含许可共 1,908,539,831 字节 | 可选下载，未随本次检查下载或启动 |
| Hy-MT2 7B Q8_0 | 清单 `hy-mt2-7b-q8-plain-beta`，4 个分片，含许可共 7,981,940,531 字节 | 可选下载，需要更多内存，未随本次检查下载或启动 |

两档模型可以共存。安装前显示来源、含许可文件的总大小及确认。移除正在使用的模型前会提示推理将停止、翻译偏好保留。下载与校验共用[组件管理](DOWNLOADS.md)。选中模型缺失或停用时，尝试打开 AI 会转到组件管理。单独更改 GPU 偏好、发光或浏览歌词不会自动下载。安装状态与推理结果分开显示。缓存命中不进入“正在翻译”，实际启动推理后才显示执行状态。内存不足可以重试，连续的推理失败才会触发暂停。重试 GPU 保留已有译文缓存，下一次未命中时才能观察新后端。旧版原文缓存按曲目逐步接替，新记录发布后再清理已读取的旧记录。遇到清理错误，音乐页和 `ai.status` 会提示。

QQ 音乐登录与播放器的“自动化”“辅助功能”控制权限分开。登录窗口使用不落盘的 WebKit 数据存储，主页面只接受指定 QQ 和微信 HTTPS 域名，不读取系统浏览器配置。文件选择和媒体采集请求被拒绝。关闭未保存的窗口不会替换已保存会话。确认后仅保存符合范围、名称和时效要求的会话数据，钥匙串项目使用 `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` 且关闭同步。正常请求可接受官方服务更新的有效期。网络超时不把票据标成失效，显式检查收到拒绝时优先采信同期成功的查询。退出会移除本机项目并使迟到响应失效。

本机接口要求[已配对的智能体](SETTINGS.md)。登录、验证和退出均标为变更命令，读取状态只返回会话状态和是否已有保存记录。登录命令不会代替用户完成登录或确认保存。播放器的只读广播只用于本机展示，不触发歌词查询，也不作为智能体曲目返回。

## 本次检查

Linux Swift 6.2.3 对实际 Core、来源、缓存、翻译、服务和命令处理的相关代码进行了定向类型检查，App 界面进行了语法解析。为兼容 Linux，在临时目录替换了 Darwin 文件接口、网络流、散列、钥匙串、模型进程和界面依赖。以下为本地合成数据检查，均通过。

- 对照 Sunny Day 与晴天、繁简体署名，排除现场版和新增合作歌手。验证 TTML 主唱切换和声再返回、停顿、回退、逐字范围和缓存反序列化。
- 六份不同候选中选出第六份，冲突歌手不先行展示，区分 QQ 未登录被拒与备用来源命中。验证磁盘复用和手动刷新断网回退。
- 三句含重复句只需两次模拟推理，核对当前位置优先、渐进回填、缓存复用、和声变更使判定失效，以及已有目标译文和原文已为目标语言时的行为。
- 在 522 份本地歌词中找到指定文件，核对空标题覆盖、歌手继承和同名冲突。
- 模拟旧请求迟到和新记录成功发布，确认只在新记录生效后移除旧缓存。模拟连续四次内存压力拒绝，确认不会暂停翻译，后续重试可以完成。
- 用内存存储和合成会话验证同时成功的查询优先于迟到的拒绝，独立的拒绝会标为待重新验证，退出后迟到的成功不会恢复会话。全程未连接 QQ 服务器。

## 按需检查安装包

在 Apple Silicon 上完成同一提交的 `macos/scripts/package.py` 后，从仓库根目录运行 `python3 macos/scripts/review-language.py`。参数 `--archive` 可指定对应的本机 ZIP。脚本验证解压后应用的签名，使用包内两个 worker、语言模型和组件清单，并链接同次构建的 Release Swift 模块。Windows `LyricsLanguageSmoke.cs` 中的原文同语判定、目标切换、预测缓存和模型复用都由实际 Swift 宿主检查。仅执行默认命令不会下载翻译模型。

- 已有本地 1.8B 模型时附加 `--model /path/to/model.gguf`。脚本使用模型旁边的原始许可或应用保存的许可，单独存放时加 `--license /path/to/LICENSE.txt`。
- 只有显式指定 `--fetch-18b` 才会从[公开组件镜像](https://github.com/airanluo-dot/DropSpace/releases/tag/models-hy-mt2-q8-v1)读取模型与许可。脚本要求已设置 `RUNNER_TEMP`，使用应用的下载器和校验逻辑，退出时清理临时目录。上游 [Tencent 许可](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/blob/a0c709d9fac510f2c807aa3af52872340dc37a4a/LICENSE.txt)为 Apache 2.0，保留版权声明和随附许可。包内独立的 fastText 模型适用 CC BY-SA 3.0，详见[第三方说明](../THIRD-PARTY.md)。
- 两种模型输入都用 CPU 翻译两句自拟中文，再用 fastText 判定结果语言。翻译进程沿用 3 GiB 常驻内存上限和 1 GiB 启动余量。只有 JSON 中 `translation.status` 为 `passed` 表示真实 CPU 翻译已完成。`not_requested` 表示未请求，`skipped` 说明资源不足。该流程未覆盖 Metal、7B、人工译文质量评价或登录。

## Mac 验收边界

Linux 检查未覆盖 Apple SDK，原生编译以仓库 macOS 构建记录为准。实际登录及钥匙串持久化、在线来源可用性、真实模型推理和硬件回退均待设备验收。请在 Mac 上验证以下场景。

1. 在原生登录窗口完成官方验证，分别取消和明确保存，重启后验证会话，再退出。确认旧请求不会恢复已注销会话，第三方弹窗、文件选择和媒体采集无法绕过限制。
2. 用真实播放器播放带重叠人声、长换行和从右到左文本的歌词，在岛、音乐页和独立窗口核对延迟、逐字遮罩、手动定位、切歌以及 VoiceOver、减少动态效果和降低透明度。
3. 验证五个在线来源、无网络回退和缓存清理，再分别用两档模型检查安装恢复、首句出现、连续切歌、目标语言切换、Metal 执行、CPU 回退与重试。记录实际执行后端。
