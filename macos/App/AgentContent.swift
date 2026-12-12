import AppKit
import Foundation
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension AgentCommandHandler {
    func content(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        try Task.checkCancellation()
        guard let store = model.store else { throw AgentError.unavailable("Workspace unavailable.") }
        switch command {
        case "items.undo":
            guard let receipt = model.undoReceipt else { return .object(["restored": .bool(false)]) }
            try await model.undoNow(receipt)
            return .object(["restored": .bool(true)])
        case "clipboard.status":
            return .object(["paused": .bool(model.clipboard?.isPaused ?? true),
                            "hasUndo": .bool(model.undoReceipt != nil),
                            "undoState": try model.undoReceipt.map { try .value($0) } ?? .null])
        case "clipboard.pause":
            try await setSettings { $0.clipboardPaused = args.bool("paused") }
            return .done
        case "clipboard.clear_preview", "clipboard.clear":
            let raw = try args.string("range", max: 16)
            guard let range = ClipboardClearRange.allCases.first(where: { $0.rawValue.caseInsensitiveCompare(raw) == .orderedSame }) else {
                throw AgentError.invalid("Expected LastHour, Today or All.")
            }
            let request = try await store.prepareClear(range)
            if command == "clipboard.clear_preview" { return .object(["count": .int(request.count)]) }
            guard request.count > 0 else { return .object(["removedCount": .int(0)]) }
            let warning = model.ui("ClearConfirmTitle", model.ui(request.rangeResource)) + "\n\n" +
                model.ui("ClearConfirmContent", String(request.count))
            guard try await confirm(command, warning) else { return .cancelled }
            let previous = model.undoReceipt?.id
            let receipt = try await store.clearClipboard(request)
            model.publishMutation(receipt)
            return .object(["removedCount": .int(receipt?.id == previous ? 0 : receipt?.count ?? 0)])
        case "recent.directories": return directories()
        case "recent.directory_add", "recent.directory_pause", "recent.directory_remove":
            return try await changeDirectory(command, args)
        case "recent.cleanup":
            _ = try await store.applyRecentRetention(model.settings.recentFiles)
            model.refresh()
            return .done
        case "reference.open", "reference.state", "reference.close", "reference.topmost",
             "reference.zoom", "reference.move_resize", "reference.scroll":
            return try await reference(command, args, store)
        default: throw AgentError.unknown
        }
    }

    private func directories() -> AgentJSON {
        .array(model.settings.recentFiles.directories.map { folder in
            let reason = model.recentFiles?.issues[folder.path]
            return .object(["path": .string(folder.path), "isPaused": .bool(folder.isPaused),
                            "isAvailable": .bool(!folder.isPaused && reason == nil),
                            "reason": reason.map(AgentJSON.string) ?? .null])
        })
    }

    private func changeDirectory(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        let raw = try args.string("path")
        guard raw.hasPrefix("/"), !raw.contains("\0"), let relay = model.recentFiles else {
            throw AgentError.invalid("Expected a local absolute folder path.")
        }
        let path = URL(fileURLWithPath: raw, isDirectory: true).standardizedFileURL.path
        let current = model.settings.recentFiles.directories
        if command == "recent.directory_add" {
            if let issue = await relay.validateDirectory(path) { throw AgentError.invalid(model.ui(issue)) }
            guard current.count < RecentFileSettings.directoryLimit || current.contains(where: { $0.path == path }) else {
                throw AgentError.invalid("The folder limit has been reached.")
            }
        } else if !current.contains(where: { $0.path == path }) {
            throw AgentError("not_found", "The folder is not configured.")
        }
        try await setSettings { value in
            if let index = value.recentFiles.directories.firstIndex(where: { $0.path == path }) {
                if command == "recent.directory_remove" { value.recentFiles.directories.remove(at: index) }
                else { value.recentFiles.directories[index].isPaused = args.bool("paused") }
            } else if command == "recent.directory_add" { value.recentFiles.directories.append(.init(path: path)) }
        }
        return directories()
    }

    private func reference(_ command: String, _ args: AgentArguments, _ store: ItemStore) async throws -> AgentJSON {
        let window = model.referenceWindow
        if command == "reference.close" { window.close(); return .done }
        if command == "reference.open" {
            guard let item = try await store.card(args.id()) else { throw AgentError("not_found", "The item is missing.") }
            guard item.canReference else { throw AgentError.invalid("Only images and supported text can be referenced.") }
            model.openReference(item)
            await window.waitForContent()
        } else if command != "reference.state" {
            guard window.isOpen else { throw AgentError.unavailable("No reference window is open.") }
            switch command {
            case "reference.topmost": window.topmost = args.bool("enabled")
            case "reference.zoom":
                if args.bool("fit") { window.fit() }
                else { window.setZoom(try args.double("scale", range: 0.05...8)) }
            case "reference.move_resize":
                let rect = try CGRect(x: args.int("x", range: -100_000...100_000), y: args.int("y", range: -100_000...100_000),
                                      width: args.int("width", range: 320...8192), height: args.int("height", range: 180...8192))
                window.setBounds(rect)
            case "reference.scroll":
                try window.scroll(horizontal: CGFloat(args.int("horizontal", default: 0, range: 0...100_000_000)),
                                  vertical: CGFloat(args.int("vertical", range: 0...100_000_000)))
            default: throw AgentError.unknown
            }
        }
        let bounds: AgentJSON = window.bounds.map {
            .object(["x": .double($0.origin.x), "y": .double($0.origin.y), "width": .double($0.width), "height": .double($0.height)])
        } ?? .null
        return .object(["itemId": window.itemID.map(AgentJSON.uuid) ?? .null, "isOpen": .bool(window.isOpen),
                        "hasContent": .bool(window.hasContent), "alwaysOnTop": .bool(window.isOpen && window.topmost),
                        "zoom": window.isOpen ? .double(window.zoom) : .null, "bounds": bounds])
    }
}
