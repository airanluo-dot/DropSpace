import AppKit
import CoreAudio
import IOKit.ps
import ApplicationServices
import DropSpaceCore

/// Reads window rectangles and device state, never pixels, titles, microphone
/// samples or another app's Live Activity payload. No permission prompts.
@MainActor public final class IslandSystemRegion {
    public var onChange: (() -> Void)?
    private var housing: IslandHousing?
    private var evidence = Evidence()
    private var powerUntil = Date.distantPast
    private var task: Task<Void, Never>?
    private struct Evidence: Sendable {
        var frames: [CGRect] = []
        var recording = false
        var externalPower: Bool?
    }

    public init() {}
    public func update(screen: NSScreen, visible: Bool, playing: Bool, extra: Double) -> IslandExclusion? {
        let next = visible ? IslandHousing(screen: screen.frame, topInset: screen.safeAreaInsets.top,
                                         left: screen.auxiliaryTopLeftArea, right: screen.auxiliaryTopRightArea) : nil
        if next != housing {
            stop()
            housing = next
            if let next, next.pill {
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
        return next?.exclusion(systemFrames: evidence.frames, playing: playing, receivingInput: evidence.recording,
                               powerBanner: powerUntil > Date(), extra: extra)
    }

    public func stop() {
        task?.cancel()
        task = nil
        housing = nil
        evidence = Evidence()
        powerUntil = .distantPast
    }

    private func accept(_ next: Evidence) {
        var changed = next.frames != evidence.frames || next.recording != evidence.recording
        if evidence.externalPower == false && next.externalPower == true {
            powerUntil = Date().addingTimeInterval(4)
            changed = true
        } else if powerUntil != .distantPast && powerUntil <= Date() {
            powerUntil = .distantPast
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
        result.recording = inputInUse()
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

    private nonisolated static func inputInUse() -> Bool {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyProcessObjectList,
            mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        let system = AudioObjectID(kAudioObjectSystemObject)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr, size > 0 else { return false }
        var processes = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        let result = processes.withUnsafeMutableBytes { AudioObjectGetPropertyData(system, &address, 0, nil, &size, $0.baseAddress!) }
        guard result == noErr else { return false }
        address.mSelector = kAudioProcessPropertyIsRunningInput
        return processes.contains { process in
            var flag: UInt32 = 0, bytes = UInt32(MemoryLayout<UInt32>.size)
            return AudioObjectGetPropertyData(process, &address, 0, nil, &bytes, &flag) == noErr && flag != 0
        }
    }
}
