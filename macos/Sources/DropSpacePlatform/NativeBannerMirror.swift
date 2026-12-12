import AppKit
@preconcurrency import ApplicationServices
import Observation

/// Opt-in, read-only projection of a banner that Notification Center is currently
/// displaying. No notification database, screen capture, history or background
/// text collection. The separate DropSpace notification channel owns delivery.
@MainActor @Observable public final class NativeBannerMirror {
    public enum Status: Sendable { case off, permission, waiting, paused, listening }
    public private(set) var status: Status = .off
    @ObservationIgnored var onBanner: ((NativeActivity?) -> Void)?
    @ObservationIgnored private var observers = [(NotificationCenter, NSObjectProtocol)]()
    @ObservationIgnored private var listener: AXObserver?
    @ObservationIgnored private var application: AXUIElement?
    @ObservationIgnored private var pid: pid_t = 0
    @ObservationIgnored private var destination: CGDirectDisplayID?
    @ObservationIgnored private var reading: Task<Void, Never>?
    @ObservationIgnored private var check: Task<Void, Never>?
    private let probe = VisibleBannerProbe()
    private var sessionInactive = false
    private var screensAsleep = false
    private var signature: Int?
    private var visibleUntil: ContinuousClock.Instant?
    private nonisolated static let centerID = "com.apple.notificationcenterui"
    private let signals = [kAXWindowCreatedNotification, kAXCreatedNotification, kAXLayoutChangedNotification,
                           kAXUIElementDestroyedNotification]

    /// Called only by the local, explicit confirmation button. No permission prompts
    /// from startup, lifecycle notifications, configuration refresh or agent actions.
    public func requestPermission() {
        guard !AXIsProcessTrusted() else { return }
        _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
    }

    /// A banner may be projected only on the same non-mirrored screen. Clear
    /// the previous projection before an Island can move to another display.
    public func setDestination(_ screen: NSScreen?) {
        let displayID = screen?.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID
        guard destination != displayID else { return }
        destination = displayID
        guard !observers.isEmpty else { return }
        reading?.cancel(); reading = nil
        check?.cancel(); check = nil
        accept(nil)
        reconnect()
        refresh()
    }

