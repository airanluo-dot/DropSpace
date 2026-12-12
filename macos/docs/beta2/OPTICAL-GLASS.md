# 0.1.0 Beta 2 灵动岛光学玻璃

灵动岛默认使用纯黑色，不随主窗口的浅色主题变化。透明玻璃、墨染和反向墨染可选光学折射。光学效果位于系统材质之上、文字和交互层之下。未启用、权限不足或取样和 GPU 处理失败时保留原生材质。

Windows 基线取自 `v1.4.0-beta.1`（`5bc2a79`，复核至 `f0febba`）的 `src/DropSpace.MusicBackground/LiquidGlass/LiquidGlass.hlsl`、`LiquidGlassRenderer.cs` 和 `Services/OverlayMaterialController.cs`。macOS 的实现为 `App/OpticalGlass.swift`、`OpticalGlassRenderer.swift` 和 `OpticalGlass.metal`。

## 取样范围与生命周期

- 光学效果默认关闭。仅在设置中主动开启时可请求屏幕录制权限，应用内代理不能修改这一项。视图启动取样前使用 `CGPreflightScreenCaptureAccess()` 查询已有权限，加载配置不会触发申请。离开系统设置或重新激活 DropSpace 时复核权限，系统报告权限已失效就停止取样。
- 可见的玻璃使用 [ScreenCaptureKit 的 sourceRect](https://developer.apple.com/documentation/screencapturekit/scstreamconfiguration/sourcerect)。将 AppKit 全局坐标换算为显示器左上角起算的本地坐标，按实际缩放换算输出像素。模糊核与双线性插值所需边缘裁至屏幕范围。跨屏、纯黑和亚克力材质不取样。
- 使用[应用排除过滤器](https://developer.apple.com/documentation/screencapturekit/sccontentfilter/init(display:excludingapplications:exceptingwindows:))排除 DropSpace 及其光晕面板，并排除已识别的 MenuBarAgent、SystemUIServer、控制中心和通知中心进程。[includeMenuBar](https://developer.apple.com/documentation/screencapturekit/sccontentfilter/includemenubar) 设为关闭。关闭音频、麦克风和指针。Metal 直接读取 IOSurface 纹理，仅保留当前画面和未完成的 GPU 工作，无像素回读、保存或传输。
- 隐藏、关闭、切换显示器、设备或屏幕休眠、会话失活、增加对比度、减少透明度和关闭光学选项都会移除图层并停止流。停用时同步关闭帧入口并移除 `SCStream` 输出，丢弃排队中的旧帧。渲染队列释放最近画面、临时纹理并刷新 Core Video 纹理缓存。已编码的 Metal 命令保持资源至 GPU 完成。

## 摄像区和视觉行为

- 紧凑条横向包住摄像区时，左右两侧共用主面板的一条光学取样流。矩形覆盖整个面板，包含过滤后位于中央预留区背后的背景。居中宽度取自 [系统避让区域](ISLAND.md)，随系统活动改变。保留区向两边各扩展至少一个物理像素，着色器在中央直接输出黑色。两次模糊和三个色散通道都把双线性采样范围限制在各自一侧。主面板负责黑色过渡。
- 在展开、拖放或竖排时，镜头旁的操作按钮使用原生材质和中央黑色过渡。光学效果只取样下方内容面板，避免在菜单栏上为两个小按钮额外开启录屏流。
- 位置、尺寸或预留范围变化时停用旧区域，几何稳定 65 毫秒后重建。移动过程保留原生材质。目标刷新率为 30、60、120 帧或显示器上限，实际帧率取决于画面变化、系统和 GPU。无变化时复用屏幕帧。
- 开启模糊后执行水平和垂直各 25 点高斯采样，再用圆角轮廓法线和折射率 1.46 计算位移，按色散拆分 RGB 通道。根据像素亮度压低明亮背景，保持白字可读，用户可进一步调节暗色覆盖。墨染与反向墨染具有相反渐变方向。紧凑状态沿用原始透镜宽度，展开进度控制边缘影响范围。
- 着色器从本仓库 Apache-2.0 许可下自行实现的 HLSL 移植，未引入 WinIsland 的 GPL 代码、二进制或其他第三方素材。历史来源见[Windows 材质说明](../../../docs/dev/1.1-beta4-liquid-glass.md)。

## 核实范围

Swift 6.2.3 使用实际裁剪和参数代码验证副屏负坐标、Retina 比例、顶部和底部裁剪、跨屏拒绝、正反渐变参数及 64 字节常量布局。将着色器的取样边界函数提取到临时 CPU 程序，以 288 组位置、缩放、模糊与预留宽度核对半像素边界和跨区偏移。所有组合通过。

在临时 CPU 数值检查中，将着色器的明暗映射用于全部 16,777,216 种 8 位 RGB 颜色。假设不透明底色、无额外暗色覆盖、白色文字以 sRGB 混合，纯白和 55% 不透明度白字的最低对比度分别约为 11.48:1 和 4.68:1。计算只覆盖文字区域的底色，未计入外缘高光、字体抗锯齿和显示器色彩管理。

[96fdab3 的原生打包任务](https://github.com/airanluo-dot/DropSpace/actions/runs/48986140885)使用 Apple Metal 编译器编译包含两侧裁剪和亮度调整的 `OpticalGlass.metal` 并链接到 Release 应用包内的 `Contents/Resources/default.metallib`。这次 Xcode 编译成功，随后在创建 DMG 时失败。[cd7977d 的后续构建](https://github.com/airanluo-dot/DropSpace/actions/runs/48987911625)确认着色器库存在，DMG 创建、挂载和复制启动成功。数值检查使用合成数据，未读取用户屏幕。实机仍需验证录屏授权、HDR、不同缩放比例、多屏切换和帧率。
