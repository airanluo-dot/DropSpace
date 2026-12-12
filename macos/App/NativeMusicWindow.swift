import AppKit
import SwiftUI
import Observation
import DropSpaceCore
import DropSpacePlatform

/// One explicit presentation of the app's media session. Closing it only
/// releases presentation resources and never interrupts the player's transport.
@MainActor final class NativeMusicWindow: NSObject, NSWindowDelegate {
    var onVisibilityChanged: ((Bool) -> Void)?
    private(set) var isVisible = false
    private(set) var presentation = MusicWindowPresentation()
    private weak var model: WorkspaceModel?
    private var window: MusicPlayerWindow?
    private let volumeOwner = UUID()

    var isOpen: Bool { window != nil }
    var isMinimized: Bool { window?.isMiniaturized == true }

    func show(_ model: WorkspaceModel) {
        guard !model.isQuitting else { return }
        if window == nil {
            self.model = model
            presentation = MusicWindowPresentation()
            let screen = NSApp.keyWindow?.screen ?? NSScreen.main
            let area = screen?.visibleFrame.size ?? CGSize(width: 1180, height: 820)
            let rect = CGRect(x: 0, y: 0, width: min(area.width, 1180), height: min(area.height, 820))
            let player = MusicPlayerWindow(contentRect: rect,
                styleMask: [.titled, .resizable, .miniaturizable, .closable, .fullSizeContentView],
                backing: .buffered, defer: false, screen: screen)
            window = player
            player.title = model.ui("MusicWindowTitle")
            player.titlebarAppearsTransparent = true
            player.titleVisibility = .hidden
            player.appearance = NSAppearance(named: .darkAqua)
            player.collectionBehavior = [.fullScreenPrimary]
            player.backgroundColor = NSColor(srgbRed: 0.094, green: 0.098, blue: 0.118, alpha: 1)
            player.identifier = .init("music-window")
            player.isReleasedWhenClosed = false
            player.acceptsMouseMovedEvents = true
            player.presentation = presentation
            let host = NSHostingView(rootView: MusicWindowView(model: model, presentation: presentation))
            host.sizingOptions = []
            player.contentView = host
            player.delegate = self
            updateMinimumSize()
            player.center()
            player.setFrameAutosaveName("DropSpace.MusicWindow")
            let center = NotificationCenter.default
            for name in [NSApplication.didHideNotification, NSApplication.didUnhideNotification] {
                center.addObserver(self, selector: #selector(visibilityChanged), name: name, object: NSApp)
            }
            center.addObserver(self, selector: #selector(visibilityChanged),
                name: NSWindow.didChangeOcclusionStateNotification, object: player)
        }
        guard let window else { return }
        let wasVisible = isVisible
        if window.isMiniaturized { window.deminiaturize(nil) }
        NSApp.activate()
        window.makeKeyAndOrderFront(nil)
        updateVisibility()
        presentation.interact()
        // Reopening an already visible window from its widget retires a manual
        // Island presentation. A normal restore has already sent its change.
        if wasVisible, isVisible { onVisibilityChanged?(true) }
    }

    func close() { window?.close() }
    func refreshTitle() { if let model { window?.title = model.ui("MusicWindowTitle") } }
    func setLyricsVisible(_ visible: Bool) {
        presentation.lyricsVisible = visible
        presentation.interact()
    }
    private func updateMinimumSize() {
        guard let window, let area = window.screen?.visibleFrame.size ?? NSScreen.main?.visibleFrame.size else { return }
        window.minSize = NSSize(width: min(360, area.width), height: min(400, area.height))
    }
    @objc private func visibilityChanged(_ note: Notification) { updateVisibility() }
    private func updateVisibility() {
        guard let window else { return }
        let visible = window.isVisible && !window.isMiniaturized && !NSApp.isHidden
        let rendering = visible && window.occlusionState.contains(.visible)
        if presentation.active != rendering {
            presentation.activate(rendering)
            model?.activities.volume.setControl(volumeOwner, active: rendering)
            if !rendering { model?.spectrum.setMusicWindow(active: false) }
        }
        if visible != isVisible {
            isVisible = visible
            onVisibilityChanged?(visible)
        }
    }
    func windowDidChangeScreen(_ notification: Notification) { updateMinimumSize() }
    func windowDidMiniaturize(_ notification: Notification) { updateVisibility() }
    func windowDidDeminiaturize(_ notification: Notification) { updateVisibility() }
    func windowDidBecomeKey(_ notification: Notification) { updateVisibility(); presentation.interact() }
    func windowDidEndLiveResize(_ notification: Notification) { presentation.interact() }
    func windowWillClose(_ notification: Notification) {
        NotificationCenter.default.removeObserver(self)
        presentation.activate(false)
        model?.activities.volume.setControl(volumeOwner, active: false)
        model?.spectrum.setMusicWindow(active: false)
        window?.delegate = nil
        window?.contentView = nil
        window = nil
        model = nil
        if isVisible { isVisible = false; onVisibilityChanged?(false) }
    }
}

@MainActor @Observable final class MusicWindowPresentation {
    var active = false
    var lyricsVisible = true
    var portrait = false
    var idle = false
    var backgroundReady = false
    var backgroundAnimated = false
    var status: String?
    @ObservationIgnored private var lastInput = ContinuousClock.now
    @ObservationIgnored private var pendingIdle: Task<Void, Never>?
    @ObservationIgnored private var keyboardFocus = false

    func activate(_ visible: Bool) {
        active = visible
        if visible { interact() }
        else {
            pendingIdle?.cancel(); pendingIdle = nil
            idle = false; keyboardFocus = false
        }
    }

    /// One deadline for the portrait controls only. Lyric reading and focus
    /// effects have their own interaction lifetime inside MusicWindowLyrics.
    func interact(keyboard: Bool = false) {
        idle = false
        keyboardFocus = keyboard
        lastInput = .now
        guard active, portrait, lyricsVisible, pendingIdle == nil else { return }
        pendingIdle = Task { [weak self] in
            while let self, active, portrait, lyricsVisible {
                do { try await Task.sleep(until: lastInput.advanced(by: .seconds(4)), clock: .continuous) }
                catch { return }
                if lastInput.duration(to: .now) < .seconds(4) { continue }
                if NSEvent.pressedMouseButtons != 0 { lastInput = .now; continue }
                if !keyboardFocus && !NSWorkspace.shared.isVoiceOverEnabled { idle = true }
                break
            }
            self?.pendingIdle = nil
        }
    }
}

/// Scope input observation to this window. Layout changes cannot manufacture
/// activity, and no global keyboard or pointer monitor is needed.
private final class MusicPlayerWindow: NSWindow {
    weak var presentation: MusicWindowPresentation?
    private var lastPoint: NSPoint?
    override func sendEvent(_ event: NSEvent) {
        switch event.type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged:
            if event.locationInWindow != lastPoint {
                lastPoint = event.locationInWindow; presentation?.interact()
            }
        case .leftMouseDown, .rightMouseDown, .leftMouseUp, .rightMouseUp, .scrollWheel:
            presentation?.interact()
        case .keyDown:
            presentation?.interact(keyboard: true)
            let modifiers: NSEvent.ModifierFlags = [.command, .control, .option, .shift]
            if event.keyCode == 103, event.modifierFlags.intersection(modifiers).isEmpty {
                if !event.isARepeat { toggleFullScreen(nil) }
                return
            }
        default: break
        }
        super.sendEvent(event)
    }
}
