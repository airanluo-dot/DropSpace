// Included only in the explicit window review, outside the shipping app's sources.
#if DEBUG && DROPSPACE_WINDOW_REVIEW
import AppKit
import DropSpaceCore
import DropSpacePlatform

@MainActor enum ReviewClipboard {
    private enum Failure: Error { case isolation, preferences, write, capture, deduplication, preview, copy, searchFocus, searchInput, searchResults, clearSearch }

    static func run(_ model: WorkspaceModel,
                    snapshot: @MainActor (String, String) async throws -> Void) async throws {
        let environment = ProcessInfo.processInfo.environment
        let prefix = "DropSpace.Validation."
        guard let name = environment["DROPSPACE_VALIDATION_PASTEBOARD"], name.hasPrefix(prefix),
              name.dropFirst(prefix.count).count == 32, name.dropFirst(prefix.count).allSatisfy(\.isHexDigit),
              let profile = environment["DROPSPACE_DATA_DIRECTORY"],
              model.paths.root.path == profile, model.paths.root.lastPathComponent.hasPrefix("DropSpaceReview-"),
              let capture = model.clipboard, capture.pasteboardName.rawValue == name, capture.isPaused,
              model.settings.clipboardPaused, !model.settings.enableCrossDeviceClipboard,
              let store = model.store, try await store.visibleCount(source: .clipboard) == 0 else {
            throw Failure.isolation
        }

        let board = NSPasteboard(name: .init(name))
        defer {
            capture.stop()
            board.releaseGlobally()
        }
        func publish(_ value: String) throws {
            board.prepareForNewContents(with: [.currentHostOnly])
            guard board.setString(value, forType: .string) else { throw Failure.write }
        }
        func wait(for issue: Failure, until ready: () -> Bool) async throws {
            for _ in 0..<60 {
                if ready() { return }
                try await Task.sleep(for: .milliseconds(100))
            }
            switch issue {
            case .searchFocus, .searchInput, .searchResults, .clearSearch:
                let editor = model.workspaceWindow?.firstResponder as? NSTextView
                print("Search state", issue, "editor units", editor?.string.utf16.count ?? -1,
                      "query units", model.search.utf16.count, "items", model.items.count,
                      "loading", model.loadingItems, "failed", model.queryFailed)
            default: break
            }
            throw issue
        }

        model.island?.dismiss()
        model.navigate(to: "clipboard")
        let original = model.settings.recentFiles
        try await model.updateChecked {
            $0.clipboardPaused = false
            $0.recentFiles.retentionDays = 17
            $0.recentFiles.countLimit = 123
        }
        let saved = try await model.preferences.load()
        guard !saved.clipboardPaused, saved.recentFiles.retentionDays == 17,
              saved.recentFiles.countLimit == 123 else { throw Failure.preferences }
        let note = """
        旅行手记 · 海边的清晨

        沿着木栈道走到灯塔，路边的绣球花还挂着雨水。
        渔船已经回港，面包店刚打开窗。

        下午整理照片，把潮汐表和沿途的录音放在一起。
        """
        let link = "https://example.org/notes/coast"
        try publish(note)
        try await wait(for: .capture) { model.items.count == 1 && model.items.first?.text == note }
        try publish(note)
        // Give the polling service three opportunities to observe the duplicate.
        try await Task.sleep(for: .milliseconds(700))
        try publish(link)
        try await wait(for: .capture) {
            model.islandClipboard.contains(where: { $0.text == link }) && model.items.contains(where: { $0.text == link })
        }
        guard capture.recordedCount == 2, let card = model.items.first(where: { $0.text == note }) else {
            throw Failure.deduplication
        }
        model.selection = [card.id]
        try await snapshot("workspace-clipboard", "workspace")
        model.preview(card)
        try await wait(for: .preview) {
            model.textPreview?.text == note && model.workspaceWindow?.attachedSheet?.isVisible == true
        }
        // ScreenCaptureKit includes the parent in a sheet's window group.
        // Capture the whole group at the workspace's native resolution.
        try await snapshot("clipboard-preview", "workspace")
        // Copy the older note, not the most recently captured link. This would
        // create a third history entry without self-write suppression.
        try await model.copyNow([card])
        guard board.string(forType: .string) == note else { throw Failure.copy }
        model.textPreview = nil
        try await wait(for: .preview) { model.workspaceWindow?.attachedSheet == nil }
        try await Task.sleep(for: .milliseconds(700))
        guard capture.recordedCount == 2, try await store.visibleCount(source: .clipboard) == 2,
              model.islandClipboard.count == 2 else { throw Failure.deduplication }
        try await model.updateChecked {
            $0.clipboardPaused = true
            $0.recentFiles = original
        }
        let restored = try await model.preferences.load()
        guard restored.clipboardPaused, restored.recentFiles == original else { throw Failure.preferences }
        print("OK clipboard and file relay preferences saved, reloaded and restored")

        // Start outside the search field so the app's focus command must
        // complete before we insert text. No system keyboard events are sent.
        guard model.workspaceWindow?.makeFirstResponder(nil) == true else { throw Failure.searchFocus }
        model.searchFocusRequest = UUID()
        try await wait(for: .searchFocus) {
            (model.workspaceWindow?.firstResponder as? NSTextView)?.isFieldEditor == true
        }
        guard let editor = model.workspaceWindow?.firstResponder as? NSTextView else { throw Failure.searchFocus }
        editor.insertText("灯塔", replacementRange: NSRange(location: NSNotFound, length: 0))
        try await wait(for: .searchInput) { editor.string == "灯塔" && model.search == "灯塔" }
        try await wait(for: .searchResults) {
            !model.loadingItems && model.items.count == 1 && model.items.first?.id == card.id
        }
        editor.doCommand(by: #selector(NSResponder.cancelOperation(_:)))
        try await wait(for: .clearSearch) {
            editor.string.isEmpty && model.search.isEmpty && !model.loadingItems && model.items.count == 2
        }
        print("OK local search field, Chinese substring and Escape")
        model.navigate(to: "space")
        print("OK isolated named pasteboard, two records, duplicate suppression, text preview and self-copy")
    }
}
#endif
