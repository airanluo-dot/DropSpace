# DropSpace 核心测试与规则

## 日常开发怎么选

按[开发规则](docs/dev/passive-test-budget.md)和本次改动选择用例。PR 编译和发布打包不会自动运行下列功能用例。

## 日常核心场景

| 平台 | 场景 | 实际保护的行为 |
| --- | --- | --- |
| Windows | 文件路径试图跳出应用存储目录 | 拒绝越界访问 |
| Windows | 解析旧通道名 Preview 并写回 | 读为 Beta，写回 Beta |
| Windows | 自动分配连接时，普通文件在最后 1% 降速，安装包来源限制并发 | 只接手未写入的字节，收到 HTTP 429 后收缩重试并发，核对内容、进度和连接释放 |
| Windows | 歌词时钟和录音识别 | 重复位置、稀疏上报、切歌旧样本、暂停、变速、拖动与循环。固定候选检查合唱、简繁和版本冲突 |
| Windows | 灵动岛搜索 | 进入、返回、连续反向、不同刷新率和减少动态效果 |
| Windows | 歌词源与缓存 | 用合成响应走五个在线适配器与本地 LRC，核对拒绝、限流、旧缓存、取消和刷新 |
| 官网 | 打开首页的 Windows 下载入口 | 按钮指向稳定版安装包 |
| 分享服务 | 对已有分享发起未授权写入 | 请求被拒绝 |

下载器的本地回环用例通过 `dotnet run --project tests/DropSpace.DownloadTail -c Release` 单独运行。它把手动上限设为 1 后开启自动模式，模拟不会触发空闲超时的慢连接和只允许 4 条并发请求的服务器。还会让一次重试的进度保存失败，验证下次能重新排队。

`dotnet test tests/DropSpace.Core.Tests -c Release` 运行 Core 用例。
`dotnet run --project tests/DropSpace.LyricsReplay -c Release` 只用临时目录和合成正文，不接触账号、用户文件或在线目录。
[Windows Beta 5 验证记录](docs/dev/1.4-beta5-verification.md)另列实窗、独立 SMTC 发布端、公开目录和听感复验入口。

Windows 的路径和通道用例在 [Core 测试项目](tests/DropSpace.Core.Tests/DropSpace.Core.Tests.csproj)中，可按方法名筛选。官网和分享服务分别运行 `npm test`。[Core checks](.github/workflows/core-checks.yml) 提供这三个平台的手动入口。

## 当前产品和交付规则到哪里查

| 范围 | 生效规则和归属 |
| --- | --- |
| 功能与交互 | [产品](PRODUCT.md)、[功能](FEATURES.md)、[交互](UX.md)和[设计系统](DESIGN_SYSTEM.md)定义临时空间、剪贴板、音乐与灵动岛等行为。 |
| 歌词与媒体 | [整首翻译判定](.github/release-notes/v0.3.1-beta.16.md)决定何时调用 AI；[歌曲匹配](docs/dev/1.1-beta3-lyrics-matching.md)约束曲名、完整歌手署名与录音版本。全屏显示许可和触发显示的内容分别判断。 |
| 存储、隐私和权限 | [数据模型](DATA_MODEL.md)、[隐私说明](PRIVACY.md)、[架构](ARCHITECTURE.md)规定应用自有文件、外部引用、共享授权与数据迁移。 |
| 模块与平台 | [可选模块](docs/dev/feature-modules.md)规定能力、安装和数据保留；[macOS 架构](macos/docs/ARCHITECTURE.md)记录平台实现。 |
| 界面语言及更新说明 | [本地化](docs/dev/interface-localization.md)规定十种界面语言和中文／英文摘要。[版本比较](AGENTS.md#release-comparison-rule)按同平台的上一 Beta 或上一稳定版填写更新。 |
| 构建与发布 | [维护指南](.agents/skills/dropspace-maintainer/SKILL.md)规定实际产物的版本、来源、签名或哈希检查；[贡献指南](CONTRIBUTING.md)规定依赖与许可。 |
| 开发与验证 | [最小测试与开发规则](docs/dev/passive-test-budget.md)统一定义测试选择、边界校验、重试与结果报告。 |

## 覆盖边界

上述自动化用例未覆盖数据库升级、安装与回滚、跨设备传输、实际播放器人声与屏幕高亮的误差、模型翻译质量、macOS 文件撤销、混合 DPI 和实体输入法交互。涉及这些行为时，从对应的用户操作验证。手动诊断和产物校验各自说明实际覆盖范围。

旧版测试与规则可在 Git 修订 `b75fcf0d` 查阅。
