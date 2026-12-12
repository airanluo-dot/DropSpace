# DropSpace 本地自动审查复核

基线为 `3ecea12`。按该提交的 UTC 时间回溯 14 天，从 2026-10-15 16:07:50 到 2026-10-29 16:07:50。另计该提交随后触发的 5 条工作流。共 21 个合并 PR，编号 #125 至 #146 中的 #132 为普通 issue。仅做本地修改，未改变远端讨论或 CI 状态。

## 需要保留的限制

- 基线的 Beta5 审批已于 2026-11-05 16:02:09 UTC 到期。修改后另有 5 个审批绑定文件变化，涉及 AppSettings、OfficialModuleCatalog、FeatureModuleInventoryView、MediaCompactView 和 DownloadManager。当前发布门禁仍阻止发布。未更新授权、版本或历史凭据。
- Windows 原生窗口和 macOS App 未在目标系统运行。历史计时器与窗口功能断言后续通过，RenderTargetBitmap（RTB）像素验收仍未通过，保留原标准。详见 [10 月 17 日记录](local-iterations-2026-10-17.md)。
- 未重跑远程扫描、部署或发布。两次定时扫描命中同一历史分支的 9 处 GGUF 分词表数组摘要，已对照原始 JSON 的 array_sha256 和两份日志。只增加逐行指纹，本地仓库不含那个历史对象，未复跑完整历史。

## 自动审查意见

15 条中 12 条在本地修改，2 条已有修复，1 条补充历史记录。每个编号链接到对应评论。

| PR | 原始评论 | 核对结果 |
|---|---|---|
| #139 | [4361161419](https://github.com/airanluo-dot/DropSpace/pull/139#discussion_r4361161419) | 打包记录更正见下文，保留历史哈希链。 |
| #133 | [4332615901](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615901) | 分类和打开共用 URL 解析，兼容外围空白与大写协议，保留原剪贴板文本。 |
| #133 | [4332615908](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615908) | 新装按版本选择 Beta 或稳定渠道，保留已保存的渠道。 |
| #133 | [4332615912](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615912) | 为 Mac 官网页面和更新源增加缓存参数和最长 180 秒的重试窗口，下载与校验失败仍直接报错。 |
| #133 | [4332615916](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615916) | 已有修复。项目生成和打包都调用 embed-language-runtime.py，再执行 embed-branding.py。 |
| #131 | [4317757859](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757859) | 已安装的下架示例仅保留停用、卸载、清理等操作，禁止重新下载和启用。 |
| #131 | [4317757867](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757867) | 只有探针的内嵌目录可使用示例包，生产和远程目录继续过滤。 |
| #131 | [4317757874](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757874) | 下载暂存目录隐藏失败不再中断其他任务的恢复，保留路径约束。 |
| #131 | [4317757880](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757880) | UI 恢复时重置异常快捷键映射，保留剪贴板、保留期等其他偏好。 |
| #130 | [4313373207](https://github.com/airanluo-dot/DropSpace/pull/130#discussion_r4313373207) | 历史 Beta6 审批问题在该 PR 已解决。当前 Beta5 审批状态单独列出。 |
| #130 | [4313373215](https://github.com/airanluo-dot/DropSpace/pull/130#discussion_r4313373215) | 回退到首句开始前重置两行滚动，正常向前进入间奏保留原文位置。 |
| #128 | [4305614246](https://github.com/airanluo-dot/DropSpace/pull/128#discussion_r4305614246) | 探针 2、3、5 缺少本地 ZIP 时提前退出并提示，避免请求下架资源。 |
| #128 | [4305614248](https://github.com/airanluo-dot/DropSpace/pull/128#discussion_r4305614248) | 已放置的组件支持方向键移动，复用布局、冲突处理与撤销机制。 |
| #127 | [4304464259](https://github.com/airanluo-dot/DropSpace/pull/127#discussion_r4304464259) | 新导航取得所有权后，旧查询的结果、错误和分页不得覆写界面。 |
| #126 | [4303627936](https://github.com/airanluo-dot/DropSpace/pull/126#discussion_r4303627936) | 视口变化时按原文、译文各自的溢出量限制保留偏移。 |

### #139 打包结果补记

Beta1 host-review2 中的 running 是中间状态。第二次探针使用绑定到 `bb29f614988e20274a7cf533de27edac4686a030` 的 CUDA 描述文件及本地类库参数修正。[发布记录](1.1-beta1-release.md) 记载已成功生成 493,527,255 字节的 portable/DropSpace.exe。这里引用当时记录，未重跑探针，不能将该文件当作正式发布产物。Beta2 的证据引用了原文件的 SHA-256，因此本次仅追加说明。

## GitHub Actions

共 239 条，183 成功、25 失败、9 取消、22 跳过。21 个 PR 最终版本关联的 64 条运行均成功。历史失败分为 11 次密钥扫描、7 次 Windows CI、6 次原生视觉诊断和 1 次网站部署。取消与跳过均未计入通过。

