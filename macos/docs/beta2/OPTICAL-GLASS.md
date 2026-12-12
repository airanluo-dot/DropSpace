# 0.1.0 Beta 2 悬浮岛光学玻璃

Windows 基线取自 `v1.4.0-beta.1`（`5bc2a79`，复核至 `f0febba`）的 `src/DropSpace.MusicBackground/LiquidGlass/LiquidGlass.hlsl`、`LiquidGlassRenderer.cs` 和 `Services/OverlayMaterialController.cs`。macOS 的三处实现为 `App/OpticalGlass.swift`、`OpticalGlassRenderer.swift` 和 `OpticalGlass.metal`。视图位于系统材质之上、文字与交互层之下。未启用、权限缺失或捕获和 GPU 处理失败时显示系统材质。

## 取样范围与生命周期

- 设置中的开关默认关闭，仅直接启用时可请求屏幕录制权限。应用内代理不能修改这一项。启动取样前调用 `CGPreflightScreenCaptureAccess()`。已保存的设置不会从背景视图触发权限申请。
- 仅可见的悬浮玻璃使用 [ScreenCaptureKit 的 sourceRect](https://developer.apple.com/documentation/screencapturekit/scstreamconfiguration/sourcerect)。将 AppKit 全局坐标换算为显示器左上角起算的本地坐标，按实际缩放换算输出像素。模糊核与双线性插值所需边缘裁至该屏幕范围。跨屏悬浮岛、包围摄像头的两翼、实色和亚克力材质都不取样。
- 使用[应用排除过滤器](https://developer.apple.com/documentation/screencapturekit/sccontentfilter/init(display:excludingapplications:exceptingwindows:))排除 DropSpace 本身及后续创建的光晕面板。只接收屏幕输出，关闭音频、麦克风和指针。Metal 直接读取 IOSurface 纹理，仅保留当前画面及尚未完成的 GPU 工作，未实现像素回读、保存或传输。
- 隐藏、关闭、切换显示器、设备或屏幕休眠、会话失活、增加对比度、减少透明度和关闭光学选项都会移除图层并停止流。停用时同步关闭帧入口并移除 `SCStream` 输出，排队中的旧帧不再绘制，渲染队列释放最近画面、临时纹理并刷新 Core Video 纹理缓存。已编码的 Metal 命令仅保持资源至 GPU 完成。位置或尺寸变化先停用旧区域，在几何稳定 65 毫秒后按新区重建，移动过程保留原生材质。

## 视觉行为

- 目标刷新率为 30、60、120 帧或显示器上限。实际帧率由屏幕更新、系统和 GPU 决定。无画面变化时复用屏幕帧。
- 开启模糊后执行水平和垂直各 25 点高斯采样，再用圆角轮廓法线和折射率 1.46 计算镜面位移，按色散拆分 RGB 通道。暗色覆盖随亮度变化，墨染与反向墨染具有相反渐变方向。紧凑状态沿用原始透镜宽度，展开进度控制边缘影响范围。
- 着色器从本仓库 Apache-2.0 许可下自行实现的 HLSL 移植，未引入 WinIsland 的 GPL 代码、二进制或其他第三方素材。历史来源见[Windows 材质说明](../../../docs/dev/1.1-beta4-liquid-glass.md)。

## 核实范围

Swift 6.2.3 的定向检查使用实际裁剪和参数代码，验证了副屏负坐标、Retina 比例、顶部和底部裁剪、跨屏拒绝、正反渐变参数及与 Metal 相同的 64 字节常量布局。Apple Silicon 任务 `48981131297` 在关闭光学玻璃的独立配置中编译并启动了包含这两份 Swift 文件的审阅程序。[构建 `9c51a0e` 的原生打包任务](https://github.com/airanluo-dot/DropSpace/actions/runs/48981996091)使用 Apple Metal 编译器编译了 `OpticalGlass.metal`，并将其链接到 Release 应用包内的 `Contents/Resources/default.metallib`。两次任务均未执行光学玻璃着色器。真实授权、帧交付、外接屏移动、休眠唤醒与视觉效果尚需在 macOS 实机验证。该检查没有读取任何用户屏幕画面。
