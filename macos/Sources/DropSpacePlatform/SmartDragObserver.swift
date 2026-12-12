import AppKit
import DropSpaceCore

/// The public AppKit drag pasteboard advertises type identifiers before a drop.
/// Observe a fresh change only during the current press. Never ask a source to
/// materialize file promises or read its contents to decide whether to wake.
@MainActor public final class SmartDragObserver {
    public var onWake: ((CGPoint) -> Void)?
    public var onEnd: (() -> Void)?
    public var settings = AppSettings() {
        didSet {
            if running && (oldValue.fileDragWakeMode != settings.fileDragWakeMode ||
                           oldValue.smartDragExcludedProcesses != settings.smartDragExcludedProcesses) { install() }
        }
    }
    private var running = false
    private var local: Any?
    private var global: Any?
    private var timer: Timer?
    private let board = NSPasteboard(name: .drag)
    private var origin = CGPoint.zero
    private var previous = CGPoint.zero
    private var initialCount = 0
    private var started: TimeInterval = 0
    private var lastMovement: TimeInterval = 0
    private var fired = false
    private var statistics = SmartDragStatistics()
    public init() {}
    public func start() {
        guard !running else { return }
        running = true
        install()
    }
    public func stop() { running = false; install() }
    public func markDropAccepted() { statistics.accepted += 1 }
    public var compatibilityReport: String {
        statistics.report(mode: settings.fileDragWakeMode.rawValue, local: local != nil, global: global != nil)
    }
    private func install() {
        if let local { NSEvent.removeMonitor(local); self.local = nil }
        if let global { NSEvent.removeMonitor(global); self.global = nil }
        end()
        guard running, settings.fileDragWakeMode != .disabled else { return }
        local = NSEvent.addLocalMonitorForEvents(matching: .leftMouseDown) { [weak self] event in
            MainActor.assumeIsolated { self?.begin() }
            return event
        }
        global = NSEvent.addGlobalMonitorForEvents(matching: .leftMouseDown) { [weak self] _ in
            MainActor.assumeIsolated { self?.begin() }
        }
    }
    private func end() {
        timer?.invalidate()
        timer = nil
        let wasVisible = fired
        fired = false
        if wasVisible { onEnd?() }
    }
    private func begin() {
        end()
        let source = NSWorkspace.shared.frontmostApplication
        guard !settings.smartDragExcludedProcesses.contains(where: {
            $0.caseInsensitiveCompare(source?.bundleIdentifier ?? "") == .orderedSame ||
                $0.caseInsensitiveCompare(source?.localizedName ?? "") == .orderedSame
        }) else { return }
        origin = NSEvent.mouseLocation
        previous = origin
        initialCount = board.changeCount
        started = ProcessInfo.processInfo.systemUptime
        lastMovement = started
        // Native tracking loops use common modes. There is no idle polling.
        let timer = Timer(timeInterval: 0.04, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
        self.timer = timer
        RunLoop.main.add(timer, forMode: .common)
    }
    private func poll() {
        guard NSEvent.pressedMouseButtons & 1 != 0 else { end(); return }
        let now = ProcessInfo.processInfo.systemUptime
        if now - started >= 30 {
            if !fired && initialCount != board.changeCount { statistics.timeouts += 1 }
            end()
            return
        }
        guard !fired else { return }
        let point = NSEvent.mouseLocation
        if point != previous, now > lastMovement {
            statistics.observe(velocity: hypot(point.x - previous.x, point.y - previous.y) / (now - lastMovement))
            previous = point
            lastMovement = now
        }
        guard hypot(point.x - origin.x, point.y - origin.y) >= 6, board.changeCount != initialCount else { return }
        if settings.fileDragWakeMode == .classicTopEdge {
            guard NSScreen.screens.contains(where: { $0.frame.contains(point) && point.y >= $0.frame.maxY - 8 }) else { return }
        }
        var types: [NSPasteboard.PasteboardType] = [.fileURL] + NSFilePromiseReceiver.readableDraggedTypes.map { NSPasteboard.PasteboardType($0) }
        if settings.fileDragWakeMode == .classicTopEdge { types += [.URL, .string, .png, .tiff] }
        let found = board.availableType(from: types) != nil
        let elapsed = (ProcessInfo.processInfo.systemUptime - now) * 1_000
        statistics.probe(milliseconds: elapsed)
        guard elapsed <= 60 else { statistics.timeouts += 1; end(); return }
        guard found else { statistics.rejected += 1; initialCount = board.changeCount; return }
        statistics.verified += 1
        fired = true
        onWake?(point)
    }
}