| 失败运行 | 结论 |
|---|---|
| [40906913802](https://github.com/airanluo-dot/DropSpace/actions/runs/40906913802) | 当时的 AI 审批与源码不匹配，PR 最终版本通过。当前本地版本需重新审批。 |
| [40857774091](https://github.com/airanluo-dot/DropSpace/actions/runs/40857774091) | 当时的 AI 审批与源码不匹配，PR 最终版本通过。当前本地版本需重新审批。 |
| [40317640397](https://github.com/airanluo-dot/DropSpace/actions/runs/40317640397) | 更新摘要验证失败，#141 前置校验后 40319453751 通过。 |
| [40312226624](https://github.com/airanluo-dot/DropSpace/actions/runs/40312226624) | 当时的 AI 审批与源码不匹配，PR 最终版本通过。当前本地版本需重新审批。 |
| [40295073766](https://github.com/airanluo-dot/DropSpace/actions/runs/40295073766) | 模型分词表 SHA-256 误报，已在本地补充 9 个精确指纹。 |
| [39974783748](https://github.com/airanluo-dot/DropSpace/actions/runs/39974783748) | 音乐类库收到仅限应用的发布参数，#139 隔离参数后 39977673364 通过。 |
| [39535730074](https://github.com/airanluo-dot/DropSpace/actions/runs/39535730074) | Mac 发布工作流在 deploy 阶段失败，verify 跳过。原始日志不可用，同一提交手动部署 39535913942 成功。 |
| [39535212487](https://github.com/airanluo-dot/DropSpace/actions/runs/39535212487) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39245986830](https://github.com/airanluo-dot/DropSpace/actions/runs/39245986830) | 当时的 AI 审批与源码不匹配，PR 最终版本通过。当前本地版本需重新审批。 |
| [39225374343](https://github.com/airanluo-dot/DropSpace/actions/runs/39225374343) | 模型分词表 SHA-256 误报，已在本地补充 9 个精确指纹。 |
| [39094799998](https://github.com/airanluo-dot/DropSpace/actions/runs/39094799998) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39094510857](https://github.com/airanluo-dot/DropSpace/actions/runs/39094510857) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39068303116](https://github.com/airanluo-dot/DropSpace/actions/runs/39068303116) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39068101708](https://github.com/airanluo-dot/DropSpace/actions/runs/39068101708) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39067718911](https://github.com/airanluo-dot/DropSpace/actions/runs/39067718911) | 窗口生命周期通过，2 张 RTB 截图未通过，仍需 Windows 验收。 |
| [39067212418](https://github.com/airanluo-dot/DropSpace/actions/runs/39067212418) | 空数组摘要序列化失败，结果未知。后续运行已修正摘要。 |
| [39067209112](https://github.com/airanluo-dot/DropSpace/actions/runs/39067209112) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39065889915](https://github.com/airanluo-dot/DropSpace/actions/runs/39065889915) | 弹窗关闭断言通过，3 张 RTB 截图未通过。 |
| [39065872450](https://github.com/airanluo-dot/DropSpace/actions/runs/39065872450) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39064697266](https://github.com/airanluo-dot/DropSpace/actions/runs/39064697266) | 计时器功能断言通过，4 张 RTB 截图未通过。 |
| [39064690310](https://github.com/airanluo-dot/DropSpace/actions/runs/39064690310) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39063598625](https://github.com/airanluo-dot/DropSpace/actions/runs/39063598625) | 旧菜单关闭前再次打开导致超时，后续 39064697266 功能断言通过。 |
| [39063598458](https://github.com/airanluo-dot/DropSpace/actions/runs/39063598458) | 已核对命中指纹，当前仓库已有对应的精确误报记录。 |
| [39062855382](https://github.com/airanluo-dot/DropSpace/actions/runs/39062855382) | 批量选择通过，计时器菜单超时。后续定位到关闭事件时序。 |
| [39060274785](https://github.com/airanluo-dot/DropSpace/actions/runs/39060274785) | OverlayWindow 空引用编译错误，后续 39060604585 编译通过。 |

## 本地验证记录

- .NET 10.0.401 锁定还原通过。Core 19 项、Infrastructure 4 项、导航 8 个场景、小组件 3 个场景通过。小组件探针最初缺少新增的构造依赖，修复测试替身后通过。
- Node 的 Mac 发布契约与重试测试 5 项、小组件取消检查 2 项通过。工作流策略审计识别 12 个工作流。使用模拟网络和时钟，未部署网站。
- Swift 6.2 在 Linux 隔离包中运行 4 项测试通过。初次缺少源依赖，补入后仍遇到 Widgets.swift 类型推断超时。拆分距离表达式后通过。WorkspaceModel 仅做语法解析。
- 模块探针编译通过。另核实 2、3、5 缺 ZIP 返回 2，检查生产与探针程序集的内嵌目录和远程过滤行为。未启动 Windows 工作进程。
- 使用实际滚动方法和模拟视图验证缩放、向前间奏及回退首句。WinUI 引用编译通过，临时 XAML 替身有两条未用字段警告。完整 Release 构建初次缺少语言模型，按固定哈希取得后重试，Linux 无法执行 Windows MakePri.exe。未完成原生构建、安装、视觉和 Windows 目录链接场景。
- 变更前后的 AI 发布检查分别因审批过期和源码绑定变化被阻止。未运行全量套件或修改审批。
