import AppKit
import CoreMedia
import CoreVideo
@preconcurrency import ScreenCaptureKit
import DropSpaceCore

/// An optional aid for macOS versions where the visible island lives inside a
/// display-sized MenuBarAgent window. The default geometry path works without
/// this monitor. Permission is only requested by the switch in Settings.
@MainActor final class IslandContourMonitor {
    private struct Target: Equatable {
        let id: CGDirectDisplayID
        let housing: IslandHousing
    }
    private var target: Target?
    private var pending: Task<Void, Never>?
    private var stream: SCStream?
    private var receiver: ContourReceiver?
    private var generation = 0
    private(set) var frame: CGRect?
    var onChange: (() -> Void)?

    func update(screen: NSScreen, housing: IslandHousing?, enabled: Bool) {
        guard enabled, let housing, housing.pill,
              let number = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber,
              let contour = IslandContour(housing: housing) else { stop(); return }
        let next = Target(id: number.uint32Value, housing: housing)
        guard target != next else { return }
        stop()
        target = next
        guard CGPreflightScreenCaptureAccess() else { return }
        let epoch = generation
        pending = Task { [weak self] in
            guard let content = try? await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true),
                  !Task.isCancelled, let self, epoch == generation,
                  let display = content.displays.first(where: { $0.displayID == next.id }) else { return }
            let anchor = CGRect(x: display.frame.minX + housing.camera.minX - housing.screen.minX,
                                y: display.frame.minY, width: housing.camera.width, height: housing.camera.height)
            let windows = content.windows.filter { window in
                guard let owner = window.owningApplication, window.frame.intersects(anchor),
                      owner.bundleIdentifier.hasPrefix("com.apple.") else { return false }
                return owner.bundleIdentifier.lowercased() == "com.apple.menubaragent" ||
                    owner.applicationName == "MenuBarAgent"
            }
            guard !windows.isEmpty else { return }
            // This inclusion list deliberately never falls back to a display
            // or a general menu bar capture when the system host is private.
            let filter = SCContentFilter(display: display, including: windows)
            filter.includeMenuBar = false
            let options = SCStreamConfiguration()
            options.sourceRect = contour.source
            options.width = Int(contour.source.width)
            options.height = Int(contour.source.height)
            options.pixelFormat = kCVPixelFormatType_32BGRA
            options.backgroundColor = CGColor.clear
            options.shouldBeOpaque = false
            options.showsCursor = false
            options.capturesAudio = false
            options.captureMicrophone = false
            options.queueDepth = 3
            options.minimumFrameInterval = CMTime(value: 1, timescale: 15)
            let receiver = ContourReceiver(contour: contour) { [weak self] box, ended in
                guard let self, epoch == self.generation else { return }
                if ended { self.stream = nil; self.receiver = nil }
                guard self.frame != box else { return }
                self.frame = box
                self.onChange?()
            }
            let session = SCStream(filter: filter, configuration: options, delegate: receiver)
            do {
                try session.addStreamOutput(receiver, type: .screen, sampleHandlerQueue: receiver.queue)
                self.receiver = receiver
                self.stream = session
                try await session.startCapture()
                if epoch != generation { try? await session.stopCapture() }
            } catch {
                guard epoch == generation else { return }
                self.stream = nil
                self.receiver = nil
            }
        }
    }

    /// Re-evaluate a denied permission or a lost system host only when the
    /// user returns to the app. Layout ticks never retry a stopped stream.
    func applicationActivated() {
        guard target != nil else { return }
        if stream == nil || !CGPreflightScreenCaptureAccess() { stop() }
    }

    func stop() {
        guard target != nil else { return }
        generation &+= 1
        target = nil
        pending?.cancel()
        pending = nil
        stream?.stopCapture(completionHandler: nil)
        stream = nil
        receiver = nil
        frame = nil
    }
}

private final class ContourReceiver: NSObject, SCStreamOutput, SCStreamDelegate, Sendable {
    let queue = DispatchQueue(label: "DropSpace.Island.Contour", qos: .userInitiated)
    private let contour: IslandContour
    private let receive: @MainActor @Sendable (CGRect?, Bool) -> Void
    init(contour: IslandContour, receive: @escaping @MainActor @Sendable (CGRect?, Bool) -> Void) {
        self.contour = contour
        self.receive = receive
    }

    func stream(_ stream: SCStream, didStopWithError error: any Error) {
        Task { @MainActor in receive(nil, true) }
    }
    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid,
              let metadata = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]], let code = metadata.first?[.status] as? Int,
              let status = SCFrameStatus(rawValue: code), status != .idle else { return }
        let box = status == .complete ? sampleBuffer.imageBuffer.flatMap { bounds($0) } : nil
        Task { @MainActor in receive(box, false) }
    }
    private func bounds(_ image: CVPixelBuffer) -> CGRect? {
        guard CVPixelBufferGetPixelFormatType(image) == kCVPixelFormatType_32BGRA,
              CVPixelBufferGetWidth(image) == Int(contour.source.width),
              CVPixelBufferGetHeight(image) == Int(contour.source.height),
              CVPixelBufferLockBaseAddress(image, .readOnly) == kCVReturnSuccess else { return nil }
        defer { CVPixelBufferUnlockBaseAddress(image, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddress(image)?.assumingMemoryBound(to: UInt8.self) else { return nil }
        let row = CVPixelBufferGetBytesPerRow(image)
        return contour.bounds { x, y in base[y * row + x * 4 + 3] }
    }
}
