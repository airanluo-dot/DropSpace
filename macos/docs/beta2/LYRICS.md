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

| 组件 | 模型与许可合计 | 按需检查范围 |
|---|---|---|
| Hy-MT2 1.8B Q8_0 | 清单 `hy-mt2-18-q8-plain-beta`，1 份模型文件，含许可共 1,908,539,831 字节 | 可用已有文件或明确请求下载，执行两句中译英 CPU 推理 |
| Hy-MT2 7B Q8_0 | 清单 `hy-mt2-7b-q8-plain-beta`，4 个分片，含许可共 7,981,940,531 字节 | 需另行安装和验收，脚本不会下载或运行 7B |

两档模型可以共存。安装前显示来源、含许可文件的总大小及确认。移除正在使用的模型前会提示推理将停止、翻译偏好保留。下载与校验共用[组件管理](DOWNLOADS.md)。选中模型缺失或停用时，尝试打开 AI 会转到组件管理。单独更改 GPU 偏好、发光或浏览歌词不会自动下载。安装状态与推理结果分开显示。缓存命中不进入“正在翻译”，实际启动推理后才显示执行状态。内存不足可以重试，连续的推理失败才会触发暂停。重试 GPU 保留已有译文缓存，下一次未命中时才能观察新后端。旧版原文缓存按曲目逐步接替，新记录发布后再清理已读取的旧记录。遇到清理错误，音乐页和 `ai.status` 会提示。

QQ 音乐登录与播放器的“自动化”“辅助功能”控制权限分开。登录窗口使用不落盘的 WebKit 数据存储，主页面只接受指定 QQ 和微信 HTTPS 域名，不读取系统浏览器配置。文件选择和媒体采集请求被拒绝。关闭未保存的窗口不会替换已保存会话。确认后仅保存符合范围、名称和时效要求的会话数据，钥匙串项目使用 `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` 且关闭同步。正常请求可接受官方服务更新的有效期。网络超时不把票据标成失效，显式检查收到拒绝时优先采信同期成功的查询。退出会移除本机项目并使迟到响应失效。

本机接口要求[已配对的智能体](SETTINGS.md)。登录、验证和退出均标为变更命令，读取状态只返回会话状态和是否已有保存记录。登录命令不会代替用户完成登录或确认保存。播放器的只读广播只用于本机展示，不触发歌词查询，也不作为智能体曲目返回。

## 已完成的检查

