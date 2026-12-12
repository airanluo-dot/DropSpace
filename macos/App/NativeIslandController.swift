import AppKit
import QuartzCore
import SwiftUI
import Observation
import DropSpaceCore
import DropSpacePlatform

@MainActor @Observable final class IslandController {
    enum Detail { case retrieval, history }
    weak var model: WorkspaceModel?
    private(set) var experience = IslandExperience()
    private(set) var motion = IslandMotion()
    private(set) var pages = [0.0, 0, 1, 0]
    private(set) var detail: Detail?
    private(set) var editingPosition = false
    let runtime = WidgetRuntime()
    let retrieval: IslandRetrieval
    var snapshot: IslandExperienceSnapshot { experience.current }
    var expanded: Bool { snapshot.state == .expanded }
    var page: IslandPage { snapshot.page }
    private var panel: IslandPanel?
    private(set) var glow: IslandGlow?
    private weak var previousKeyWindow: NSWindow?
    private var deadlineTask: Task<Void, Never>?
    private var rightHoldTask: Task<Void, Never>?
    private var rightOrigin: CGPoint?
    private var moveOrigin: CGRect?
    private var mouseMonitor: Any?
    private var observers: [NSObjectProtocol] = []
    let drag = SmartDragObserver()
    private var interactionScreenID: String?
    private var dragScreenID: String?
    private var positionedScreenID: String?
    private(set) var directDropActive = false
    private var editingScreenID: String?
    @ObservationIgnored private var animationLink: CADisplayLink?
    @ObservationIgnored private var lastFrame: CFTimeInterval = 0
    private(set) var compactGeometry = IslandGeometry.compact(.idle)
    private(set) var expandedGeometry = IslandGeometry.files(.expanded)
    private(set) var compactScale = 1.0
    private(set) var expandedScale = 1.0
    private(set) var isVertical = false
    private(set) var wrapsCamera = false
    private(set) var cameraHeader: IslandWingFrames?
    private let systemRegion: IslandSystemRegion
    private var exclusion: IslandExclusion?
    private var anchor = CGPoint.zero
    private var workArea = CGRect.zero
    #if DEBUG && DROPSPACE_WINDOW_REVIEW
    var reviewExclusion: IslandExclusion?
    #endif
    private var wings: IslandWings?
    private var sleeping = false
    private var displaysAsleep = false
    private var sessionInactive = false
    private var hiddenForSleep: Bool { sleeping || displaysAsleep || sessionInactive }
    private var foregroundID: pid_t?
    private var fullscreenChecked = Date.distantPast
    private var fullscreen = false