    func configure(_ enabled: Bool) {
        if !enabled { if status != .off { stop() }; return }
        if observers.isEmpty {
            let workspace = NSWorkspace.shared.notificationCenter
            observe(NSWorkspace.didLaunchApplicationNotification, at: workspace, centerOnly: true)
            observe(NSWorkspace.didTerminateApplicationNotification, at: workspace, centerOnly: true)
            observe(NSWorkspace.sessionDidResignActiveNotification, at: workspace)
            observe(NSWorkspace.sessionDidBecomeActiveNotification, at: workspace)
            observe(NSWorkspace.screensDidSleepNotification, at: workspace)
            observe(NSWorkspace.screensDidWakeNotification, at: workspace)
            observe(NSApplication.didBecomeActiveNotification, at: .default)
            observe(NSApplication.didChangeScreenParametersNotification, at: .default)
        }
        reconnect()
    }
    private func observe(_ name: Notification.Name, at source: NotificationCenter, centerOnly: Bool = false) {
        let token = source.addObserver(forName: name, object: nil, queue: .main) { [weak self] note in
            if centerOnly {
                let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
                guard app?.bundleIdentifier == NativeBannerMirror.centerID else { return }
            }
            MainActor.assumeIsolated {
                guard let self else { return }
                switch name {
                case NSWorkspace.sessionDidResignActiveNotification: self.sessionInactive = true
                case NSWorkspace.sessionDidBecomeActiveNotification: self.sessionInactive = false
                case NSWorkspace.screensDidSleepNotification: self.screensAsleep = true
                case NSWorkspace.screensDidWakeNotification: self.screensAsleep = false
                default: break
                }
                self.reconnect()
            }
        }
        observers.append((source, token))
    }
    private func reconnect() {
        guard !observers.isEmpty else { return }
        guard AXIsProcessTrusted() else { detach(); status = .permission; return }
        guard !sessionInactive, !screensAsleep, let destination, CGDisplayIsInMirrorSet(destination) == 0 else {
            detach(); status = .paused; return
        }
        guard let center = NSRunningApplication.runningApplications(withBundleIdentifier: Self.centerID).first(where: {
                  !$0.isTerminated && $0.bundleURL?.path.hasPrefix("/System/") == true
              }) else { detach(); status = .waiting; return }
        if center.processIdentifier == pid, listener != nil { return }
        detach()
        status = .waiting
        let app = AXUIElementCreateApplication(center.processIdentifier)
        AXUIElementSetMessagingTimeout(app, 0.05)
        var observer: AXObserver?
        let result = AXObserverCreate(center.processIdentifier, { _, _, _, context in
            guard let context else { return }
            // The observer's run loop source is installed and removed on main.
            let owner = Unmanaged<NativeBannerMirror>.fromOpaque(context).takeUnretainedValue()
            MainActor.assumeIsolated { owner.refresh() }
        }, &observer)
        guard result == .success, let observer else { return }
        let context = Unmanaged.passUnretained(self).toOpaque()
        var registered = false
        for signal in signals {
            if AXObserverAddNotification(observer, app, signal as CFString, context) == .success { registered = true }
        }
        guard registered else { return }
        application = app
        listener = observer
        pid = center.processIdentifier
        CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(observer), .commonModes)
        status = .listening
        refresh()
    }

    private func refresh() {
        guard listener != nil, reading == nil, let screen = destination else { return }
        check?.cancel()
        let target = pid
        reading = Task { [weak self, probe] in
            // Coalesce layout events while the system animates a new or reused banner.
            do { try await Task.sleep(for: .milliseconds(100)) } catch { return }
            let value = CGDisplayIsInMirrorSet(screen) != 0 ? nil : await probe.read(pid: target, display: CGDisplayBounds(screen))
            guard let self, !Task.isCancelled, pid == target, destination == screen else { return }
            reading = nil
            guard AXIsProcessTrusted(), CGDisplayIsInMirrorSet(screen) == 0 else { reconnect(); return }
            accept(value)
        }
    }
    private func accept(_ value: VisibleBanner?) {
        guard let value else {
            if visibleUntil != nil { onBanner?(nil) }
            visibleUntil = nil
            signature = nil
            return
        }
        if signature != value.signature {
            signature = value.signature
            visibleUntil = .now.advanced(by: .seconds(5))
            onBanner?(NativeActivity(kind: .notification, title: value.title, body: value.body, volume: nil,
                                     expiresAt: Date().addingTimeInterval(5)))
        }
        // Some versions omit a destroyed event. Confirm continued visibility only
        // during the five-second activity, with no ongoing idle polling.
        guard let visibleUntil else { return }
        guard visibleUntil > .now else {
            // Use monotonic time as well as the activity's wall-clock expiry.
            self.visibleUntil = nil
            onBanner?(nil)
            return
        }
        check = Task { [weak self] in
            do { try await Task.sleep(for: .milliseconds(500)) } catch { return }
            self?.refresh()
        }
    }
    private func detach() {
        reading?.cancel(); reading = nil
        check?.cancel(); check = nil
        if let listener, let application {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(listener), .commonModes)
            for signal in signals { AXObserverRemoveNotification(listener, application, signal as CFString) }
        }
        listener = nil
        application = nil
        pid = 0
        accept(nil)
    }
    func stop() {
        for (source, token) in observers { source.removeObserver(token) }
        observers.removeAll()
        detach()
        sessionInactive = false
        screensAsleep = false
        status = .off
    }
}

private struct VisibleBanner: Sendable {
    let title: String
    let body: String
    let signature: Int
    init?(labels: [String: String], identity: CFHashCode) {
        var lines = ["title", "subtitle", "body"].compactMap { labels[$0] }.filter { !$0.isEmpty }
        guard !lines.isEmpty else { return nil }
        title = String(lines.removeFirst().prefix(160))
        body = String(lines.joined(separator: " · ").prefix(512))
        var hash = Hasher()
        hash.combine(identity); hash.combine(title); hash.combine(body)
        signature = hash.finalize()
    }
}

