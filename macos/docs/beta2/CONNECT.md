# 0.1.0 Beta 2 设备、传输与分享核对

对照 Windows v1.4.0 Beta 1（5bc2a79），复核至仓库快照 f0febba。下表的文件名对应实际调用路径。涉及真机、系统授权和联网的边界见文末。

| Windows 入口或实现 | macOS 实现 | 可用操作与约束 |
|---|---|---|
| Settings、DeviceHandoffService.cs、WindowsDnsSdDiscoveryService.cs | SettingsView、DeviceSettingsView、NativeDevices、DropLinkBonjour | 设备交接、跨设备剪贴板、默认模式、逐台设置、附近和加密分享分别控制。同步依赖设备交接。使用 Bonjour 在实际绑定的私有 IPv4 接口发布和发现设备，显示监听地址、本机指纹和连接错误。离线时保留开关，可手动重试。网络地址变化后重新绑定。 |
| DropLinkClient.cs、DropLinkPairingService.cs、DropLinkHost.cs | DropLinkPairingClient、DropLinkPairingHost、NativePairingPrompts、DropLinkIdentity、DropLinkPeerStore | 选择设备、发起配对、双端核对六位数、拒绝、关闭、超时及取消配对。协议在发起端确认后才会提示接收端，Mac 在等待时保持验证码可见。信任元数据存 SQLite，密钥存 Keychain。接收配对不会自动开启向该设备发送剪贴板的权限。 |
| DropLinkAuthenticationMiddleware.cs、DropLinkNonceCache.cs、DropLinkReplayCache.cs | DropLinkHTTPClient、DropLinkHTTPServer、DropLinkAuthenticator、DropLinkCrypto、DropLinkReservations | TLS 证书指纹、逐请求认证、正文摘要与请求重放保护。按设备限额，按时间释放，允许时钟偏差的消息保持到它自己的有效期结束。失败的未完成请求可释放对应名额。 |
| MainPage.xaml.cs、HandoffMessagePolicy.cs、DeviceHandoffUseCase.cs | WorkspaceActions、NativeDevices、DropLinkHandoffService、NativePairingPrompts、FileIntake | 通过可信设备的最新端点发送完整文本或网址。接收侧预览发送者、类型、长度和内容，明确确认后加入临时空间，网址保留片段且不自动打开。 |
| CrossDeviceClipboardService.cs、ClipboardLoopGuard.cs、ClipboardPropagationQueue.cs、ClipboardImageBudgetPolicy.cs | CrossDeviceClipboardService、DropLinkClipboardService、ClipboardTransferPolicy、ClipboardCapture | 关闭、手动、自动文字和网址、自动文字网址及图片四种模式。单项菜单可手动发送完整文本、网址或图片到对方剪贴板。自动同步先筛选订阅与能力，再读图片。同一事件对多个接收者共用编码结果。暂停、去重、失败后移除回执和禁止回传均经过原生剪贴板记录链路。 |
| MainPage.Transfers.cs、DeviceHandoffSendTracker.cs、DeviceHandoffSendLifetime.cs | NativeFileTransfers、DropLinkTransferClient、TransferFileSystem、TransferManifestPolicy | 文件和文件夹可批量发送。准备、等待确认、发送、校验保存、取消及结果在同一面板中显示。最多同时发送两项，保留最近十项结束记录。关闭面板继续传输。临时网络故障后可在本次进程内查询原会话分块并续传。明确区分本机取消与对方实际接收情况未知。 |
| DropLinkHost.cs、DropLinkChunkLedger.cs、TransferRepository.cs | DropLinkTransferHost、DropLinkReceiveSession、TransferReceiveFiles、DropLinkTransferRepository、TransferInbox | 先展示配对设备、文件列表、大小和实际目标目录，须在本机确认。按分块写入、校验落盘数据并登记，重复提交不重复累计。最终发布前校验整文件，不覆盖目标。历史按页读取元数据，按提交事件刷新。可取消、查看已保存路径、在访达显示并重试未完成的暂存清理。 |
| ItemSharingService.cs、ShareFolderEnumeration.cs、NearbyShareServer.cs、MainPage.Shares.cs | ShareSourcePreparation、NearbyShareServer、NearbyShareHTTPServer、NativeShares | 通过现有项目创建私有网络 HTTP 链接。保存文件引用，不预读整文件，访问时核对来源。管理面板可选择、复制、显示二维码和撤销。网络切换、到期或撤销使链接与二维码失效。关闭创建开关不撤销已有链接。 |
| SecureInternetShareService.cs、ShareUploadCoordinator.cs、ShareCryptoService.cs、InternetShareRevokeStore.cs | NativeInternetShares、InternetShareService、InternetShareStaging、ShareCrypto、ShareBackend、InternetShareStore | 在设备与分享中保存 HTTPS 服务地址。部署配置 DROPSPACE_SHARE_BACKEND_URL 优先。更改地址仅影响新分享。复制暂存时计算清单摘要，显示暂存、排队、加密上传的进度，可取消。解密链接只在本次进程保留，重启后仍能用原服务及受保护的撤销凭据执行撤销、清理。 |
| ShareTargetActivationService.cs、WindowsShareIntegrationService.cs | Info.plist 中的 NSServices、AppDelegate.addToDropSpace、NativeServiceRequest、NativeSystemShare、WorkspaceItemRow | 从系统服务接收文件、文件夹、HTTP(S) 链接、文本和图片。启动中先保存本次服务的输入，再交给临时空间。图片沿用字节及像素限制。向外分享使用系统 NSSharingServicePicker，由用户选择服务。Windows 的包身份、Drop Tray 设置及防火墙状态不在 Mac 上模拟。 |
| Agent/TransferAgentDomain.cs | AgentTransfer、NativeAgentAccess | 对应 22 个命令，涵盖设备状态和配对、剪贴板通道、收发任务、历史、取消、附近和互联网分享。端点来自发现和应用配置。配对、解除信任、接受接收及撤销走本机确认。列表不返回授权密钥或链接令牌。只有显式创建与读取附近链接会返回用户可分享的网址。 |