    init(model: WorkspaceModel) {
        self.model = model
        systemRegion = IslandSystemRegion(volume: model.activities.volume)
        retrieval = IslandRetrieval(model: model)
        let panel = IslandPanel.make()
        panel.title = "DropSpace Island"; panel.identifier = .init("dropspace-island")
        panel.isFloatingPanel = true; panel.hidesOnDeactivate = false; panel.backgroundColor = .clear; panel.isOpaque = false
        panel.hasShadow = true; panel.level = .floating; panel.isMovableByWindowBackground = false
        panel.isExcludedFromWindowsMenu = true
        let host = NSHostingView(rootView: IslandView(controller: self, model: model))
        host.sizingOptions = []; host.safeAreaRegions = []
        panel.contentView = host; self.panel = panel
        glow = IslandGlow(island: self, owner: panel)
        systemRegion.onChange = { [weak self] in self?.apply() }
        model.activities.onOutputChange = { [weak self] in self?.systemRegion.outputDidChange() }
        panel.onEscape = { [weak self] in self?.escape() }
        panel.onClose = { [weak self] in self?.dismiss() }
        panel.onArrow = { [weak self] x, y in self?.arrow(x: x, y: y) ?? false }
        panel.onFrame = { [weak self] time in self?.frame(at: time) }
        panel.onPageSwipe = { [weak self] step in
            guard let self, !editingPosition, expanded, detail == nil, !experience.expandedDropActive,
                  let page = IslandPage(rawValue: self.page.rawValue + step) else { return false }
            choosePage(page)
            return true
        }
        drag.onWake = { [weak self] point in
            guard let self, !editingPosition, !directDropActive else { return }
            if !expanded { selectDropScreen(point) }
            experience.beginDrag(visible: panel.isVisible, now: Date()); apply()
        }
        drag.onDisplayChange = { [weak self] point in
            guard let self, !editingPosition, !expanded else { return }
            directDropActive = false
            selectDropScreen(point)
            experience.beginDrag(visible: false, now: Date()); apply()
        }
        drag.onEnd = { [weak self] in
            guard let self else { return }
            directDropActive = false
            dragScreenID = nil
            experience.cancelDrag(now: Date()); apply()
        }
        drag.start()
        runtime.onTimerCompleted = { [weak model] name in
            Task {
                guard let model else { return }
                await model.activities.notify(title: model.ui(name), body: model.ui("Mac.Widget.TimeUp"))
            }
        }
        for name in [NSApplication.didChangeScreenParametersNotification, NSApplication.didHideNotification,
                     NSApplication.didUnhideNotification, NSApplication.didBecomeActiveNotification] {
            observe(name, center: .default)
        }
        for name in [NSWorkspace.didWakeNotification, NSWorkspace.willSleepNotification,
                     NSWorkspace.sessionDidBecomeActiveNotification, NSWorkspace.sessionDidResignActiveNotification,
                     NSWorkspace.screensDidSleepNotification, NSWorkspace.screensDidWakeNotification,
                     NSWorkspace.activeSpaceDidChangeNotification, NSWorkspace.didActivateApplicationNotification,
                     NSWorkspace.accessibilityDisplayOptionsDidChangeNotification] {
            observe(name, center: NSWorkspace.shared.notificationCenter)
        }
        mouseMonitor = NSEvent.addLocalMonitorForEvents(matching: [.rightMouseDown, .rightMouseUp, .rightMouseDragged]) { [weak self] event in
            guard let self, event.window === self.panel || self.wings?.owns(event.window) == true ||
                    self.rightOrigin != nil && event.type != .rightMouseDown else { return event }
            return self.rightPointer(event) ? nil : event
        }
        refresh()
    }
    private func observe(_ name: Notification.Name, center: NotificationCenter) {
        observers.append(center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.screenChanged(name) }
        })
    }
    private func screenChanged(_ name: Notification.Name) {
        switch name {
        case NSWorkspace.willSleepNotification: sleeping = true
        case NSWorkspace.didWakeNotification: sleeping = false
        case NSWorkspace.screensDidSleepNotification: displaysAsleep = true
        case NSWorkspace.screensDidWakeNotification: displaysAsleep = false
        case NSWorkspace.sessionDidResignActiveNotification: sessionInactive = true
        case NSWorkspace.sessionDidBecomeActiveNotification: sessionInactive = false
        case NSApplication.didBecomeActiveNotification: systemRegion.applicationActivated()
        default: break
        }
        if hiddenForSleep {
            model?.activities.bannerMirror.setDestination(nil)
            stopAnimation()
            deadlineTask?.cancel()
            wings?.hide(); panel?.orderOut(nil); systemRegion.stop()
            runtime.setVisible(false); retrieval.setActive(false)
            glow?.refresh()
            return
        }
        if name == NSApplication.didChangeScreenParametersNotification {
            model?.activities.bannerMirror.setDestination(nil)
            if let editingScreenID, !NSScreen.screens.contains(where: { Self.screenKey($0) == editingScreenID }) {
                cancelPosition()
            }
        }
        if name == NSWorkspace.activeSpaceDidChangeNotification || name == NSApplication.didChangeScreenParametersNotification {
            systemRegion.stop()
        }
        fullscreenChecked = .distantPast
        refresh()
    }
    var isPresented: Bool {
        !hiddenForSleep && snapshot.state != .hidden && snapshot.state != .dismissing
    }
    var cameraGap: CGFloat { wrapsCamera ? exclusion?.reserved.width ?? 0 : 0 }
    var cameraLayout: IslandCameraLayout { model?.settings.islandAppearance.cameraLayout ?? .sideBySide }
    var cameraDepth: CGFloat? {
        guard wrapsCamera, cameraLayout == .layered, let exclusion else { return nil }
        return exclusion.top - exclusion.expandedTop
    }
    func refresh(musicWindowActivated: Bool = false) {
        guard let model, panel != nil, !hiddenForSleep else { return }
        let now = Date(), appearance = model.settings.islandAppearance
        if drag.settings != model.settings { drag.settings = model.settings }
        let foreground = NSWorkspace.shared.frontmostApplication?.processIdentifier
        if foregroundID != foreground || now.timeIntervalSince(fullscreenChecked) > 1 {
            foregroundID = foreground; fullscreenChecked = now
            fullscreen = display.map(Self.foregroundCoversDisplay) ?? false
        }
        experience.updateSettings(appearance, priority: model.settings.islandContentPriority,
                                  fullscreenAllows: appearance.forceShowOverFullscreen || !fullscreen,
                                  musicWindowVisible: model.musicWindow.isVisible && !editingPosition,
                                  musicWindowActivated: musicWindowActivated, now: now)
        experience.updateFiles(model.islandSpaceCount, now: now)
        let media = model.media.snapshot
        experience.updateMedia(available: media.hasSession, playing: media.playing, enabled: model.settings.islandActivity.enableMediaActivity,
                               identity: media.trackID, now: now)
        model.activities.bannerMirror.setDestination(display)
        experience.activities(notificationUntil: model.activities.notification?.expiresAt, volumeUntil: model.activities.volumeActivity?.expiresAt, now: now)
        if !appearance.rightClickHoldToMove { rightHoldTask?.cancel(); rightOrigin = nil }
        apply()
    }
    func showFromHotkey(query: String? = nil, filter: Int? = nil) {
        guard !editingPosition else { return }
        rememberFocus()
        detail = .retrieval
        retrieval.open(query: query, filter: filter)
        experience.open(now: Date()); apply(); panel?.makeKey()
    }
    func preview(_ item: DropItem) {
        guard !editingPosition, expanded else { return }
        retrieval.preparePreview(item)
        detail = .retrieval
        apply()
        retrieval.showPreview()
        panel?.makeKey()
    }
    func showReleaseHistory() {
        guard !editingPosition else { return }
        rememberFocus()
        detail = .history
        experience.open(now: Date()); apply(); panel?.makeKey()
    }
    private func rememberFocus() {
        if NSApp.keyWindow !== panel { previousKeyWindow = NSApp.keyWindow }
        interactionScreenID = Self.screenID(at: NSEvent.mouseLocation)
    }
    func closeDetail() { detail = nil; apply() }
    func returnFromDetail() {
        if detail == .retrieval && retrieval.showingPreview { retrieval.closePreview() }
        else { closeDetail() }
    }
    func updateLayout() { apply() }
    func open() { openPage(nil) }
    func openPage(_ value: IslandPage?) {
        guard !editingPosition else { return }
        detail = nil
        if NSApp.keyWindow !== panel { previousKeyWindow = NSApp.keyWindow }
        experience.open(value, now: Date()); apply(); panel?.makeKey()
    }
    func collapse() { detail = nil; experience.collapse(now: Date()); apply() }
    func dismiss() {
        if editingPosition { cancelPosition(); return }
        detail = nil; experience.dismiss(now: Date()); apply()
    }
    func choosePage(_ value: IslandPage) { detail = nil; experience.select(value, now: Date()); apply() }
    func activityChanged() { refresh() }
    private func escape() {
        if editingPosition { cancelPosition() }
        else if detail == .retrieval { retrieval.escape() }
        else { dismiss() }
    }
    private func arrow(x: Int, y: Int) -> Bool {
        if editingPosition, let panel {
            let frame = panel.frame.offsetBy(dx: CGFloat(x * 10), dy: CGFloat(y * 10))
            panel.setFrame(Self.clamped(frame, to: workArea), display: true)
            return true
        }
        guard expanded, detail == nil, x != 0, let next = IslandPage(rawValue: page.rawValue + x) else { return false }
        choosePage(next)
        return true
    }
    private func selectDropScreen(_ point: CGPoint) {
        let followsDrag = drag.settings.fileDragWakeMode == .smart || drag.settings.overlayMonitor == "automatic"
        dragScreenID = followsDrag ? Self.screenID(at: point) : nil
    }
    func dragPresence(_ inside: Bool) {
        guard !editingPosition else { return }
        // A drag already on a compact target owns that surface. Turning the
        // two camera panels into one lower panel would remove it mid-drop.
        if directDropActive || (inside && snapshot.state == .compact) {
            directDropActive = inside
            return
        }
        if !inside && !drag.isTracking {
            experience.cancelDrag(now: Date())
        } else if inside && expanded && !experience.expandedDropActive {
            experience.beginDrag(visible: true, now: Date())
        }
        experience.dragReady(inside, now: Date()); apply()
    }
    func dropAccepted() {
        drag.markDropAccepted()
        directDropActive = false
        dragScreenID = nil
        experience.completeDrop(model?.islandSpaceCount ?? 0, now: Date())
        apply()
    }
    func beginPositionEdit(displayID: String? = nil) {
        guard let screen = displayID.flatMap({ id in NSScreen.screens.first { Self.screenKey($0) == id } }) ?? display,
              let panel else { return }
        editingScreenID = Self.screenKey(screen)
        let oldFrame = panel.frame
        let viewport = screen.islandViewport(compactScale: model?.settings.islandAppearance.compactScale ?? 1)
        let width = min(IslandGeometry.placementEditor.width, viewport.workArea.width)
        let height = min(IslandGeometry.placementEditor.height, viewport.workArea.height)
        let saved = model?.settings.overlayPlacements[Self.screenKey(screen)].flatMap { $0.custom ? $0 : nil }
        let useCurrent = screen.frame.intersects(oldFrame) && panel.isVisible
        let origin = viewport.anchor(below: nil)
        let center = useCurrent ? oldFrame.midX : saved.map { screen.frame.minX + $0.x } ?? origin.x
        let top = useCurrent ? oldFrame.maxY : saved.map { screen.frame.maxY - $0.y } ?? origin.y
        let frame = CGRect(x: center - width / 2, y: top - height, width: width, height: height)
        panel.setFrame(Self.clamped(frame, to: viewport.workArea), display: true)
        detail = nil; editingPosition = true; deadlineTask?.cancel(); experience.open(now: Date()); apply()
        panel.isMovableByWindowBackground = true; panel.makeKey()
    }
    func savePosition() {
        guard let screen = display, let frame = panel?.frame else { return }
        let placement = MonitorPlacement(custom: true, x: frame.midX - screen.frame.minX, y: screen.frame.maxY - frame.maxY)
        savePosition(placement, on: screen)
    }
    func savePosition(_ placement: MonitorPlacement, on screen: NSScreen) {
        guard let model else { return }
        let key = Self.screenKey(screen)
        let fromEditor = editingScreenID == key
        Task { [weak self] in
            await model.update { $0.overlayPlacements[key] = placement }.value
            guard let self, model.settings.overlayPlacements[key] == placement else { return }
            positionedScreenID = key
            if fromEditor, editingScreenID == key { cancelPosition() }
            else { refresh() }
        }
    }
    func cancelPosition() {
        editingPosition = false; editingScreenID = nil
        panel?.isMovableByWindowBackground = false; moveOrigin = nil; rightOrigin = nil
        experience.collapse(now: Date()); refresh()
    }
    func resetPosition() {
        guard let screen = panel?.screen ?? display else { return }
        let key = Self.screenKey(screen)
        model?.update { $0.overlayPlacements.removeValue(forKey: key) }
    }
    private func rightPointer(_ event: NSEvent) -> Bool {
        let header = expanded && detail == nil &&
            (wings?.owns(event.window) == true || event.locationInWindow.y >= (panel?.frame.height ?? 0) - 34)
        if event.type == .rightMouseDown, snapshot.state == .compact || header,
           model?.settings.islandAppearance.rightClickHoldToMove == true, !editingPosition {
            rightOrigin = NSEvent.mouseLocation; rightHoldTask?.cancel()
            rightHoldTask = Task { [weak self] in
                do { try await Task.sleep(for: .milliseconds(400)) } catch { return }
                guard let self, !Task.isCancelled, NSEvent.pressedMouseButtons & 2 != 0, rightOrigin != nil,
                      !editingPosition, panel?.isVisible == true,
                      snapshot.state == .compact || expanded && detail == nil else { return }
                beginPositionEdit(); moveOrigin = panel?.frame; rightOrigin = NSEvent.mouseLocation
            }
            return true
        }
        if event.type == .rightMouseUp { rightHoldTask?.cancel(); rightOrigin = nil; moveOrigin = nil; return editingPosition }
        if event.type == .rightMouseDragged, editingPosition, let origin = rightOrigin, let frame = moveOrigin {
            let point = NSEvent.mouseLocation
            panel?.setFrame(Self.clamped(frame.offsetBy(dx: point.x - origin.x, dy: point.y - origin.y), to: workArea), display: true)
            return true
        }
        return false
    }
    private static func screenID(at point: CGPoint) -> String? {
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(point) }) else { return nil }
        return screenKey(screen)
    }
    private func connectedScreen(_ id: String?) -> NSScreen? {
        guard let id else { return nil }
        return NSScreen.screens.first { Self.screenKey($0) == id }
    }
    var preferredDisplay: NSScreen? {
        let monitor = model?.settings.overlayMonitor ?? "automatic"
        if monitor == "primary" { return NSScreen.screens.first }
        if monitor != "automatic", let pinned = connectedScreen(monitor) { return pinned }
        if let id = positionedScreenID, model?.settings.overlayPlacements[id]?.custom == true,
           let target = connectedScreen(id) { return target }
        return NSScreen.screens.first { $0.islandHousing != nil } ?? NSScreen.main ?? NSScreen.screens.first
    }
    private var display: NSScreen? {
        if let editing = connectedScreen(editingScreenID) { return editing }
        if let dragging = connectedScreen(dragScreenID) { return dragging }
        if snapshot.state == .dismissing, let current = panel?.screen { return current }
        // A keyboard invocation follows the pointer only for that presentation.
        if experience.manuallyOpen, model?.settings.overlayMonitor == "automatic",
           let target = connectedScreen(interactionScreenID) { return target }
        return preferredDisplay
    }
    static func screenKey(_ screen: NSScreen) -> String {
        guard let id = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID,
              let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() else { return screen.localizedName }
        return CFUUIDCreateString(nil, uuid) as String
    }
    private static func clamped(_ rect: CGRect, to frame: CGRect) -> CGRect {
        var result = rect
        result.origin.x = min(max(frame.minX, rect.minX), max(frame.minX, frame.maxX - rect.width))
        result.origin.y = min(max(frame.minY, rect.minY), max(frame.minY, frame.maxY - rect.height))
        return result
    }
    private func apply() {
        guard let model, let panel, let screen = display, !hiddenForSleep else { return }
        model.activities.bannerMirror.setDestination(screen)
        let settings = model.settings
        let appearance = settings.islandAppearance
        if !experience.manuallyOpen { interactionScreenID = nil }
        let changingDisplay = panel.isVisible && panel.screen != nil && panel.screen != screen
        let visible = snapshot.state != .hidden && snapshot.state != .dismissing
        // A window off every display has no frame callbacks, including after sleep.
        let reduced = changingDisplay || (!visible && !panel.isVisible) || settings.overlayMotion == .reduced ||
            settings.overlayMotion == .system && NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let custom = settings.overlayPlacements[Self.screenKey(screen)].flatMap { $0.custom ? $0 : nil }
        isVertical = appearance.orientation == .vertical
        let automatic = !editingPosition && custom == nil
        let region = systemRegion.update(screen: screen, visible: visible && automatic,
                                         playing: model.media.snapshot.playing, extra: appearance.nativeIslandPadding,
                                         measure: appearance.measureNativeIsland)
        if snapshot.state != .dismissing || !automatic || exclusion?.screen != screen.frame { exclusion = region }
        #if DEBUG && DROPSPACE_WINDOW_REVIEW
        if automatic, let reviewExclusion { exclusion = reviewExclusion }
        #endif
        let viewport = screen.islandViewport(compactScale: appearance.compactScale)
        workArea = viewport.workArea
        anchor = custom.map { CGPoint(x: screen.frame.minX + $0.x, y: screen.frame.maxY - $0.y) }
            ?? viewport.anchor(below: exclusion)
        let available = viewport.contentSize(below: exclusion)
        func fit(_ value: Double, _ geometry: IslandGeometry) -> Double {
            min(value, available.width / geometry.width, available.height / geometry.height)
        }
        var compact: IslandGeometry
        switch snapshot.variant {
        case .music:
            compact = musicGeometry(model, screen: screen, availableSize: available)
        case .idle, .emptyWake:
            compact = idleGeometry(model, availableSize: available)
        case .singleFile, .multipleFiles:
            compact = .compact(snapshot.variant)
            // The file thumbnail uses the full height of a layered side column.
            // Only the text row needs space below the camera.
            if !isVertical, exclusion != nil, cameraLayout == .layered {
                compact.height = IslandGeometry.compact(.idle).height
            }
        case .activity:
            compact = .compact(snapshot.variant)
        }
        if isVertical {
            compact = .init(width: compact.height, height: compact.width, radius: compact.radius)
        }
        compactGeometry = compact
        compactScale = fit(appearance.compactScale, compact)
        switch detail {
        case .history:
            expandedGeometry = .init(width: min(920, max(320, available.width)),
                                     height: min(640, max(240, available.height)), radius: 28)
        case .retrieval where retrieval.showingPreview:
            expandedGeometry = .init(width: 760, height: 580, radius: 28)
        default:
            expandedGeometry = .files(.expanded)
        }
        expandedScale = fit(detail == .history ? 1 : appearance.expandedScale, expandedGeometry)
        var geometry: IslandGeometry
        if editingPosition { geometry = .placementEditor }
        else if snapshot.state == .expanded { geometry = expandedGeometry }
        else if snapshot.state == .compact { geometry = compact }
        else { geometry = .files(snapshot.state) }
        let scale = expanded && !editingPosition ? expandedScale : snapshot.state == .compact ? compactScale : fit(1, geometry)
        geometry.width *= scale; geometry.height *= scale; geometry.radius *= scale
        let wasWrapping = wrapsCamera
        if snapshot.state == .compact, !isVertical, let exclusion,
           let attached = exclusion.compact(compact, scale: compactScale, layout: cameraLayout) {
            geometry = attached
            geometry.width -= exclusion.reserved.width
            wrapsCamera = true
        } else if snapshot.state != .dismissing || exclusion == nil {
            wrapsCamera = false
        }
        cameraHeader = visible && !wrapsCamera ? exclusion?.header : nil
        let attached = wrapsCamera || cameraHeader != nil
        if attached && wings == nil { wings = IslandWings(controller: self, model: model) }
        if !attached { wings?.hide() }
        let level: NSWindow.Level = attached ? .statusBar : .floating
        if panel.level != level { panel.level = level }
        panel.ignoresMouseEvents = wrapsCamera || !visible
        panel.hasShadow = !wrapsCamera
        let startWidth = wasWrapping != wrapsCamera && panel.isVisible ? Double(panel.frame.width - cameraGap) : nil
        motion.target(geometry, state: snapshot.state, reduced: reduced || editingPosition, startWidth: startWidth)
        if reduced || !expanded || motion.expanded < 0.01 { pages = IslandPage.allCases.map { $0 == page ? 1 : 0 } }
        panel.collectionBehavior = appearance.forceShowOverFullscreen || experience.manuallyOpen
            ? [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary] : [.canJoinAllSpaces, .stationary]
        panel.acceptsKeyboardFocus = expanded || editingPosition
        if !panel.acceptsKeyboardFocus, panel.isKeyWindow {
            panel.resignKey()
            if NSApp.isActive, let previousKeyWindow, previousKeyWindow.isVisible { previousKeyWindow.makeKey() }
            previousKeyWindow = nil
        }
        if !experience.manuallyOpen && !editingPosition { detail = nil }
        retrieval.setActive(expanded && detail == .retrieval && !experience.expandedDropActive)
        runtime.setVisible(expanded && page == .widgets && detail == nil && settings.widgets.enabled && !editingPosition)
        if visible && !panel.isVisible { panel.orderFrontRegardless() }
        position()
        deadlineTask?.cancel()
        if !editingPosition, let deadline = snapshot.nextDeadline {
            let generation = experience.hideGeneration
            deadlineTask = Task { [weak self] in
                do { try await Task.sleep(for: .seconds(max(0, deadline.timeIntervalSinceNow))) } catch { return }
                guard let self, !Task.isCancelled else { return }
                experience.deadline(generation: generation, expected: deadline, now: Date()); apply()
            }
        }
        if motion.animating || pages[page.rawValue] < 0.999 { startAnimation(panel) }
        else { settle() }
    }
    private func startAnimation(_ panel: IslandPanel) {
        guard animationLink == nil else { return }
        // AppKit follows the panel across displays and schedules frames in
        // sync with the current display, including variable refresh rates.
        let link = panel.displayLink(target: panel, selector: #selector(IslandPanel.displayFrame(_:)))
        animationLink = link
        lastFrame = CACurrentMediaTime()
        link.add(to: .main, forMode: .common)
    }
    private func stopAnimation() {
        animationLink?.invalidate()
        animationLink = nil
    }
    private func frame(at time: CFTimeInterval) {
        let seconds = time - lastFrame
        guard seconds > 0 else { return }
        lastFrame = time
        motion.step(seconds: seconds)
        let blend = 1 - exp(-24 * min(seconds, 0.25))
        for index in pages.indices { pages[index] += ((index == page.rawValue ? 1 : 0) - pages[index]) * blend }
        if pages[page.rawValue] >= 0.999 { pages = IslandPage.allCases.map { $0 == page ? 1 : 0 } }
        position()
        if !motion.animating && pages[page.rawValue] == 1 { settle() }
    }
    private func settle() {
        stopAnimation()
        if snapshot.state == .dismissing { experience.completeDismissal(generation: experience.hideGeneration, now: Date()) }
        if snapshot.state == .hidden { panel?.orderOut(nil); wings?.hide() }
        glow?.refresh()
    }
    private func position() {
        guard let panel, !hiddenForSleep else { return }
        defer { glow?.refresh() }
        panel.alphaValue = motion.opacity
        let size = CGSize(width: motion.width, height: motion.height)
        var frame: CGRect
        if editingPosition {
            frame = Self.clamped(.init(x: panel.frame.midX - size.width / 2, y: panel.frame.maxY - size.height,
                                       width: size.width, height: size.height), to: workArea)
        } else if wrapsCamera, let exclusion {
            // Widen the gap *before* moving the sides during a change. No part
            // of a spring transition may move interactive content over macOS.
            let layout = exclusion.frames(contentWidth: size.width, height: size.height, layout: cameraLayout, scale: compactScale)
            frame = layout.body
            if panel.frame != frame { panel.setFrame(frame, display: true) }
            wings?.present(layout, owner: panel, alpha: motion.opacity * motion.compact, header: false)
            return
        } else {
            frame = Self.clamped(.init(x: anchor.x - size.width / 2, y: anchor.y - size.height,
                                       width: size.width, height: size.height), to: workArea)
        }
        if panel.frame != frame { panel.setFrame(frame, display: true) }
        if let cameraHeader {
            wings?.present(cameraHeader, owner: panel, alpha: motion.opacity, header: true)
        }
    }
    private func idleGeometry(_ model: WorkspaceModel, availableSize: CGSize) -> IslandGeometry {
        var compact = IslandGeometry.compact(.idle)
        let module = model.idleModuleLabel
        if module != nil { compact.width = 180 }
        guard !isVertical, exclusion != nil else { return compact }
        let appearance = model.settings.islandAppearance
        var width: CGFloat = 0
        switch appearance.idleContent {
        case .empty: break
        case .logo: width = 24
        case .clock:
            // The complete clock belongs to B. Measure both local day periods
            // with two-digit hours so the Island need not resize each minute.
            let font = NSFont.monospacedDigitSystemFont(ofSize: NSFont.preferredFont(forTextStyle: .headline).pointSize, weight: .semibold)
            let midnight = Calendar.current.startOfDay(for: .now)
            for hour in [10, 22] {
                let sample = model.islandClock(at: midnight.addingTimeInterval(Double(hour) * 3600))
                width = max(width, (sample as NSString).size(withAttributes: [.font: font]).width)
            }
        }
        if let module {
            let label = (module as NSString).size(withAttributes: [.font: NSFont.preferredFont(forTextStyle: .body)])
            width = min(compact.width - 28, width + (width > 0 ? 8 : 0) + label.width)
        }
        let available = availableSize.width / appearance.compactScale
        compact.width = min(available, max(compact.width, cameraLayout.width(forPrimary: ceil(width))))
        return compact
    }
    private func musicGeometry(_ model: WorkspaceModel, screen: NSScreen, availableSize: CGSize) -> IslandGeometry {
        let media = model.media.snapshot, settings = model.settings
        let showLyrics = !media.isBroadcastOnly && settings.islandActivity.showLyricsInCompact && settings.lyrics.enabled
        let document = model.lyrics?.document
        let presentation = showLyrics && document?.match?.trackIdentity == media.trackID ?
            document.map { LyricsDisplay.presentation($0, position: media.interpolatedPosition(), delay: settings.lyrics.delayMilliseconds) } : nil
        let line = presentation?.lineIndex.flatMap { document?.lines[$0] }
        let text = LyricsDisplay.compact(showLyrics ? line?.text ?? media.displayTitle : media.displayTitle)
        let secondary = LyricsDisplay.compact(showLyrics ? line.flatMap {
            LyricsDisplay.secondary($0, target: settings.lyricsTranslationTarget.rawValue,
                enabled: settings.lyrics.secondaryLyrics, showAI: settings.lyrics.showAiLyricsLabel)
        } ?? "" : "")
        let font = NSFont.systemFont(ofSize: showLyrics ? settings.lyrics.fontSize : 13), smaller = NSFont.systemFont(ofSize: settings.lyrics.fontSize * 0.875)
        let primarySize = (text as NSString).size(withAttributes: [.font: font])
        let secondarySize = (secondary as NSString).size(withAttributes: [.font: smaller])
        let width: CGFloat
        if isVertical {
            width = max(VerticalLyricRun.advance(of: text, font: font), VerticalLyricRun.advance(of: secondary, font: smaller)) + 4
        } else { width = max(primarySize.width, secondarySize.width) + 4 }
        let length = isVertical ? availableSize.height : availableSize.width
        let available = max(40, length / settings.islandAppearance.compactScale)
        let maximum = settings.lyrics.unlimitedScrollingWidth ? available : Double(settings.lyrics.scrollingMaxWidth)
        let textWidth = settings.islandActivity.compactDynamicWidth ? min(width, maximum) : 180
        let showBars = settings.islandActivity.showSpectrum && model.spectrum.hasPresentation
        let spectrumWidth: CGFloat = isVertical
            ? (settings.islandActivity.showSpectrum ? (showBars ? 32 : 11) : 0)
            : (showBars ? 51 : 13)
        let artWidth: CGFloat = settings.islandActivity.showArtwork ? (isVertical ? 34 : 36) : 0
        let naturalWidth = min(available, presentation?.interlude == true ? 40 * 476.0 / 110 :
            max(180, 28 + ceil(textWidth * screen.backingScaleFactor) / screen.backingScaleFactor + artWidth + spectrumWidth))
        let height = presentation?.interlude == true ? 40 : max(40, min(340, max(28, primarySize.height) + (secondary.isEmpty ? 0 : secondarySize.height) + 12))
        let lengthNeeded: CGFloat
        if isVertical || exclusion == nil { lengthNeeded = naturalWidth }
        else { lengthNeeded = min(available, cameraLayout.width(forPrimary: textWidth, minimumSide: 92)) }
        let cross = isVertical && showBars ? max(48, height) : height
        return .init(width: lengthNeeded, height: cross, radius: min(lengthNeeded, cross) / 2)
    }
    private static func foregroundCoversDisplay(_ screen: NSScreen) -> Bool {
        guard let application = NSWorkspace.shared.frontmostApplication, application.processIdentifier != getpid(),
              let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]],
              let primary = NSScreen.screens.first else { return false }
        let target = CGRect(x: screen.frame.minX, y: primary.frame.maxY - screen.frame.maxY, width: screen.frame.width, height: screen.frame.height)
        return windows.contains { info in
            guard (info[kCGWindowOwnerPID as String] as? Int32) == application.processIdentifier, (info[kCGWindowLayer as String] as? Int) == 0,
                  let raw = info[kCGWindowBounds as String] as? [String: Any], let frame = CGRect(dictionaryRepresentation: raw as CFDictionary) else { return false }
            return abs(frame.minX - target.minX) < 2 && abs(frame.minY - target.minY) < 2 && frame.width >= target.width - 2 && frame.height >= target.height - 2
        }
    }
    func stop() {
        deadlineTask?.cancel(); rightHoldTask?.cancel(); stopAnimation()
        retrieval.setActive(false)
        model?.activities.onOutputChange = nil
        model?.activities.bannerMirror.setDestination(nil)
        systemRegion.stop(); wings?.stop(); wings = nil
        glow?.stop(); glow = nil
        drag.stop(); runtime.stopTimers(); runtime.setVisible(false)
        panel?.contentView = nil; panel?.close(); panel = nil
        if let mouseMonitor { NSEvent.removeMonitor(mouseMonitor) }; mouseMonitor = nil
        for observer in observers {
            NotificationCenter.default.removeObserver(observer)
            NSWorkspace.shared.notificationCenter.removeObserver(observer)
        }
        observers.removeAll()
    }
}

