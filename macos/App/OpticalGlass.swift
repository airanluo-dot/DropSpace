import SwiftUI
import AppKit
import Metal
import QuartzCore
import CoreMedia
import CoreVideo
@preconcurrency import ScreenCaptureKit
import DropSpaceCore

/// Installed over the native material and below the Island content. This view
/// never requests permission. Only the explicit Settings action may do so.
struct OpticalGlass: NSViewRepresentable {
    let appearance: IslandAppearanceSettings
    let radius: CGFloat
    let visible: Bool
    var expandedProgress: CGFloat = 0
    /// Full width of the system reservation, centered in the parent panel.
    var cameraGap: CGFloat = 0

    func makeNSView(context: Context) -> OpticalGlassView { OpticalGlassView(frame: .zero) }
    func updateNSView(_ view: OpticalGlassView, context: Context) {
        view.configure(appearance, radius: radius, expanded: expandedProgress,
                       visible: visible, cameraGap: cameraGap)
    }
    static func dismantleNSView(_ view: OpticalGlassView, coordinator: ()) { view.retire() }
}

/// Convert an AppKit rectangle in global points to a display-local top-left
/// sourceRect. The lens bends inward. Only the blur taps and bilinear sampling
/// need real pixels outside the Island, even with maximum dispersion.
struct OpticalGlassCrop: Equatable, Sendable {
    let displayID: CGDirectDisplayID
    let sourceRect: CGRect
    let outputSize: CGSize
    let sourceSize: CGSize
    let origin: CGPoint
    let scale: CGFloat
    let fps: Int32
    let reservedHalfWidth: CGFloat

    init?(displayID: CGDirectDisplayID, screen: CGRect, view: CGRect, scale: CGFloat, blur: CGFloat,
          fps: Int32, cameraGap: CGFloat = 0) {
        guard view.width > 1, view.height > 1, screen.contains(view), scale > 0 else { return nil }
        let x = (view.minX - screen.minX) * scale
        let y = (screen.maxY - view.maxY) * scale
        let target = CGRect(x: x, y: y, width: view.width * scale, height: view.height * scale)
        // Also exclude the subpixel join at either edge when the panel moves
        // by a fractional point or its drawable is rounded to whole pixels.
        reservedHalfWidth = cameraGap > 0 ? ceil(cameraGap * scale / 2) + 1 : 0
        guard reservedHalfWidth == 0 || target.width >= 2 * reservedHalfWidth + 4 else { return nil }
        let padding = blur > 0 ? ceil(max(3, 3 * blur * scale)) + 2 : 1
        let display = CGRect(x: 0, y: 0, width: screen.width * scale, height: screen.height * scale)
        let pixels = target.insetBy(dx: -padding, dy: -padding).integral.intersection(display)
        self.displayID = displayID
        self.scale = scale
        self.fps = fps
        sourceRect = CGRect(x: pixels.minX / scale, y: pixels.minY / scale,
                            width: pixels.width / scale, height: pixels.height / scale)
        sourceSize = pixels.size
        outputSize = CGSize(width: target.width.rounded(), height: target.height.rounded())
        origin = CGPoint(x: x - pixels.minX, y: y - pixels.minY)
    }
}

@MainActor final class OpticalGlassView: NSView {
    private var material = IslandAppearanceSettings()
    private var radius: CGFloat = 0
    private var expanded: CGFloat = 0
    private var cameraGap: CGFloat = 0
    private var requested = false
    private var awake = true
    private var screensAwake = true
    private var sessionActive = true
    private var attached = false
    private var crop: OpticalGlassCrop?
    private var pending: Task<Void, Never>?
    private var capture: OpticalGlassSession?
    private var revision = 0

    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    func configure(_ appearance: IslandAppearanceSettings, radius: CGFloat, expanded: CGFloat, visible: Bool, cameraGap: CGFloat) {
        material = appearance
        self.radius = radius
        self.expanded = expanded
        self.cameraGap = cameraGap
        requested = visible && appearance.opticalGlassEnabled &&
            [.glass, .ink, .invertedInk].contains(appearance.glassStyle)
        synchronize()
    }