## 互通范围

- 两台设备都要打开设备交接并连接到同一个专用网络。在 Mac 上刷新设备，选中 Windows 电脑后发起配对。保持 Mac 上的六位数字可见，在 Windows 上核对并确认。
- 两端都使用 _dropspace._tcp.local 服务。WindowsDnsSdDiscoveryService.ParseAnnouncement 能读出 macos 平台值，但要求同一包内带有 PTR、SRV、TXT 和 IPv4 地址。Bonjour 的实际回包、局域网的组播策略会影响 Windows 端能否看到 Mac。看见设备也不代表能从该端发起配对。
- Windows 的 MainPage.OnPairDeviceClicked 和 TransferAgentDomain 都经由 DeviceHandoffService.PairAsync，发起方要求对方是 Windows。CrossDeviceClipboardService.ConfigurePeerAsync 同样限制 Windows 端主动配置。平台值大小写和合法数字形式都会解析为同一个 MacOS 枚举，没有受支持的元数据别名能改变判断。Mac 的 Bonjour 信息、设备描述和配对请求都如实声明 MacOS。Windows 的 DropLinkHost 接收配对时接受已知的 MacOS 平台。以上结论来自源码核对，未确认两台真机的实际互通。
- 附近分享默认 10 分钟有效，只适合可信私有网络。互联网分享默认 24 小时，要求用户预先配置兼容的 HTTPS 服务。链接中的片段是解密材料，不会随 HTTP 请求发送给服务端。
- 休眠、网络换址和监听重连时保留已批准的接收会话与发送快照。连接恢复后，在“文件传输”的发送列表中点击“继续”，应用会重新查找同一台配对设备并查询它收到的分块。续传要求源文件未变且接收会话仍有效。主动关闭设备交接会取消正在执行的任务。应用重启可以恢复历史并处理暂存清理，不能继续上一次进程中尚未完成的发送。

## 本地网络与菜单

- 按 [Apple TN3179](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy) 声明本地网络用途和 Bonjour 服务类型。首次开启时可见服务启动进度。没有可用的设备或发现失败时，界面提供系统设置入口和“隐私与安全性 → 本地网络”路径。撤销权限后刷新失败会移除上次的设备选择。
- 系统分享选择器、设备交接、跨设备剪贴板、附近链接和互联网分享有独立入口。关闭同步会取消等待中的剪贴板选择和发送，保留普通交接。关闭交接同时关闭同步。读取已配对设备列表只读取元数据。隐藏的导航按钮不会获得键盘焦点。管理已有分享不要求重新开启创建开关。
- 设备开关保留原生辅助功能标签及说明。配对窗口逐位读出验证码，发送列表和取消配对对话框都带公开指纹前缀，可区分同名设备。服务地址有可见字段名，可用回车保存。
- 设备列表和发送选择器按平台使用 SF Symbols。文件收发、续传、在访达显示、分享链接与二维码操作采用带文字的原生控件。长译文下分享操作可自动纵向排列，收起导航栏时面板仍显示按钮文字。系统分享服务的名称和图标由 macOS 提供。

