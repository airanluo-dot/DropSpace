import AppKit
import CoreAudio
import IOKit.ps
import ApplicationServices
import DropSpaceCore

public extension NSScreen {
    var islandHousing: IslandHousing? {
        IslandHousing(screen: frame, topInset: safeAreaInsets.top,
                      left: auxiliaryTopLeftArea, right: auxiliaryTopRightArea)
    }
    func islandViewport(compactScale: Double) -> IslandViewport {
        let inset = safeAreaInsets
        let safe = CGRect(x: frame.minX + inset.left, y: frame.minY + inset.bottom,
                          width: frame.width - inset.left - inset.right, height: frame.height - inset.top - inset.bottom)
        return IslandViewport(workArea: visibleFrame.intersection(safe), compactScale: compactScale,
                              backingScale: backingScaleFactor)
    }
}

/// Combines the camera, window geometry and system state without a prompt.
/// The separate opt-in contour monitor contributes only a rectangle.
@MainActor public final class IslandSystemRegion {
    public var onChange: (() -> Void)?
    private var housing: IslandHousing?
    private var evidence = Evidence()
    private var bannerUntil = Date.distantPast
    private var audioUntil = Date.distantPast
    private var extentsUntil = Date.distantPast
    private let volume: NativeVolumeObserver
    private let volumeOwner = UUID()
    private let contour = IslandContourMonitor()
    private var task: Task<Void, Never>?
    private struct Evidence: Sendable {
        var frames: [CGRect] = []
        var recording = false
        var playing = false
        var externalPower: Bool?
    }

    public init(volume: NativeVolumeObserver) {
        self.volume = volume
        contour.onChange = { [weak self] in self?.onChange?() }
    }
    public func applicationActivated() { contour.applicationActivated() }
    public func outputDidChange() {
        guard housing?.pill == true else { return }
        let now = Date(), wasVisible = bannerUntil > now
        bannerUntil = max(bannerUntil, now.addingTimeInterval(2.2))
        if !wasVisible { onChange?() }
    }
    public func update(screen: NSScreen, visible: Bool, playing: Bool, extra: Double, measure: Bool) -> IslandExclusion? {
        let next = visible ? screen.islandHousing : nil
        if next != housing {
            stop()
            housing = next
            if let next, next.pill {
                volume.setControl(volumeOwner, active: true)
                let desktopTop = NSScreen.screens.first?.frame.maxY ?? screen.frame.maxY
                task = Task { [weak self] in
                    // A separate system activity can begin without a screen,
                    // Space or frontmost-application change. Limit observation
                    // to a visible island on an actual pill display.
                    while !Task.isCancelled {
                        let sample = await Task.detached(priority: .utility) {
                            Self.read(next, desktopTop: desktopTop)
                        }.value
                        guard !Task.isCancelled else { return }
                        self?.accept(sample)
                        do { try await Task.sleep(for: .milliseconds(500), tolerance: .milliseconds(80)) }
                        catch { return }
                    }
                }
            }
        }
        contour.update(screen: screen, housing: next, enabled: measure && !NSApp.isHidden)
        var frames = evidence.frames
        if let frame = contour.frame { frames.append(frame) }
        return next?.exclusion(systemFrames: frames, playing: playing || evidence.playing,
                               receivingInput: evidence.recording, powerBanner: bannerUntil > Date(), extra: extra)
    }

    public func stop() {
        contour.stop()
        task?.cancel()
        task = nil
        if housing?.pill == true { volume.setControl(volumeOwner, active: false) }
        housing = nil
        evidence = Evidence()
        bannerUntil = .distantPast
        audioUntil = .distantPast
        extentsUntil = .distantPast
    }

    private func accept(_ sample: Evidence) {
        let now = Date()
        var next = sample
        // Allow the system's hide animation and gaps between tracks to finish.
        if sample.playing { audioUntil = now.addingTimeInterval(1.6) }
        else if audioUntil > now { next.playing = true }
        if !sample.frames.isEmpty { extentsUntil = now.addingTimeInterval(0.8) }
        else if extentsUntil > now { next.frames = evidence.frames }
        var changed = next.frames != evidence.frames || next.recording != evidence.recording || next.playing != evidence.playing
        if evidence.externalPower == false && next.externalPower == true {
            bannerUntil = now.addingTimeInterval(4)
            changed = true
        } else if bannerUntil != .distantPast && bannerUntil <= now {
            bannerUntil = .distantPast
            changed = true
        }
        evidence = next
        if changed { onChange?() }
    }

