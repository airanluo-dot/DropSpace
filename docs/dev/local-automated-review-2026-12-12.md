# DropSpace 1.4.0 Beta 1 自动审查修复整合

[原始提交 624300b8](https://github.com/airanluo-dot/DropSpace/commit/624300b8039dbf623ae8a15b39134108627c3d35) 基于 1.1 Beta 5。[原报告](https://github.com/airanluo-dot/DropSpace/blob/624300b8039dbf623ae8a15b39134108627c3d35/docs/dev/local-automated-review-2026-12-12.md) 保留了各次运行链接、25 次历史失败及当时的验证范围。
本次从 1.4.0 Beta 1 的 `827af44` 开始逐项核对，保留新版功能和版本号。原补丁涉及的 10 个已移除的测试、探针及说明文件均未恢复。

## 逐项处理

| PR | 原评论 | 1.4 处理 |
|---|---|---|
| #139 | [4361161419](https://github.com/airanluo-dot/DropSpace/pull/139#discussion_r4361161419) | 保留历史证据。1.1 Beta 1 第二次打包的结果见下文。 |
| #133 | [4332615901](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615901) | 移植。Mac 分类与打开共用 URL 解析，兼容首尾空白和大写协议，保留剪贴板原文。 |
| #133 | [4332615908](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615908) | 移植。Mac 全新配置按构建版本选渠道，已有配置继续使用用户保存的选择。 |
| #133 | [4332615912](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615912) | 适配。仅对 Pages 元数据增加缓存参数和最长 180 秒的传播等待。保留 Mac 页面隐藏时的跳转规则、渠道隔离和发布文件完整性检查。 |
| #133 | [4332615916](https://github.com/airanluo-dot/DropSpace/pull/133#discussion_r4332615916) | 已有。Mac 工程生成和打包都经 `embed-language-runtime.py` 执行 `embed-branding.py`。 |
| #131 | [4317757859](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757859) | 适配。旧版示例模块可停用、卸载、重试清理和按需清除数据。限制清空记录的显示，阻止常规运行时自动启动、再次安装或启用。 |
| #131 | [4317757867](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757867) | 已有。`OfficialModuleCatalog.CreateForUiFixture` 只接收隔离的内嵌示例。常规内嵌目录和远程目录排除示例包。 |
| #131 | [4317757874](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757874) | 已有。`DownloadManager.TryHideStaging` 隔离隐藏暂存目录时的 `InvalidDataException`，保留下载路径校验。 |
| #131 | [4317757880](https://github.com/airanluo-dot/DropSpace/pull/131#discussion_r4317757880) | 已有。`JsonSettingsService` 通过 `ReadWithoutShortcuts` 和 `TryPreserveNonUiPreferences` 恢复异常快捷键，保留合法自定义键位与其他偏好。 |
| #130 | [4313373207](https://github.com/airanluo-dot/DropSpace/pull/130#discussion_r4313373207) | 历史审批问题已在原 PR 解决。1.4 的发布检查使用本版本源码和证据，不沿用 1.1 的审批。 |
| #130 | [4313373215](https://github.com/airanluo-dot/DropSpace/pull/130#discussion_r4313373215) | 适配。复用当前时间轴的 `BeforeLine`，回退到首句前时重置横屏和竖屏的两行滚动。向前进入间奏时保留原文位置，译文继续独立滚动。 |
| #128 | [4305614246](https://github.com/airanluo-dot/DropSpace/pull/128#discussion_r4305614246) | 旧探针已移除。现行 `FeatureModuleUiSmoke` 的入口要求本地 ZIP 绝对路径，`FeatureModuleUiSmokeFixture` 在载入前核对包与描述记录。 |
| #128 | [4305614248](https://github.com/airanluo-dot/DropSpace/pull/128#discussion_r4305614248) | 适配。已放置的组件可用无修饰方向键移动，按保存顺序解析位置，复用冲突规则、撤销、现有本地化文本和辅助功能提示。 |
| #127 | [4304464259](https://github.com/airanluo-dot/DropSpace/pull/127#discussion_r4304464259) | 适配。从导航预检取得所有权开始，旧查询、错误、翻页和防抖搜索都无法覆盖新内容。保留当前集合的增量更新与音乐、设置分区。 |
| #126 | [4303627936](https://github.com/airanluo-dot/DropSpace/pull/126#discussion_r4303627936) | 适配。按原文、译文各自的实际视口限制偏移。保留屏幕缩放的半个物理像素容差、竖排反向定位和逐词高亮。 |

## 其他文件与历史记录

- [1.1 Beta 1 打包记录](1.1-beta1-release.md)表明，第二次本地打包使用绑定到 `bb29f614988e20274a7cf533de27edac4686a030` 的 CUDA 描述文件，隔离应用和类库发布参数后生成了 493,527,255 字节的 `portable/DropSpace.exe`。早期记录中的 running 是中间状态。保留原证据哈希链，该文件仅为当时的本地打包结果。
- 对照 `923b72476173195498a570ad9074d85ec63f0728` 中三份模型的 `array_sha256`，只登记了分词表 tokens、token_type 和 merges 的九个精确误报指纹。扫描范围保持不变。
- 将 Mac 组件尺寸距离计算拆开，保持排序规则，解决 Swift 6.2 类型推断超时。

## 本次整合的验证范围

- Linux 上用 .NET 10 编译了应用托管代码和 Windows 引用，零警告、零错误。隔离目录里的临时验证使用实际导航、SQLite、设置服务、模块目录和组件布局逻辑，40 项断言通过。延迟的请求和设置事务由替身控制。
- 使用当前灵动岛滚动方法、时间轴和模拟视图，横排、竖排正反方向，结合三种延迟、六种缩放和两种高亮模式，108 组共 2,034 项断言通过。覆盖回退、间奏、布局中及布局后缩放、关闭滚动效果等状态。
- Linux Swift 6.2 验证 URL、原始文本、渠道默认值与持久化、组件尺寸。对 `WorkspaceModel` 做语法解析。用模拟时钟和网络验证 Pages 等待、超时、无效清单、错误文件、页面跳转和渠道隔离。
- 此处记录限定在本次移植。没有部署站点、安装应用、运行原生 Windows 工作进程或执行 AppKit、WinUI 实机视觉验收。旧测试结果和历史构建不计入本次验证。
