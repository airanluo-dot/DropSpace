// Compiled only by check-native.sh --review-windows. Inspects synthetic content
// in the review process. Never captures the desktop or a third-party window.
import AppKit
import DropSpaceCore
import DropSpacePlatform
@preconcurrency import ScreenCaptureKit

@MainActor enum ReviewWindows {
    private enum Failure: Error { case startup, window(String), intake, query, image(String) }
    private static var started = false

    static func run(_ model: WorkspaceModel) async {
        guard !started, let path = ProcessInfo.processInfo.environment["DROPSPACE_WINDOW_OUTPUT"] else { return }
        started = true
        let directory = URL(fileURLWithPath: path, isDirectory: true)
        var receipt = ""
        do {
            guard model.ready, let island = model.island, model.settings.clipboardPaused, model.settings.language == "zh-CN",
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
            island.openPage(.files)
            try await snapshot("island-files")
            island.showFromHotkey(query: "海风", filter: 0)
            try await snapshot("island-retrieval")
            guard let row = island.retrieval.rows.first(where: { $0.previewText.contains("海风") }) else { throw Failure.query }
            island.retrieval.select(row.id)
            island.retrieval.showPreview()
            try await snapshot("island-preview")
            island.retrieval.escape()
            island.openPage(.widgets)
            try await snapshot("island-widgets")
            island.openPage(.music)
            try await snapshot("island-music")
            island.showReleaseHistory()
            try await snapshot("island-history")
            island.dismiss()
            model.openSettings?()
            try await snapshot("preferences", "settings")
            model.settingsSection = "Island"
            try await snapshot("preferences-island", "settings")
            model.musicWindow.show(model)
            try await snapshot("music-window", "music-window")
            receipt = "OK " + receipt
        } catch {
            receipt += "Failed \(error)\n" + (model.error ?? "")
        }
        try? receipt.write(to: directory.appendingPathComponent("result.txt"), atomically: true, encoding: .utf8)
        model.requestQuit?()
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