    private nonisolated static func read(_ housing: IslandHousing, desktopTop: CGFloat) -> Evidence {
        var result = Evidence()
        if let blob = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
           let source = IOPSGetProvidingPowerSourceType(blob)?.takeUnretainedValue() {
            result.externalPower = (source as String) == kIOPSACPowerValue
        }
        (result.recording, result.playing) = audioActivity()
        func toAppKit(_ value: CGRect) -> CGRect {
            CGRect(x: value.minX, y: desktopTop - value.maxY, width: value.width, height: value.height)
        }
        let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
            as? [[String: Any]] ?? []
        var menuAgent: pid_t?
        for info in windows {
            guard let owner = info[kCGWindowOwnerName as String] as? String,
                  ["MenuBarAgent", "Control Center", "ControlCenter", "Window Server", "SystemUIServer", "NotificationCenter"].contains(owner),
                  let pid = info[kCGWindowOwnerPID as String] as? Int32, pid != getpid(),
                  let bounds = info[kCGWindowBounds as String] as? [String: Any],
                  let rect = CGRect(dictionaryRepresentation: bounds as CFDictionary) else { continue }
            if owner == "MenuBarAgent" { menuAgent = pid }
            let frame = toAppKit(rect)
            if housing.isAdjacent(frame) { result.frames.append(frame) }
        }
        // Some builds draw in a full-display MenuBarAgent host. When the
        // user has already granted Accessibility, collect only the geometry
        // of that system app's elements next to the camera.
        if let menuAgent, AXIsProcessTrusted() {
            let app = AXUIElementCreateApplication(menuAgent)
            AXUIElementSetMessagingTimeout(app, 0.06)
            let camera = housing.camera
            for x in [camera.minX - 3, camera.maxX + 3] {
                var element: AXUIElement?
                guard AXUIElementCopyElementAtPosition(app, Float(x), Float(desktopTop - camera.midY), &element) == .success,
                      let element else { continue }
                var current: AXUIElement? = element
                for _ in 0..<4 {
                    guard let entry = current, let raw = frame(of: entry) else { break }
                    let frame = toAppKit(raw)
                    if housing.isAdjacent(frame) { result.frames.append(frame) }
                    var parent: CFTypeRef?
                    guard AXUIElementCopyAttributeValue(entry, kAXParentAttribute as CFString, &parent) == .success,
                          let parent, CFGetTypeID(parent) == AXUIElementGetTypeID() else { break }
                    current = (parent as! AXUIElement)
                }
            }
        }
        return result
    }

    private nonisolated static func frame(of element: AXUIElement) -> CGRect? {
        var origin: CFTypeRef?, size: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, kAXPositionAttribute as CFString, &origin) == .success,
              AXUIElementCopyAttributeValue(element, kAXSizeAttribute as CFString, &size) == .success,
              let origin, let size, CFGetTypeID(origin) == AXValueGetTypeID(), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
        var point = CGPoint.zero, extent = CGSize.zero
        guard AXValueGetValue(origin as! AXValue, .cgPoint, &point),
              AXValueGetValue(size as! AXValue, .cgSize, &extent) else { return nil }
        return CGRect(origin: point, size: extent)
    }

    private nonisolated static func audioActivity() -> (input: Bool, output: Bool) {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyProcessObjectList,
            mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        let system = AudioObjectID(kAudioObjectSystemObject)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr, size > 0 else { return (false, false) }
        var processes = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        let result = processes.withUnsafeMutableBytes { AudioObjectGetPropertyData(system, &address, 0, nil, &size, $0.baseAddress!) }
        guard result == noErr else { return (false, false) }
        func anyRunning(_ property: AudioObjectPropertySelector) -> Bool {
            address.mSelector = property
            return processes.contains { process in
                var flag: UInt32 = 0, bytes = UInt32(MemoryLayout<UInt32>.size)
                return AudioObjectGetPropertyData(process, &address, 0, nil, &bytes, &flag) == noErr && flag != 0
            }
        }
        return (anyRunning(kAudioProcessPropertyIsRunningInput), anyRunning(kAudioProcessPropertyIsRunningOutput))
    }
}
