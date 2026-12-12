// Compiled only by check-native.sh --review-windows. Inspects synthetic content
// in the review process. Never captures the desktop or a third-party window.
import AppKit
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
            guard model.ready, let island = model.island, model.settings.clipboardPaused, model.settings.language == "zh-CN",
                  model.settings.theme == .light, model.settings.islandAppearance.glassStyle == .solid,
                  model.ui("TrayOpen") != "TrayOpen", model.paths.root.lastPathComponent.hasPrefix("DropSpaceReview-")
            else { throw Failure.startup }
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
            try await ReviewClipboard.run(model, snapshot: snapshot)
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
            try await snapshot("island-compact")
            receipt += try await reviewWings(island, directory)
            guard model.lyrics?.document.lines.isEmpty == false else { throw Failure.lyrics }
            model.settings.islandAppearance.glassStyle = .glass
            island.openPage(.music)
            try await snapshot("island-liquid-glass")
            model.settings.islandAppearance.glassStyle = .ink
            try await snapshot("island-ink")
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
            receipt = "OK " + receipt
        } catch {
            receipt += "Failed \(error)\n" + (model.error ?? "")
        }
        try? receipt.write(to: directory.appendingPathComponent("result.txt"), atomically: true, encoding: .utf8)
        model.requestQuit?()
    }

    // Synthetic geometry on a Mac without a camera cut-out. Inspect the actual
    // AppKit child panels and hit regions, not just the model calculation.
    private static func reviewWings(_ island: IslandController, _ directory: URL) async throws -> String {
        guard let window = NSApp.windows.first(where: { $0.identifier?.rawValue == "dropspace-island" }),
              let frame = window.screen?.frame else { throw Failure.window("island") }
        let top = frame.maxY, side = frame.width / 2 - 30
        guard let housing = IslandHousing(screen: frame, topInset: 40,
            left: .init(x: frame.minX, y: top - 40, width: side, height: 40),
            right: .init(x: frame.midX + 30, y: top - 40, width: side, height: 40)) else { throw Failure.overlap }
        let card = CGRect(x: frame.midX - 174, y: top - 98, width: 379, height: 92)
        var receipt = ""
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
            guard left.frame.maxX <= gap.reserved.minX + 0.5, right.frame.minX >= gap.reserved.maxX - 0.5,
                  abs((priorWidth ?? width) - width) < 1.1,
                  abs(window.frame.width - gap.reserved.width - width) < 1.1 else { throw Failure.overlap }
            priorWidth = width
        }
        island.model?.settings.islandAppearance.glassStyle = .glass
        try await Task.sleep(for: .milliseconds(480))
        try await save(window, to: directory.appendingPathComponent("island-system-glass.png"))
        island.model?.settings.islandAppearance.glassStyle = .solid
        island.reviewExclusion = nil
        island.dismiss()
        return receipt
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
            options.width = Int(window.frame.width * window.backingScaleFactor)
            options.height = Int(window.frame.height * window.backingScaleFactor)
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