final class IslandPanel: NSPanel {
    // Keep the field editor, menus and other AppKit controls legible on
    // black and tinted materials, independently of the workspace theme.
    static func make() -> IslandPanel {
        let panel = IslandPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.appearance = NSAppearance(named: .darkAqua)
        return panel
    }
    var onEscape: (() -> Void)?
    var onClose: (() -> Void)?
    var onArrow: ((Int, Int) -> Bool)?
    var onPageSwipe: ((Int) -> Bool)?
    var onFrame: ((CFTimeInterval) -> Void)?
    @objc func displayFrame(_ link: CADisplayLink) { onFrame?(link.targetTimestamp) }
    private var scrollDelta = CGPoint.zero
    private var acceptsPageSwipe = false
    var acceptsKeyboardFocus = false
    override var canBecomeKey: Bool { acceptsKeyboardFocus }
    override var canBecomeMain: Bool { false }
    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        // The controller clamps floating content itself. The system's default
        // constraint would always push the two camera-side panels below the bar.
        frameRect
    }
    override func cancelOperation(_ sender: Any?) { onEscape?() }
    override func performClose(_ sender: Any?) { onClose?() }
    // A single horizontal trackpad gesture changes one page. Native editors,
    // sliders, horizontal scrollers and vertical lists retain their gestures.
    override func sendEvent(_ event: NSEvent) {
        if event.type == .scrollWheel, acceptsKeyboardFocus, event.hasPreciseScrollingDeltas,
           event.momentumPhase.isEmpty, event.modifierFlags.intersection([.command, .control, .option, .shift]).isEmpty {
            if event.phase.contains(.began) {
                scrollDelta = .zero
                var view = contentView?.hitTest(event.locationInWindow)
                acceptsPageSwipe = true
                while let current = view {
                    if current is NSSlider || current is NSTextView ||
                        (current as? NSScrollView)?.hasHorizontalScroller == true {
                        acceptsPageSwipe = false
                        break
                    }
                    view = current.superview
                }
            }
            if acceptsPageSwipe {
                scrollDelta.x += event.scrollingDeltaX
                scrollDelta.y += event.scrollingDeltaY
                if abs(scrollDelta.y) > 12, abs(scrollDelta.y) > abs(scrollDelta.x) { acceptsPageSwipe = false }
                else if abs(scrollDelta.x) > 48, abs(scrollDelta.x) > 2 * abs(scrollDelta.y) {
                    acceptsPageSwipe = false
                    if onPageSwipe?(scrollDelta.x < 0 ? 1 : -1) == true { return }
                }
                if event.phase.contains(.ended) || event.phase.contains(.cancelled) { acceptsPageSwipe = false }
            }
        }
        super.sendEvent(event)
    }
    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        if event.modifierFlags.intersection(.deviceIndependentFlagsMask) == .command && event.charactersIgnoringModifiers == "w" {
            onClose?(); return true
        }
        if NSApp.mainMenu?.performKeyEquivalent(with: event) == true { return true }
        return super.performKeyEquivalent(with: event)
    }
    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 { onEscape?(); return }
        let direction: (Int, Int)? = switch event.keyCode {
        case 123: (-1, 0)
        case 124: (1, 0)
        case 125: (0, -1)
        case 126: (0, 1)
        default: nil
        }
        if let direction, onArrow?(direction.0, direction.1) == true { return }
        super.keyDown(with: event)
    }
}