/// Keep synchronous accessibility calls off the UI actor. Only role and geometry
/// metadata are used to locate the system banner. Text requires a separate live hit
/// on the label. Unrecognized hierarchy, hidden previews and history produce no text.
private actor VisibleBannerProbe {
    private let banners: Set<String> = ["AXNotificationCenterBanner", "AXNotificationCenterAlert",
                                         "AXNotificationCenterBannerStack", "AXNotificationCenterAlertStack"]
    private let labels: Set<String> = ["title", "subtitle", "body"]

    func read(pid: pid_t, display: CGRect) -> VisibleBanner? {
        guard AXIsProcessTrusted(), !Task.isCancelled else { return nil }
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.04)
        let desktop = AXUIElementCreateSystemWide()
        let end = ContinuousClock.now.advanced(by: .milliseconds(280))
        var roots = children(app, key: kAXWindowsAttribute)
        for child in children(app) where !roots.contains(where: { CFEqual($0, child) }) { roots.append(child) }
        var pending = roots.reversed().map { ($0, 0) }
        var count = 0
        while let (element, level) = pending.popLast(), count < 96, ContinuousClock.now < end, !Task.isCancelled {
            count += 1
            let role = attribute(element, kAXRoleAttribute) as? String
            guard role == kAXWindowRole || role == kAXGroupRole || role == kAXScrollAreaRole else { continue }
            let subrole = attribute(element, kAXSubroleAttribute) as? String ?? ""
            if banners.contains(subrole) {
                if let banner = visibleLabels(element, pid: pid, desktop: desktop, display: display, end: end) { return banner }
                continue
            }
            if level >= 9 || subrole.hasPrefix("AXNotificationCenter") { continue }
            pending += children(element).reversed().map { ($0, level + 1) }
        }
        return nil
    }

    private func visibleLabels(_ banner: AXUIElement, pid: pid_t, desktop: AXUIElement,
                               display: CGRect, end: ContinuousClock.Instant) -> VisibleBanner? {
        guard let bounds = frame(banner), display.contains(bounds) else { return nil }
        var candidates = [String: (AXUIElement, CGRect)]()
        var nestedBanners = 0
        var pending = children(banner).reversed().map { ($0, 0) }
        var count = 0
        while let (node, depth) = pending.popLast(), count < 32, ContinuousClock.now < end, !Task.isCancelled {
            count += 1
            let role = attribute(node, kAXRoleAttribute) as? String
            if role == kAXGroupRole || role == kAXScrollAreaRole {
                let subrole = attribute(node, kAXSubroleAttribute) as? String ?? ""
                if banners.contains(subrole) {
                    nestedBanners += 1
                    guard nestedBanners == 1 else { return nil }
                } else if subrole.hasPrefix("AXNotificationCenter") { continue }
                if depth < 6 { pending += children(node).reversed().map { ($0, depth + 1) } }
                continue
            }
            guard role == kAXStaticTextRole, let name = attribute(node, kAXIdentifierAttribute) as? String, labels.contains(name),
                  let region = frame(node), bounds.insetBy(dx: -1, dy: -1).contains(region),
                  display.contains(region) else { continue }
            // Detect ambiguous stacks before asking for any message text.
            guard candidates[name] == nil else { return nil }
            candidates[name] = (node, region)
        }
        guard pending.isEmpty else { return nil }
        var result = [String: String]()
        for (name, (node, region)) in candidates {
            guard ContinuousClock.now < end, !Task.isCancelled else { return nil }
            guard isTopmost(node, rect: region, pid: pid, desktop: desktop),
                  let text = visibleText(node) else { continue }
            result[name] = String(text.unicodeScalars.prefix(512)).trimmingCharacters(in: .whitespacesAndNewlines)
        }
        guard !Task.isCancelled else { return nil }
        return VisibleBanner(labels: result, identity: CFHash(banner))
    }
    private func visibleText(_ node: AXUIElement) -> String? {
        // Static labels normally expose just AXValue. If the system provides
        // a visible range, request only that substring, even when it is empty.
        guard let range = attribute(node, kAXVisibleCharacterRangeAttribute) else {
            return attribute(node, kAXValueAttribute) as? String
        }
        var value: CFTypeRef?
        guard AXUIElementCopyParameterizedAttributeValue(node, kAXStringForRangeParameterizedAttribute as CFString,
                                                        range, &value) == .success else { return nil }
        return value as? String
    }
    private func isTopmost(_ node: AXUIElement, rect: CGRect, pid: pid_t, desktop: AXUIElement) -> Bool {
        var hit: AXUIElement?, owner: pid_t = 0
        guard AXUIElementCopyElementAtPosition(desktop, Float(rect.midX), Float(rect.midY), &hit) == .success, let hit,
              AXUIElementGetPid(hit, &owner) == .success, owner == pid else { return false }
        return CFEqual(node, hit)
    }
    private func children(_ element: AXUIElement, key: String? = nil) -> [AXUIElement] {
        let names = key.map { [$0] } ?? [kAXVisibleChildrenAttribute, kAXChildrenAttribute]
        for name in names {
            if let list = attribute(element, name) as? [AXUIElement] { return Array(list.prefix(24)) }
        }
        return []
    }
    private func attribute(_ element: AXUIElement, _ key: String) -> CFTypeRef? {
        var output: CFTypeRef?
        guard !Task.isCancelled, AXUIElementCopyAttributeValue(element, key as CFString, &output) == .success else { return nil }
        return output
    }
    private func frame(_ element: AXUIElement) -> CGRect? {
        guard let location = attribute(element, kAXPositionAttribute), let size = attribute(element, kAXSizeAttribute),
              CFGetTypeID(location) == AXValueGetTypeID(), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
        var point = CGPoint.zero, extent = CGSize.zero
        guard AXValueGetValue(location as! AXValue, .cgPoint, &point), AXValueGetValue(size as! AXValue, .cgSize, &extent),
              extent.width > 0, extent.height > 0 else { return nil }
        return CGRect(origin: point, size: extent)
    }
}
