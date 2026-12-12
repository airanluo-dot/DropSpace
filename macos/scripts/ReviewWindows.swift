// Compiled only by check-native.sh --review-windows. Inspects synthetic content
// in the review process. Never captures the desktop or a third-party window.
import AppKit
import AVFoundation
import SwiftUI
import DropSpaceCore
import DropSpacePlatform
@preconcurrency import ScreenCaptureKit

@MainActor enum ReviewWindows {
    private enum Failure: Error { case startup, window(String), intake, query, image(String), overlap, lyrics }
    private static var started = false

    static func run(_ model: WorkspaceModel) async {
        guard !started, let path = ProcessInfo.processInfo.environment["DROPSPACE_WINDOW_OUTPUT"] else { return }
        started = true
        let directory = URL(fileURLWithPath: path, isDirectory: true)
        var receipt = ""
        do {
            guard model.paths.root.lastPathComponent.hasPrefix("DropSpaceReview-"),
                  !model.ready, model.startupFailure != nil, model.store == nil, model.clipboard == nil,
                  model.island == nil, try String(contentsOf: model.paths.settings, encoding: .utf8) == "{\"incomplete\":"
            else { throw Failure.startup }
            let restored = try Data(contentsOf: model.paths.root.appendingPathComponent("restored.json"))
            try restored.write(to: model.paths.settings, options: .atomic)
            await model.start()
            guard model.ready, let island = model.island, model.settings.clipboardPaused, model.settings.language == "zh-CN",
                  model.settings.theme == .light, model.settings.islandAppearance.glassStyle == .solid,
                  model.ui("TrayOpen") != "TrayOpen", model.startupFailure == nil, model.updates != nil
            else { throw Failure.startup }
            receipt += "Incomplete settings preserved, startup recovered in the same application process\n"
            let sample = model.paths.root.appendingPathComponent("研究手记.txt")
            try "DropSpace · A local file for the window review".write(to: sample, atomically: true, encoding: .utf8)
            model.intake([sample])
            model.addText("六月的海风穿过窗台。")
            model.addText("https://example.org/archive/2026")
            model.addText("#4466CC")
            for _ in 0..<40 {
                if model.items.count >= 4 { break }
                try await Task.sleep(for: .milliseconds(150))
            }
            guard model.items.count >= 4 else { throw Failure.intake }
            func snapshot(_ name: String, _ id: String = "dropspace-island") async throws {
                try await Task.sleep(for: .milliseconds(480))
                let window: NSWindow?
                if id == "workspace" { window = model.workspaceWindow }
                else if id == "settings" {
                    window = NSApp.windows.first {
                        $0.isVisible && ($0.identifier?.rawValue == "settings" || $0.title.contains(model.ui("NavSettings.Content")))
                    }
                } else { window = NSApp.windows.first { $0.identifier?.rawValue == id } }
                guard let window, window.isVisible else { throw Failure.window(name) }
                try await save(window, to: directory.appendingPathComponent(name + ".png"))
                if id == "settings" {
                    guard let toolbar = window.toolbar, toolbar.isVisible,
                          toolbar.items.allSatisfy({ $0.image != nil && !$0.label.isEmpty }),
                          toolbar.selectedItemIdentifier?.rawValue == "settings-tab-" + model.settingsSection else {
                        throw Failure.window(name + " toolbar selection")
                    }
                    receipt += "NSToolbar \(toolbar.visibleItems?.count ?? 0)/\(toolbar.items.count) · \(model.settingsSection)\n"
                }
                receipt += "\(name) \(Int(window.frame.width))×\(Int(window.frame.height))\n"
            }
            try await snapshot("space", "workspace")
            model.workspaceWindow?.setContentSize(.init(width: 810, height: 510))
            try await snapshot("space-narrow", "workspace")
            model.workspaceWindow?.setContentSize(.init(width: 1024, height: 640))
            island.openPage(.files)
            try await snapshot("island-files")
            let choices: [NSAppearance.Name] = [.aqua, .darkAqua]
            let floating = NSApp.windows.first { $0.identifier?.rawValue == "dropspace-island" }
            guard model.workspaceWindow?.effectiveAppearance.bestMatch(from: choices) == .aqua,
                  floating?.effectiveAppearance.bestMatch(from: choices) == .darkAqua else {
                throw Failure.window("independent island material")
            }
            receipt += "Light workspace with black Island and retired light Island preference\n"
            island.showFromHotkey(query: "海风", filter: 0)
            try await snapshot("island-retrieval")
            guard let row = island.retrieval.rows.first(where: { $0.previewText.contains("海风") }) else { throw Failure.query }
            island.retrieval.select(row.id)
            island.retrieval.showPreview()
            try await snapshot("island-preview")
            island.retrieval.escape()
            var issues: [String] = []
            do { try await ReviewClipboard.run(model, snapshot: snapshot) }
            catch {
                issues.append("Clipboard \(error)")
                model.textPreview = nil
                model.search = ""
                model.navigate(to: "space")
            }
            island.openPage(.clipboard)
            try await snapshot("island-clipboard")
            island.openPage(.widgets)
            try await snapshot("island-widgets")
            island.openPage(.music)
            try await snapshot("island-music")
            island.showReleaseHistory()
            try await snapshot("island-history")
            island.dismiss()
            model.openSettings?()
            try await snapshot("preferences", "settings")
            for page in SettingsView.allPages.dropFirst() {
                model.settingsSection = page
                try await snapshot("preferences-" + page.lowercased(), "settings")
            }
            if let preferences = NSApp.windows.first(where: { $0.isVisible &&
                ($0.identifier?.rawValue == "settings" || $0.title.contains(model.ui("NavSettings.Content"))) }) {
                preferences.setContentSize(.init(width: 720, height: 560))
                guard let shortcuts = preferences.toolbar?.items.first(where: { $0.itemIdentifier.rawValue == "settings-tab-Shortcuts" }),
                      let action = shortcuts.action, NSApp.sendAction(action, to: shortcuts.target, from: shortcuts),
                      model.settingsSection == "Shortcuts" else { throw Failure.window("shortcut toolbar action") }
                try await snapshot("preferences-compact-shortcuts", "settings")
                model.settingsSection = "About"
                try await snapshot("preferences-compact-about", "settings")
                let language = model.settings.language
                model.settings.language = "de-DE"
                model.settingsSection = "Island"
                try await snapshot("preferences-compact-de", "settings")
                model.settings.language = language
                preferences.setContentSize(.init(width: 820, height: 660))
            }
            model.musicWindow.show(model)
            try await snapshot("music-window", "music-window")
            model.media.showReviewTrack()
            for _ in 0..<40 {
                if model.lyrics?.document.lines.isEmpty == false { break }
                try await Task.sleep(for: .milliseconds(140))
            }
            try await snapshot("music-playing", "music-window")
            model.musicWindow.close()
            model.navigate(to: "music")
            try await snapshot("music-page", "workspace")
            island.openPage(.music)
            try await snapshot("island-playing")
            island.collapse()
            try await Task.sleep(for: .milliseconds(300))
            try reviewSpectrum(model)
            try await snapshot("island-compact")
            do { receipt += try await reviewWings(island, directory) }
            catch {
                issues.append("Island layout \(error)")
                island.reviewExclusion = nil
                model.settings.overlayPlacements = [:]
                island.dismiss()
            }
            guard model.lyrics?.document.lines.isEmpty == false else { throw Failure.lyrics }
            let accessibility = NSWorkspace.shared
            receipt += "Reduce transparency \(accessibility.accessibilityDisplayShouldReduceTransparency), increase contrast \(accessibility.accessibilityDisplayShouldIncreaseContrast)\n"
            model.settings.islandAppearance.glassStyle = .glass
            island.openPage(.music)
            try await snapshot("island-liquid-glass")
            guard model.settings.islandAppearance.glassStyle == .glass else { throw Failure.window("Liquid Glass setting") }
            model.settings.islandAppearance.glassStyle = .ink
            try await snapshot("island-ink")
            guard model.settings.islandAppearance.glassStyle == .ink else { throw Failure.window("Ink setting") }
            let black = try Data(contentsOf: directory.appendingPathComponent("island-playing.png"))
            let glass = try Data(contentsOf: directory.appendingPathComponent("island-liquid-glass.png"))
            let ink = try Data(contentsOf: directory.appendingPathComponent("island-ink.png"))
            receipt += "Rendered Liquid Glass differs from black \(glass != black), ink differs from Liquid Glass \(ink != glass)\n"
            try await reviewMaterials(model, directory)
            model.settings.islandAppearance.glassStyle = .solid
            model.settings.islandAppearance.orientation = .vertical
            island.refresh()
            island.collapse()
            try await snapshot("island-vertical")
            island.beginPositionEdit()
            try await snapshot("island-position")
            island.cancelPosition()
            island.dismiss()
            receipt += "Music scripts compiled " + String(try model.media.compileReviewScripts()) + "\n"
            receipt += try await ReviewAgent.run(model)
            receipt = (issues.isEmpty ? "OK " : "Failed " + issues.joined(separator: ", ") + "\n") + receipt
        } catch {
            receipt += "Failed \(error)\n" + (model.error ?? "")
        }
        try? receipt.write(to: directory.appendingPathComponent("result.txt"), atomically: true, encoding: .utf8)
        model.requestQuit?()
    }

