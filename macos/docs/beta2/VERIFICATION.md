# Mac 0.1.0 Beta 2 验证记录

[界面与行为核对](PARITY.md)覆盖 Windows 1.4.0 Beta 1 的完整应用。这里按运行环境记录结果。各记录关联当次提交，新版本的具体来源见随安装包提供的 `build-receipt.json`。GitHub 的临时附件会过期。

## Apple Silicon 上的验证

开发分支使用 [macOS 构建任务](../../../.github/workflows/macos-beta.yml)。构建机的处理器是 arm64，使用 Xcode 26.6 和 Apple Swift 6.3.3，最低系统目标为 macOS 26.0。

| 记录 | 覆盖范围 |
|---|---|
| [9c51a0e 打包](https://github.com/airanluo-dot/DropSpace/actions/runs/48981996091) | Xcode Release 构建主程序、更新助手、Agent 客户端、模块守护进程和两个语言程序。检查架构、最低系统版本、模型文件、签名、ZIP 内容、DMG 卷校验、更新清单和 SHA-256。下载构建附件后另外核对外层摘要和随包清单。 |
| [eaf4004 窗口](https://github.com/airanluo-dot/DropSpace/actions/runs/48984461605) | AppKit 运行中的窗口。独立命名粘贴板验证两次采集、去重、文字预览和应用自身复制。签名的助手使用临时配对和钥匙串，访问最近文件，拒绝修改本机权限，撤销授权后拒绝旧请求，清除临时凭据。 |
| [7f428fc 窗口与交接](https://github.com/airanluo-dot/DropSpace/actions/runs/48985488024) | 浅色主窗口与灵动岛外观独立。临时本地歌词和合成曲目驱动独立音乐窗口、灵动岛和音乐页，编译八段播放器脚本。两个本机端点使用不同 TLS 身份，核对验证码与配对密钥，保存文本和网址，重新打开数据库并解除信任。 |
| [dafc785 原生符号](https://github.com/airanluo-dot/DropSpace/actions/runs/48987054128) | 该次构建的设置页键盘重载导致编译失败。独立执行的 AppKit 检查将 364 处引用解析为 142 个不同系统符号，全部可加载。键盘重载已在后续提交修正。 |

### 窗口和输入

[ReviewWindows](../../scripts/ReviewWindows.swift) 只在明确选择窗口检查时编入调试程序。脚本使用临时资料目录、合成文件和本地歌词，通过 ScreenCaptureKit 限定当前进程窗口，无法获取窗口图像时使用 AppKit 视图缓存。它不会抓取其他应用或真实桌面。剪贴板验证使用独立的命名粘贴板。设备双端检查只监听 `127.0.0.1`，使用隔离的审批与密钥存储，详细范围见[设备交接](CONNECT.md)。

[review-symbols.py](../../scripts/review-symbols.py) 在 Mac 上通过 `NSImage(systemSymbolName:accessibilityDescription:)` 解析系统图标。传入 `--list` 仅列出文件和行号。检查涵盖直接名称、条件分支、图标映射和电池电量档位。文件预览、相册封面、来源应用图标、二维码和品牌按内容呈现。

## 几何、存储与平台无关检查

- [灵动岛](ISLAND.md)使用 AppKit 的全局点坐标。Linux 上用 Swift 6.2.3 编译实际几何代码，使用 12 组工作尺寸、3 种显示器原点、3 种菜单栏和 Dock 留白、4 档紧凑条缩放、3 种安全区高度和 2 种摄像头宽度，共 2,592 组。验证间距取整、边距与可用尺寸、非对称系统卡片、两侧交互区和展开位置。5K 显示器按 2 倍缩放显示为 2560 × 1440 点，在顶部 24 点、底部 60 点、紧凑条 1 倍的样本中，留白为 20.5 点。该结果来自合成输入。
- [光学材质](OPTICAL-GLASS.md)核对 288 组边界和半像素取样，覆盖负坐标和摄像头两侧。文中颜色对比度来自 CPU 上的数值计算。
- [工作区](WORKSPACE.md)使用五万条合成外部引用复核 SQLite 迁移、路径索引、FTS、撤销、剪贴板保留和搜索。Linux 上同一份旧库的首次迁移单次用时从 18.82 秒降到 3.15 秒。不同机器的实际耗时会变化。
- [设置](SETTINGS.md)检查应用内快捷键、全局冲突、旧值迁移和连续保存。另用临时注册器验证启动时一个组合键被占用后另一个仍可用、两键互换和冲突回滚。
- [音乐](MEDIA.md)、[歌词](LYRICS.md)、[下载和更新](DOWNLOADS.md)和[网络](CONNECT.md)分别记录数据来源、模拟的依赖以及需要真实硬件的部分。

## 交付与验收边界

- 随包 `SHA256SUMS-macos.txt` 对应本次 DMG、ZIP 及更新清单。可以在同一目录运行 `shasum -a 256 -c SHA256SUMS-macos.txt`。提交必须与 `build-receipt.json` 中的 `sourceCommit` 一致。候选清单里的 Release 路径只有正式发布后才可用。
- 开发构建使用 ad-hoc 本地签名。未使用 Developer ID，未向 Apple 提交公证。CI 的复制启动不覆盖浏览器下载后的 quarantine、Gatekeeper 和现实授权迁移。更新前先完整备份，见[安装说明](../RELEASE-NOTES.md)。
- 构建机没有物理刘海或悬浮摄像头。系统可能不公开某些活动边界。仍需对新款 MacBook 的录屏、音量、充电、媒体和系统点击区以及真实多屏切换进行硬件检查。测试窗口使用合成几何，不等同于真机上的系统活动。
- 权限弹窗、第三方播放器与账号、实际系统横幅、跨机器 Bonjour、Windows 与 Mac 的文件传输、可选分享后端、外部卷、登录项和 Apple GPU 上的长时间负载仍需相应环境。检查记录不意味着所有机器都已完成逐像素和逐操作验收。