## 按需验证本机双端交接

2026 年 12 月 12 日，提交 7f428fc 的[本机双端验收](https://github.com/airanluo-dot/DropSpace/actions/runs/48985488024)在 macOS 26.7.3 arm64、Xcode 26.6、Swift 6.3.3 上通过。两套原生服务在 127.0.0.1 上用各自的真实 TLS 证书通信，错误指纹被拒绝，两端配对码与派生的 256 位密钥一致。长文本与带片段的网址双向交接并经 SQLite 重开核对，最后双方信任记录和测试密钥均已移除。

在 Apple Silicon Mac 上用 macOS 26 SDK 运行过同一版本的 `macos/scripts/check-native.sh` 后，可从仓库根目录运行 `python3 macos/scripts/review-droplink.py`。该命令复用刚构建的原生库，在独立临时目录内创建两个身份和两个工作区。两个 HTTPS 服务只监听 127.0.0.1 的动态端口，不执行 Bonjour 发现。

文本超过 64 KiB。接收端经 FileIntake 保存，由新打开的 ItemStore 从卡片读取全文。审批由脚本作出，密钥保存在各自的进程内存储中，临时资料在退出时删除。结果仅覆盖同一进程内的两套 Mac 协议服务，不覆盖真实钥匙串提示、系统剪贴板、Bonjour、独立设备或 Windows 互通。

## 本轮检查

- Linux 上使用 Swift 6.2.3 的严格并发模式编译相关 Core 源码。对收发、分享、剪贴板服务、代理命令与界面背后的状态对象做了移植类型检查。系统框架部分使用临时接口替身，此检查不验证 AppKit 或 SwiftUI。
- 针对实际风险，在隔离临时目录使用本机 SQLite、Glibc 对应的文件接口和 OpenSSL SHA-256 运行了接收流程。确认本地批准只能应用一次，两个分块中的重复提交不重复计数，进度与 SQLite 事务一致，整文件校验通过，清理后发布的文件仍保留。
- 使用实际发送客户端、接收会话、文件和 SQLite 配合进程内模拟传输，按 Windows 文件名规则发送 4 MiB 加 6 字节的中文名文件。在首块已提交时模拟响应丢失并重绑监听端口，续传仅发送第二块。接收端只需批准一次，保存结果逐字节相符。另一次传输中主动关闭交接，确认发出一次取消并移除该发送任务的续传状态。此检查未使用真实局域网或 Windows 设备。
- 验证了时间偏差下的乱序重放记录、单设备名额回退、剪贴板回执移除后重试、图片模式限制、HTTPS 来源解析。交接路由检查覆盖网址规范化、保留片段、摘要不符、重复和过期。以多块文件和带片段的网址检查分享暂存、摘要及累计进度。原文件被替换后附近分享拒绝读取，暂存副本保持不变，清理只删除暂存。
- 使用临时粘贴板替身检查服务输入，覆盖文件优先、带查询与片段的网址延迟提交、图片字节上限。修正了读取未声明文本类型可能挤掉图片的问题。对照 TransferAgentDomain.cs 的命令名与 AgentTransfer.swift 的分支，22 项相符。
- 查看第二轮 820 × 660 设备设置截图后，补上地址字段名并简化提示。以 NativeDevices、CrossDeviceClipboardService 和 AgentTransfer 配合隔离的系统接口替身，检查旧配置纠正、关闭时读取设备列表、钥匙串故障后重试、关闭同步时取消选择与挂起请求、保留设备交接，以及禁用时 Agent 发送不进行网络发现。
- 模拟已发现设备后被拒绝访问网络，确认旧选择清空，再次刷新能恢复。使用实际 DropLinkPairingClient 与本地模拟传输、密钥计算和确认窗口，检查请求如实声明 MacOS，用户取消时发送拒绝决定，不写入信任记录。
- 用模拟设备选择器和实际收件路由验证发送目的地。没有原文件的图片和手动发送的剪贴板文字会提示写入对方剪贴板，普通文字走交接确认。对方未开启剪贴板、已暂停记录、明确拒绝接收分别返回不同的提示。
- 未运行大范围功能测试。没有向真实设备、系统选择器或互联网后端发送用户数据。真实局域网双机互通、Keychain 交互、本地网络授权、菜单和系统服务交互、网络切换、加密服务端上传及撤销仍需在目标环境验证。Apple Silicon 构建及界面检查以本次构建记录为准。
