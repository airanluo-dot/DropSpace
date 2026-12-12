// Included only in the explicit window review, outside the shipping app's sources.
#if DEBUG && DROPSPACE_WINDOW_REVIEW
import AppKit
import DropSpaceCore
import DropSpacePlatform

@MainActor enum ReviewClipboard {
    private enum Failure: Error { case isolation, write, capture, deduplication, preview, copy }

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
            throw issue
        }

        model.island?.dismiss()
        model.navigate(to: "clipboard")
        try await model.updateChecked { $0.clipboardPaused = false }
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
        guard let sheet = model.workspaceWindow?.attachedSheet else { throw Failure.preview }
        sheet.identifier = NSUserInterfaceItemIdentifier("review-clipboard-preview")
        try await snapshot("clipboard-preview", "review-clipboard-preview")
        // Copy the older note, not the most recently captured link. This would
        // create a third history entry without self-write suppression.
        try await model.copyNow([card])
        guard board.string(forType: .string) == note else { throw Failure.copy }
        model.textPreview = nil
        try await wait(for: .preview) { model.workspaceWindow?.attachedSheet == nil }
        try await Task.sleep(for: .milliseconds(700))
        guard capture.recordedCount == 2, try await store.visibleCount(source: .clipboard) == 2,
              model.islandClipboard.count == 2 else { throw Failure.deduplication }
        try await model.updateChecked { $0.clipboardPaused = true }
        model.navigate(to: "space")
        print("OK isolated named pasteboard, two records, duplicate suppression, text preview and self-copy")
    }
}
#endif