    private static func reviewSpectrum(_ model: WorkspaceModel) throws {
        guard let path = ProcessInfo.processInfo.environment["DROPSPACE_REVIEW_AUDIO"] else { throw Failure.window("audio file") }
        let audio = try AVAudioFile(forReading: URL(fileURLWithPath: path))
        let format = audio.processingFormat
        audio.framePosition = audio.length / 8
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(format.sampleRate / 2))
            else { throw Failure.window("audio buffer") }
        try audio.read(into: buffer)
        guard let samples = buffer.floatChannelData?[0] else { throw Failure.window("audio samples") }
        var analyzer = SpectrumAnalyzer(sampleRate: format.sampleRate)
        var sample = SpectrumFrame()
        // Capture the loudest actual frame in this excerpt, so several bars
        // remain distinguishable when the single frame is shown at small sizes.
        for i in 0..<Int(buffer.frameLength) {
            if let frame = analyzer.add(Double(samples[i])), frame.bands.reduce(0, +) > sample.bands.reduce(0, +) {
                sample = frame
            }
        }
        model.spectrum.showReviewSpectrum(sample)
        guard model.spectrum.hasPresentation, model.spectrum.barLevels.contains(where: { $0 > 0 }) else {
            throw Failure.window("audio meter")
        }
    }

    // Synthetic geometry on a Mac without a camera cut-out. Inspect the actual
    // AppKit child panels and hit regions, not just the model calculation.
    private static func reviewWings(_ island: IslandController, _ directory: URL) async throws -> String {
        guard let window = NSApp.windows.first(where: { $0.identifier?.rawValue == "dropspace-island" }),
              let screen = window.screen, let model = island.model else { throw Failure.window("island") }
        let frame = screen.frame
        let viewport = screen.islandViewport(compactScale: model.settings.islandAppearance.compactScale)
        var receipt = ""
        guard model.settings.islandAppearance.cameraLayout == .sideBySide else { throw Failure.window("default layout") }
        defer { model.settings.islandAppearance.cameraLayout = .sideBySide }
        @MainActor func reviewLayered(_ name: String, _ gap: IslandExclusion) async throws {
            let previous = window.frame
            guard window.childWindows?.contains(where: { $0.identifier?.rawValue == "dropspace-island-center" }) != true
                else { throw Failure.window("unexpected center") }
            model.settings.islandAppearance.cameraLayout = .layered
            island.updateLayout()
            try await Task.sleep(for: .milliseconds(240))
            guard let left = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-left" }),
                  let right = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-right" }),
                  let center = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-center" }),
                  window.ignoresMouseEvents, center.isVisible, !center.ignoresMouseEvents,
                  window.frame.height > previous.height, window.frame.width < previous.width,
                  abs(center.frame.midX - gap.reserved.midX) <= 1, center.frame.height > 0,
                  abs(center.frame.maxY - gap.expandedTop) <= 0.5, abs(center.frame.minY - window.frame.minY) <= 1,
                  left.frame.maxX <= gap.reserved.minX + 0.5, right.frame.minX >= gap.reserved.maxX - 0.5,
                  abs(left.frame.midY - window.frame.midY) <= 0.5, abs(right.frame.midY - window.frame.midY) <= 0.5
            else { throw Failure.window(name + " layered") }
            receipt += "\(name) layered A=\(left.frame) B=\(center.frame) C=\(right.frame) body=\(window.frame)\n"
            try await save(window, to: directory.appendingPathComponent(name + "-layered.png"))
        }
        if screen.islandHousing == nil {
            let measured = viewport.workArea.maxY - window.frame.maxY
            guard abs(measured - viewport.gap) <= 1, measured > 0 else { throw Failure.window("floating gap") }
            receipt += "AppKit work area \(viewport.workArea), adaptive gap \(measured), expected \(viewport.gap)\n"
        }
        let top = frame.maxY, side = frame.width / 2 - 30
        guard let housing = IslandHousing(screen: frame, topInset: 40,
            left: .init(x: frame.minX, y: top - 40, width: side, height: 40),
            right: .init(x: frame.midX + 30, y: top - 40, width: side, height: 40)) else { throw Failure.overlap }
        let card = CGRect(x: frame.midX - 174, y: top - 98, width: 379, height: 92)
        var priorWidth: CGFloat?
        for active in [false, true] {
            let gap = housing.exclusion(systemFrames: active ? [card] : [], playing: true,
                                        receivingInput: false, powerBanner: false, extra: 0)
            island.reviewExclusion = gap
            island.updateLayout()
            try await Task.sleep(for: .milliseconds(320))
            guard let left = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-left" }),
                  let right = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-right" }),
                  window.ignoresMouseEvents, !left.ignoresMouseEvents, !right.ignoresMouseEvents,
                  left.isVisible, right.isVisible else { throw Failure.window("wings") }
            let name = active ? "island-system-activity" : "island-system-rest"
            let originalLeft = left.frame, originalRight = right.frame
            island.dragPresence(true)
            guard island.directDropActive, island.wrapsCamera,
                  left.frame == originalLeft, right.frame == originalRight else { throw Failure.overlap }
            island.dragPresence(false)
            guard !island.directDropActive, island.snapshot.state == .compact else { throw Failure.overlap }
            let width = left.frame.width + right.frame.width
            let record = "\(name) left=\(left.frame) gap=\(gap.reserved) right=\(right.frame) body=\(window.frame)\n"
            print(record)
            receipt += record
            // A single-window capture of a child can include its entire window group.
            try await save(window, to: directory.appendingPathComponent(name + ".png"))
            guard abs(window.frame.maxY - housing.top) <= 1,
                  left.frame.maxX <= gap.reserved.minX + 0.5, right.frame.minX >= gap.reserved.maxX - 0.5,
                  abs((priorWidth ?? width) - width) < 1.1,
                  abs(window.frame.width - gap.reserved.width - width) < 1.1 else { throw Failure.overlap }
            priorWidth = width
            try await reviewLayered(name, gap)
            model.settings.islandAppearance.cameraLayout = .sideBySide
            island.updateLayout()
        }
        island.model?.settings.islandAppearance.glassStyle = .glass
        try await Task.sleep(for: .milliseconds(480))
        try await save(window, to: directory.appendingPathComponent("island-system-glass.png"))
        island.model?.settings.islandAppearance.glassStyle = .solid
        let key = IslandController.screenKey(screen)
        let custom = MonitorPlacement(custom: true, x: frame.width * 0.35, y: frame.height / 4)
        model.settings.overlayPlacements[key] = custom
        island.updateLayout()
        guard !island.wrapsCamera, !window.ignoresMouseEvents,
              abs(window.frame.midX - frame.minX - custom.x) <= 1,
              abs(frame.maxY - window.frame.maxY - custom.y) <= 1,
              window.childWindows?.contains(where: { $0.identifier?.rawValue == "dropspace-island-left" }) != true
            else { throw Failure.window("custom position") }
        receipt += "Custom position \(window.frame), "
        model.settings.overlayPlacements.removeValue(forKey: key)
        island.updateLayout()
        guard island.wrapsCamera, window.ignoresMouseEvents, abs(window.frame.maxY - housing.top) <= 1 else {
            throw Failure.window("restore automatic position")
        }
        receipt += "restored \(window.frame)\n"
        island.openPage(.music)
        try await Task.sleep(for: .milliseconds(320))
        guard window.frame.maxY <= card.minY + 0.5, !island.wrapsCamera, !window.ignoresMouseEvents,
              let bar = window.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-header" }),
              let left = bar.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-left" }),
              let right = bar.childWindows?.first(where: { $0.identifier?.rawValue == "dropspace-island-right" }),
              bar.isVisible, bar.ignoresMouseEvents, left.isVisible, !left.ignoresMouseEvents,
              right.isVisible, !right.ignoresMouseEvents, abs(bar.frame.maxY - housing.top) <= 1,
              left.frame.maxX <= card.minX, right.frame.minX >= card.maxX else {
            throw Failure.window("expanded activity")
        }
        receipt += "Expanded window \(window.frame) below \(card.minY), header \(bar.frame), controls \(left.frame) \(right.frame)\n"
        try await save(window, to: directory.appendingPathComponent("island-with-header.png"))
        island.showFromHotkey()
        guard island.detail == .retrieval, island.cameraHeader != nil else { throw Failure.window("header search") }
        island.returnFromDetail()
        guard island.detail == nil, island.cameraHeader != nil else { throw Failure.window("header back") }
        island.collapse()
        island.drag.onWake?(CGPoint(x: frame.midX, y: frame.midY))
        guard island.snapshot.state == .dragApproaching, bar.isVisible else { throw Failure.window("drag approach") }
        island.dragPresence(true)
        guard island.snapshot.state == .dragReady, window.frame.maxY <= card.minY + 0.5,
              left.frame.maxX <= card.minX, right.frame.minX >= card.maxX else { throw Failure.window("drag ready") }
        receipt += "Drag target \(window.frame), controls \(left.frame) \(right.frame)\n"
        try await Task.sleep(for: .milliseconds(300))
        try await save(window, to: directory.appendingPathComponent("island-drag.png"))
        island.drag.onEnd?()
        guard island.snapshot.state == .compact, !bar.isVisible else { throw Failure.window("drag cancelled") }
        model.settings.islandAppearance.orientation = .vertical
        island.updateLayout()
        guard !island.wrapsCamera, bar.isVisible, island.cameraHeader != nil, abs(window.frame.maxY - card.minY) <= 1,
              abs(window.frame.midX - card.midX) <= 1 else { throw Failure.window("vertical activity") }
        receipt += "Vertical window \(window.frame) below activity\n"
        model.settings.islandAppearance.orientation = .horizontal
        let cutout = top - 33
        let shoulder = (frame.width - 200) / 2
        guard let notch = IslandHousing(screen: frame, topInset: 33,
            left: .init(x: frame.minX, y: cutout, width: shoulder, height: 33),
            right: .init(x: frame.midX + 100, y: cutout, width: shoulder, height: 33)) else { throw Failure.overlap }
        let gap = notch.exclusion(systemFrames: [], playing: true, receivingInput: false, powerBanner: false, extra: 0)
        island.reviewExclusion = gap
        island.updateLayout()
        guard island.wrapsCamera, !bar.isVisible, left.parent === window, right.parent === window,
              abs(window.frame.maxY - top) <= 1 else { throw Failure.window("notch") }
        receipt += "Notch window \(window.frame) against display top \(top)\n"
        try await Task.sleep(for: .milliseconds(240))
        try await save(window, to: directory.appendingPathComponent("island-notch.png"))
        try await reviewCompactContent(island, model, window, gap, directory)
        try await reviewLayered("island-notch", gap)
        // Exercise the real window display link, including ordering back in
        // at zero opacity. The other layout checks explicitly reduce motion.
        let savedMotion = model.settings.overlayMotion
        defer { model.settings.overlayMotion = savedMotion }
        model.settings.overlayMotion = .full
        @MainActor func finishMotion(_ transition: String) async throws {
            guard island.motion.animating else { throw Failure.window(transition + " skipped") }
            let deadline = ContinuousClock.now + .seconds(3)
            while island.motion.animating, ContinuousClock.now < deadline {
                try await Task.sleep(for: .milliseconds(50))
            }
            guard !island.motion.animating else { throw Failure.window(transition + " stalled") }
            receipt += "AppKit display link " + transition + " " + String(describing: window.frame) + "\n"
        }
        island.openPage(.files)
        try await finishMotion("expand")
        guard bar.isVisible, abs(bar.frame.minY - window.frame.maxY) <= 1,
              window.childWindows?.contains(where: { $0.identifier?.rawValue == "dropspace-island-center" }) != true
            else { throw Failure.window("notch join") }
        try await save(window, to: directory.appendingPathComponent("island-notch-expanded.png"))
        island.collapse()
        try await finishMotion("collapse")
        guard island.wrapsCamera, !bar.isVisible, left.frame.maxX <= notch.camera.minX,
              window.childWindows?.contains(where: { $0.identifier?.rawValue == "dropspace-island-center" && $0.isVisible }) == true,
              right.frame.minX >= notch.camera.maxX else { throw Failure.overlap }
        island.dismiss()
        try await finishMotion("dismiss")
        guard !window.isVisible else { throw Failure.window("animated dismissal") }
        island.reviewExclusion = nil
        island.openPage(.music)
        try await finishMotion("reopen")
        guard window.isVisible, window.alphaValue == 1 else { throw Failure.window("animated reopen") }
        model.settings.overlayMotion = savedMotion
        island.dismiss()
        return receipt
    }

    private static func reviewCompactContent(_ island: IslandController, _ model: WorkspaceModel,
        _ window: NSWindow, _ gap: IslandExclusion, _ directory: URL) async throws {
        let language = model.settings.language, media = model.settings.islandActivity.enableMediaActivity
        let items = model.islandSpace, count = model.islandSpaceCount
        guard count > 1, !items.isEmpty else { throw Failure.intake }
        defer {
            model.settings.language = language
            model.settings.islandActivity.enableMediaActivity = media
            model.settings.islandAppearance.cameraLayout = .sideBySide
            model.islandSpace = items
            model.islandSpaceCount = count
            model.activities.clear()
            island.choosePage(.music)
            island.refresh()
        }
        var issues = [String]()
        @MainActor func inspect(_ name: String, _ expected: IslandContent) async throws {
            for layout in IslandCameraLayout.allCases {
                model.settings.islandAppearance.cameraLayout = layout
                island.refresh()
                try await Task.sleep(for: .milliseconds(200))
                let label = "compact-\(name)-\(layout.rawValue)"
                let primary = layout == .layered ? "dropspace-island-center" : "dropspace-island-right"
                if window.isVisible { try await save(window, to: directory.appendingPathComponent(label + ".png")) }
                if island.snapshot.content != expected { issues.append("\(label) expected \(expected), got \(island.snapshot.content)") }
                if !island.wrapsCamera { issues.append("\(label) detached \(island.snapshot.state)") }
                guard let b = window.childWindows?.first(where: { $0.identifier?.rawValue == primary }) else {
                    issues.append("\(label) missing \(primary)")
                    continue
                }
                if !b.isVisible || b.ignoresMouseEvents { issues.append("\(label) hidden or ignoring clicks") }
                let clear = layout == .layered ? b.frame.maxY <= gap.expandedTop + 0.5 : b.frame.minX >= gap.reserved.maxX - 0.5
                if !clear { issues.append("\(label) B=\(b.frame) reserved=\(gap.reserved)") }
                print("\(label) \(island.snapshot.content) \(island.snapshot.variant), B=\(b.frame) reserved=\(gap.reserved)")
            }
        }
        model.settings.islandActivity.enableMediaActivity = false
        try await inspect("batch", .files)
        model.islandSpace = Array(items.prefix(1))
        model.islandSpaceCount = 1
        try await inspect("item", .files)
        model.islandSpace = []
        model.islandSpaceCount = 0
        model.settings.language = "en-US"
        try await inspect("clock", .none)
        model.settings.language = language
        model.activities.showReviewActivity(.volume)
        try await inspect("volume", .volume)
        model.activities.showReviewActivity(.notification)
        try await inspect("notification", .notification)
        if !issues.isEmpty { throw Failure.window(issues.joined(separator: ", ")) }
    }

    // Show the five production materials on one synthetic background, without
    // changing the Mac's accessibility preferences or opening a capture stream.
    private static func reviewMaterials(_ model: WorkspaceModel, _ directory: URL) async throws {
        let panel = IslandPanel.make()
        panel.isReleasedWhenClosed = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.ignoresMouseEvents = true
        panel.hasShadow = false
        panel.level = .statusBar
        let view = NSHostingView(rootView: MaterialSheet(model: model))
        view.sizingOptions = []
        panel.contentView = view
        panel.setContentSize(.init(width: 600, height: 352))
        panel.center()
        panel.orderFrontRegardless()
        defer { panel.orderOut(nil); panel.close() }
        try await Task.sleep(for: .milliseconds(460))
        try await save(panel, to: directory.appendingPathComponent("island-materials.png"))
    }

    private struct MaterialSheet: View {
        let model: WorkspaceModel
        var body: some View {
            VStack(spacing: 14) {
                row(.solid, "Mac.Island.Solid")
                row(.glass, "Mac.Island.LiquidGlass")
                row(.acrylic, "IslandMaterialAcrylic")
                row(.ink, "IslandGlassBlackGradient")
                row(.invertedInk, "IslandGlassInkReversed")
            }
            .padding(28)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(LinearGradient(colors: [.indigo, .cyan, .white, .orange, .purple],
                                       startPoint: .leading, endPoint: .trailing))
        }
        private func row(_ style: IslandGlassStyle, _ name: String) -> some View {
            var sample = IslandAppearanceSettings()
            sample.glassStyle = style
            return HStack {
                Label(model.ui(name), systemImage: "music.note").font(.headline)
                Spacer()
                Image(systemName: "pause.fill")
            }
            .foregroundStyle(.white)
            .padding(.horizontal, 18)
            .frame(height: 48)
            .background {
                IslandMaterial(appearance: sample, radius: 24, opaque: false,
                               visible: false, expanded: 0, cameraGap: 120)
            }
        }
    }

    private static func save(_ window: NSWindow, to destination: URL) async throws {
        guard let view = window.contentView else { throw Failure.image(destination.lastPathComponent) }
        view.layoutSubtreeIfNeeded()
        window.displayIfNeeded()
        var image: NSBitmapImageRep?
        if let content = try? await SCShareableContent.currentProcess,
           let own = content.windows.first(where: { $0.windowID == UInt32(window.windowNumber) }) {
            let filter = SCContentFilter(desktopIndependentWindow: own)
            let options = SCStreamConfiguration()
            options.showsCursor = false
            options.ignoreShadowsSingleWindow = true
            options.includeChildWindows = true
            // ScreenCaptureKit includes the outlying child panel in the
            // captured surface. Request its native bounds to avoid scaling.
            var area = window.frame
            for child in window.childWindows ?? [] where child.isVisible && child.identifier?.rawValue == "dropspace-island-header" {
                area = area.union(child.frame)
            }
            options.width = Int(area.width * window.backingScaleFactor)
            options.height = Int(area.height * window.backingScaleFactor)
            if let frame = try? await SCScreenshotManager.captureImage(contentFilter: filter, configuration: options) {
                image = NSBitmapImageRep(cgImage: frame)
            }
        }
        if image == nil, let local = view.bitmapImageRepForCachingDisplay(in: view.bounds) {
            view.cacheDisplay(in: view.bounds, to: local)
            image = local
        }
        guard let png = image?.representation(using: .png, properties: [:]) else { throw Failure.image(destination.lastPathComponent) }
        try png.write(to: destination)
    }
}