    override func viewWillMove(toWindow newWindow: NSWindow?) {
        detach()
        super.viewWillMove(toWindow: newWindow)
    }
    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        guard let window else { return }
        attached = true
        wantsLayer = true
        setAccessibilityElement(false)
        let center = NotificationCenter.default
        for name in [NSWindow.didMoveNotification, NSWindow.didResizeNotification,
                     NSWindow.didChangeBackingPropertiesNotification, NSWindow.didChangeScreenNotification,
                     NSWindow.didChangeOcclusionStateNotification] {
            center.addObserver(self, selector: #selector(refresh), name: name, object: window)
        }
        center.addObserver(self, selector: #selector(tearDown), name: NSWindow.willCloseNotification, object: window)
        center.addObserver(self, selector: #selector(tearDown), name: NSApplication.willTerminateNotification, object: nil)
        center.addObserver(self, selector: #selector(accessChanged), name: NSApplication.didBecomeActiveNotification, object: nil)
        for name in [NSApplication.didHideNotification, NSApplication.didUnhideNotification,
                     NSApplication.didChangeScreenParametersNotification] {
            center.addObserver(self, selector: #selector(refresh), name: name, object: nil)
        }
        let workspace = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.didWakeNotification,
                     NSWorkspace.screensDidSleepNotification, NSWorkspace.screensDidWakeNotification,
                     NSWorkspace.sessionDidResignActiveNotification, NSWorkspace.sessionDidBecomeActiveNotification,
                     NSWorkspace.didDeactivateApplicationNotification,
                     NSWorkspace.accessibilityDisplayOptionsDidChangeNotification] {
            workspace.addObserver(self, selector: #selector(workspaceChanged), name: name, object: nil)
        }
        synchronize()
    }
    override func layout() { super.layout(); synchronize() }
    override func viewDidHide() { super.viewDidHide(); stop() }
    override func viewDidUnhide() { super.viewDidUnhide(); synchronize() }

    @objc private func refresh(_ notification: Notification) { synchronize() }
    @objc private func tearDown(_ notification: Notification) { retire() }
    @objc private func accessChanged(_ notification: Notification) {
        guard requested else { return }
        if !CGPreflightScreenCaptureAccess() { stop(); return }
        if capture == nil && pending == nil { crop = nil }
        synchronize()
    }
    @objc private func workspaceChanged(_ notification: Notification) {
        switch notification.name {
        case NSWorkspace.willSleepNotification: awake = false
        case NSWorkspace.didWakeNotification: awake = true
        case NSWorkspace.screensDidSleepNotification: screensAwake = false
        case NSWorkspace.screensDidWakeNotification: screensAwake = true
        case NSWorkspace.sessionDidResignActiveNotification: sessionActive = false
        case NSWorkspace.sessionDidBecomeActiveNotification: sessionActive = true
        case NSWorkspace.didDeactivateApplicationNotification:
            // A non-activating island can remain on screen when leaving
            // Privacy & Security for Finder without reactivating DropSpace.
            let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
            if app?.bundleIdentifier == "com.apple.systempreferences" { accessChanged(notification) }
            return
        default: break
        }
        synchronize()
    }

    func retire() { requested = false; detach() }
    private func detach() {
        attached = false
        NotificationCenter.default.removeObserver(self)
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        stop()
    }
    private func stop() {
        guard crop != nil || capture != nil || pending != nil else { return }
        revision &+= 1
        crop = nil
        pending?.cancel(); pending = nil
        capture?.stop(); capture = nil
    }
    private func target() -> OpticalGlassCrop? {
        guard requested, attached, awake, screensAwake, sessionActive, !NSApp.isHidden,
              !isHiddenOrHasHiddenAncestor, !visibleRect.isEmpty,
              let window, window.isVisible, window.occlusionState.contains(.visible),
              !window.isMiniaturized, window.alphaValue > 0,
              !NSWorkspace.shared.accessibilityDisplayShouldReduceTransparency,
              !NSWorkspace.shared.accessibilityDisplayShouldIncreaseContrast,
              let screen = window.screen,
              let id = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber else { return nil }
        let rect = window.convertToScreen(convert(bounds, to: nil))
        let rate: Int
        switch material.liquidGlassRefreshRate {
        case .standard: rate = 30
        case .high: rate = 60
        case .veryHigh: rate = 120
        case .ultra: rate = max(1, screen.maximumFramesPerSecond)
        }
        return OpticalGlassCrop(displayID: id.uint32Value, screen: screen.frame, view: rect,
                                scale: window.backingScaleFactor, blur: material.liquidGlassBlur,
                                fps: Int32(rate), cameraGap: cameraGap)
    }

    private func synchronize() {
        guard let next = target() else { stop(); return }
        let uniforms = OpticalGlassUniforms(crop: next, appearance: material, radius: radius, expanded: expanded)
        if crop == next {
            capture?.update(uniforms)
            return
        }
        // A crop is immutable during capture. Stop the old stream immediately
        // and coalesce panel animation before opening the new display region.
        stop()
        crop = next
        let run = revision
        pending = Task { [weak self] in
            do {
                try await Task.sleep(for: .milliseconds(65))
                guard self?.revision == run, self?.target() == next, CGPreflightScreenCaptureAccess() else {
                    self?.failed(run)
                    return
                }
                let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
                try Task.checkCancellation()
                guard let self, revision == run else { return }
                guard target() == next, CGPreflightScreenCaptureAccess(),
                      let layer, let display = content.displays.first(where: { $0.displayID == next.displayID }),
                      let own = content.applications.first(where: { $0.processID == ProcessInfo.processInfo.processIdentifier }) else {
                    failed(run)
                    return
                }
                // The camera and any activity near it belong to macOS. Remove
                // the system hosts as well as the menu bar from the source.
                let systemHosts = content.applications.filter {
                    ["com.apple.menubaragent", "com.apple.systemuiserver", "com.apple.controlcenter",
                     "com.apple.notificationcenterui"].contains($0.bundleIdentifier.lowercased()) ||
                    $0.applicationName == "MenuBarAgent"
                }
                let current = OpticalGlassUniforms(crop: next, appearance: material, radius: radius, expanded: expanded)
                let session = try OpticalGlassSession(display: display, excluding: [own] + systemHosts, crop: next, bounds: bounds,
                    layer: layer, uniforms: current) { [weak self] in self?.failed(run) }
                capture = session
                pending = nil
                session.start()
            } catch { self?.failed(run) }
        }
    }

    private func failed(_ run: Int) {
        guard revision == run else { return }
        revision &+= 1
        // Leave this crop on native material until visibility or geometry changes.
        pending = nil
        capture?.stop(); capture = nil
    }
}

/// Single-display, single-rectangle session. Excluding the entire application
/// covers both the main floating panel and any glow panels created later.
@MainActor private final class OpticalGlassSession {
    private let renderer: OpticalGlassRenderer
    private var uniforms: OpticalGlassUniforms
    private let stream: SCStream
    private let surface: CAMetalLayer
    private var stopped = false
    private let failure: @MainActor @Sendable () -> Void

    init(display: SCDisplay, excluding applications: [SCRunningApplication], crop: OpticalGlassCrop,
         bounds: CGRect, layer: CALayer, uniforms: OpticalGlassUniforms,
         failed: @escaping @MainActor @Sendable () -> Void) throws {
        guard let device = MTLCreateSystemDefaultDevice() else { throw OpticalGlassError.noDevice }
        let surface = CAMetalLayer()
        surface.device = device
        surface.frame = bounds
        surface.contentsScale = crop.scale
        surface.drawableSize = crop.outputSize
        surface.pixelFormat = .bgra8Unorm
        surface.colorspace = CGColorSpace(name: CGColorSpace.sRGB)
        surface.isOpaque = false
        surface.framebufferOnly = true
        surface.maximumDrawableCount = 3
        self.surface = surface
        self.uniforms = uniforms
        self.failure = failed
        renderer = OpticalGlassRenderer(device: device, layer: surface, uniforms: uniforms, failed: failed)

        let filter = SCContentFilter(display: display, excludingApplications: applications, exceptingWindows: [])
        filter.includeMenuBar = false
        let config = SCStreamConfiguration()
        config.width = Int(crop.sourceSize.width)
        config.height = Int(crop.sourceSize.height)
        config.sourceRect = crop.sourceRect
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.colorSpaceName = CGColorSpace.sRGB
        config.queueDepth = 3
        config.minimumFrameInterval = CMTime(value: 1, timescale: crop.fps)
        config.showsCursor = false
        config.capturesAudio = false
        config.captureMicrophone = false
        stream = SCStream(filter: filter, configuration: config, delegate: renderer)
        try stream.addStreamOutput(renderer, type: .screen, sampleHandlerQueue: renderer.queue)
        layer.addSublayer(surface)
    }

    func update(_ value: OpticalGlassUniforms) {
        guard !stopped, uniforms != value else { return }
        uniforms = value
        renderer.update(value)
    }

    func start() {
        stream.startCapture { [self] error in
            Task { @MainActor in
                if self.stopped { self.endStream() }
                else if error != nil { self.failure() }
            }
        }
    }
    func stop() {
        guard !stopped else { return }
        stopped = true
        surface.removeFromSuperlayer()
        renderer.stop()
        try? stream.removeStreamOutput(renderer, type: .screen)
        endStream()
    }
    private func endStream() { stream.stopCapture(completionHandler: nil) }
}