在 [f3eb73c 的 Apple Silicon 窗口检查](https://github.com/airanluo-dot/DropSpace/actions/runs/48988012575)中，[调试程序](../../scripts/ReviewWindows.swift)启动独立音乐窗口，用合成曲目读取临时目录中的十行本地 LRC。程序确认歌词非空，记录音乐窗口、音乐页、展开和紧凑灵动岛画面，并编译八段播放器控制脚本。这次检查关闭了 AI 翻译，没有连接真实播放器或在线来源。[原生验证记录](VERIFICATION.md)列出其他构建范围。

Linux Swift 6.2.3 对实际 Core、来源、缓存、翻译、服务和命令处理的相关代码进行了定向类型检查，App 界面进行了语法解析。为兼容 Linux，在临时目录替换了 Darwin 文件接口、网络流、散列、钥匙串、模型进程和界面依赖。以下为本地合成数据检查，均通过。

- 对照 Sunny Day 与晴天、繁简体署名，排除现场版和新增合作歌手。验证 TTML 主唱切换和声再返回、停顿、回退、逐字范围和缓存反序列化。
- 六份不同候选中选出第六份，冲突歌手不先行展示，区分 QQ 未登录被拒与备用来源命中。验证磁盘复用和手动刷新断网回退。
- 三句含重复句只需两次模拟推理，核对当前位置优先、渐进回填、缓存复用、和声变更使判定失效，以及已有目标译文和原文已为目标语言时的行为。
- 在 522 份本地歌词中找到指定文件，核对空标题覆盖、歌手继承和同名冲突。
- 模拟旧请求迟到和新记录成功发布，确认只在新记录生效后移除旧缓存。模拟连续四次内存压力拒绝，确认不会暂停翻译，后续重试可以完成。
- 用内存存储和合成会话验证同时成功的查询优先于迟到的拒绝，独立的拒绝会标为待重新验证，退出后迟到的成功不会恢复会话。全程未连接 QQ 服务器。

## 按需检查安装包

在 Apple Silicon Mac 上，从同一提交构建 Release 并运行[语言检查脚本](../../scripts/review-language.py)。从仓库根目录执行以下命令，打包时指定一个尚未创建的输出目录。

```sh
python3 macos/scripts/package.py --output macos/dist/candidate
python3 macos/scripts/review-language.py
```

如果已按默认路径打包，直接运行 `python3 macos/scripts/review-language.py --archive macos/dist/development/DropSpace-macOS-arm64.zip`。仅有 ZIP 时还需同次构建的 SwiftPM Release 模块及目标文件。脚本从 ZIP 解出应用并验证本地签名，链接 `DropSpaceCore` 和 `DropSpaceInfrastructure`，单独启动包内的两个辅助程序。这个过程不启动应用主窗口或 `NativeLyricsService`。

默认检查使用内置 fastText 模型识别中英文，验证原文与目标同语时跳过翻译、切换目标后允许翻译并复用预测。首轮应只加载一次模型，实际预测两次。另分别检查辅助程序版本、CPU 注册时 Metal 设备数量为零，以及 macOS 返回的硬件能力。默认不下载翻译模型。详见[原生辅助程序](../../Workers/README.md)。

每个请求有 60 秒预算。Metal 新进程需在前 40 秒报告就绪，启动超时后确认进程退出，才可用剩余预算回退到 CPU。在 Linux 上使用真实 Swift 管道和模拟的 Metal 首帧停滞验证这一点。替换 Darwin 内存接口和模型存储后，约 42 秒完成回退并保留超时原因。真实硬件的 GPU 启动和内存压力仍需验证。

### 可选的 1.8B 推理

- 已有模型时，附加 `--model /path/to/model.gguf`。脚本在同目录找 `Hy-MT2-1.8B-GGUF-LICENSE.txt` 或应用保存的摘要文件名。许可在其他位置时附加 `--license /path/to/LICENSE.txt`。脚本复制两份文件到独立目录，保留原文件。
- 附加 `--fetch-18b` 时，脚本要求设置 `RUNNER_TEMP`，使用应用下载器从[公开镜像](https://github.com/airanluo-dot/DropSpace/releases/tag/models-hy-mt2-q8-v1)获取模型和许可。[macOS 工作流](../../../.github/workflows/macos-beta.yml)在提交明确带有 `[language]` 且候选 ZIP 已生成时传入此参数。临时目录位于候选发布目录之外，脚本退出时清理。应用安装包不含 Hy-MT2 模型。
- 两种方式均按[固定清单](../../Sources/DropSpaceCore/Resources/models-hy-mt2-q8-v1.json)核对许可和模型。启动前检查至少 2 GiB 可用磁盘空间和 4 GiB 可回收内存估计值。推理沿用应用的 3 GiB 常驻上限及 1 GiB 启动余量。1.8B 的 [Tencent 许可](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/blob/a0c709d9fac510f2c807aa3af52872340dc37a4a/LICENSE.txt)为 Apache 2.0。随包提供的 fastText 语言模型适用 CC BY-SA 3.0，详见[第三方说明](../THIRD-PARTY.md)。

| 结果 | 可以确认的内容 |
|---|---|
| `translation.status = passed` | 真实 CPU 推理完成。两句自拟中文均有本地 AI 译文，未命中旧译文缓存。进度依次回报第 1、2 行。重新打开磁盘缓存后得到相同译文，没有再次启动推理。两句合并后的 fastText 结果达到英文阈值。报告列出译文、后端及模型和许可摘要。 |
| `not_requested` | 语言识别和翻译程序的基础协议通过，未请求模型推理。 |
| `skipped` | 资源检查未通过或推理时收到内存压力信号，具体见 `reason`。此时脚本可正常退出，不能计作翻译通过。 |
| 非零退出 | 查看对应的下载、完整性、协议、内存上限或输出错误。工作流中语言步骤未执行时也没有推理结论。 |

## Mac 验收边界

两句译文合并后的语言识别无法判断逐句准确性。窗口检查关闭 AI，安装包检查则单独调用辅助程序。即使两项都通过，仍需用安装后的应用验证以下场景。

1. 用真实播放器和本地歌词确认当前行优先、逐句回填、滚动定位、切换曲目及更换翻译目标。核对音乐页、灵动岛和独立窗口在重叠人声、长行换行、从右到左文本、VoiceOver、减少动态效果及降低透明度下的表现。
2. 验证五个在线来源、原文同语免翻、已有目标译文、断网回退和清理缓存。核对重复播放的缓存命中与推理中的切歌，确保旧译文不会覆盖新曲目。
3. 分别验证两档模型的安装确认、取消续传、校验修复、停用与移除。用没有译文缓存的曲目检查 Metal、CPU 回退和重试。已配对智能体可通过 `ai.status` 记录模型和后端。先检查 `execution.fromCache`，再对照 `execution.last` 的完成时间与 `execution.failure`。缓存命中时，上次的执行记录可能属于上一首曲目。
4. 在 QQ 音乐登录窗口完成官方验证，分别取消和明确保存，重启后验证钥匙串会话，再退出。确认旧请求不会恢复已注销会话，第三方弹窗、文件选择和媒体采集无法绕过限制。
