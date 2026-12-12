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
        case "items.query": return try await store.agentQuery(args)
        case "items.get": return try await store.agentItem(args.id())
        case "space.add_text", "space.add_paths":
            return try await addContent(command, args, store)
        case "items.read_text", "items.read_bytes", "items.copy", "items.copy_path", "items.open", "items.reveal",
             "items.relocate", "items.pin", "items.remove", "items.export_image", "items.preview",
             "recent.retain", "recent.remove", "recent.refresh":
            return try await storedItem(command, args, store)
        case "actions.list", "actions.execute":
            return try await contentActions(command, args, store)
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

extension AgentCommandHandler {
    private func selectedPath(_ raw: String, directory: Bool = false) throws -> URL {
        guard raw.hasPrefix("/"), !raw.contains("\0") else { throw AgentError.invalid("Expected an absolute local path.") }
        let url = URL(fileURLWithPath: raw, isDirectory: directory).standardizedFileURL
        let canonical = url.resolvingSymlinksInPath().path
        if RecentFilePolicy.isInside(canonical, root: model.paths.root.resolvingSymlinksInPath().path) {
            throw AgentError.invalid("Choose a path outside internal DropSpace storage.")
        }
        return url
    }

    private func addContent(_ command: String, _ args: AgentArguments, _ store: ItemStore) async throws -> AgentJSON {
        let configuration = model.settings
        if command == "space.add_text" {
            let text = try args.string("text", max: configuration.maxTextCharacters)
            var item = try await Task.detached(priority: .userInitiated) {
                try FileIntake.text(text, source: .space, settings: configuration)
            }.value
            item.batchID = UUID(); item.batchIndex = 0; item.batchCount = 1; item.batchAcquisition = "agent"
            try await store.insert([item])
            model.refresh()
            return try await store.agentItem(item.id)
        }
        let urls = try args.strings("paths").map { try selectedPath($0) }
        let prepared = try await model.fileReferences.prepare(urls, source: .space, settings: configuration)
        let candidates = prepared.items.filter { $0.status == .available }.map { item in
            var value = item; value.batchAcquisition = "agent"; return value
        }
        let result = try await store.insertFileCandidates(candidates)
        if model.undoReceipt != nil { model.publishMutation(try await store.pendingUndo()) }
        else { model.refresh() }
        return .object(["accepted": .int(result.items.count), "rejected": .int(urls.count - result.items.count)])
    }

    private func storedItem(_ command: String, _ args: AgentArguments, _ store: ItemStore) async throws -> AgentJSON {
        let id = try args.id()
        guard let item = try await store.card(id) else { throw AgentError("not_found", "The content record does not exist.") }
        switch command {
        case "items.pin":
            let pinned = args.bool("pinned")
            let receipt = try await store.setPinned([id], pinned: pinned)
            model.publishMutation(receipt)
            return .object(["pinned": .bool(pinned), "changed": .bool(item.isPinned != pinned), "undoAvailable": .bool(receipt != nil)])
        case "items.remove", "recent.remove":
            if command == "recent.remove", item.source != .recent { throw AgentError.invalid("Use items.remove for retained content.") }
            let receipt = try await store.remove([id])
            model.recentFiles?.forget([item])
            model.publishMutation(receipt)
            return .object(["status": .string("completed"), "undoAvailable": .bool(receipt != nil)])
        case "recent.retain":
            try await store.retainRecent(id)
            model.refresh()
            return try await store.agentItem(id)
        case "recent.refresh":
            guard item.file != nil else { throw AgentError.invalid("Expected a file reference.") }
            do { _ = try await model.checkedContentURL(item) }
            catch is FileAvailabilityReason { }
            return try await store.agentItem(id)
        case "items.relocate":
            let url = try selectedPath(args.string("path"), directory: item.kind == .folder)
            try await model.locate(item, url: url)
            return try await store.agentItem(id)
        case "items.copy", "items.copy_path":
            if command == "items.copy_path", item.file == nil { throw AgentError.invalid("Expected a file reference.") }
            try await model.copyNow([item], pathOnly: command == "items.copy_path")
            return .done
        case "items.open":
            guard item.canOpen else { throw AgentError.unavailable(model.ui("ItemCannotOpen")) }
            try await model.openNow(item)
            return .object(["opened": .bool(true)])
        case "items.reveal":
            guard item.file != nil else { throw AgentError.invalid("Expected a file reference.") }
            NSWorkspace.shared.activateFileViewerSelecting([try await model.checkedContentURL(item)])
            return .requested
        case "items.export_image":
            guard item.kind == .image, item.payloadPath != nil else { throw AgentError.invalid("Expected a stored image.") }
            let destination = try selectedPath(args.string("path"))
            _ = try await model.checkedContentURL(item)
            let replacing = FileManager.default.fileExists(atPath: destination.path)
            if replacing, try await !confirm("items.export_image.overwrite", destination.path) { return .cancelled }
            try await model.actions.exportOwnedImage(item, to: destination, replaceExisting: replacing)
            await model.registerOutput(destination, operation: "exportImage")
            return .done
        case "items.read_text", "items.read_bytes":
            if item.text != nil {
                guard item.status == .available else { throw AgentError.unavailable("Text unavailable.") }
                return try await store.agentInlinePage(item, args, asBytes: command == "items.read_bytes")
            }
            guard command == "items.read_bytes" else { throw AgentError.invalid("The object has no inline text.") }
            let url = try await model.checkedContentURL(item)
            let page = try await AgentStoredContent.shared.bytes(item, at: url, args: args)
            guard let current = try await store.card(id), current.file?.path == item.file?.path,
                  current.payloadPath == item.payloadPath else { throw AgentError("content_changed", "The item changed while reading.") }
            return page
        case "items.preview":
            let full = try await model.fullItem(item)
            let url = full.text == nil ? try await model.checkedContentURL(full) : nil
            return try await AgentStoredContent.shared.preview(full, at: url, args: args)
        default: throw AgentError.unknown
        }
    }

    private func contentActions(_ command: String, _ args: AgentArguments, _ store: ItemStore) async throws -> AgentJSON {
        let descriptors: [(QuickAction, String, String, Int)] = [
            (.hashSha256, "Hash", "General", 40), (.resizeImage, "ResizeImage", "Transform", 20),
            (.convertImage, "Photo2", "Transform", 21), (.stripMetadata, "ProtectiveCover", "Transform", 22),
            (.compressZip, "ZipFolder", "Transform", 30), (.generateQr, "QrCode", "Share", 20)
        ]
        if command == "actions.list" {
            guard let item = try await store.card(args.id()) else { throw AgentError("not_found", "No such item.") }
            let available = QuickActionRules.localCapabilities([item])
            return .array(descriptors.map { action, icon, group, order in
                let descriptor: AgentJSON = .object([
                    "id": .string(action.rawValue.prefix(1).uppercased() + action.rawValue.dropFirst()),
                    "labelResourceKey": .string(action.labelResource), "icon": .string(icon),
                    "group": .string(group), "order": .int(order), "isDestructive": .bool(false),
                    "requiresSingleItem": .bool(action != .compressZip)
                ])
                return .object(["descriptor": descriptor, "isAvailable": .bool(available.contains(action)),
                                "reason": available.contains(action) ? .null : .string("ActionUnavailable")])
            })
        }
        let name = try args.string("action", max: 64).lowercased()
        if ["sendtodevice", "createnearbylink", "createsecureinternetlink", "nearbylink", "internetlink"].contains(name) {
            throw AgentError("use_dedicated_command", "Use devices or shares commands for transfers.")
        }
        guard let action = QuickActionRules.registeredLocalActions.first(where: { $0.rawValue.lowercased() == name }) else {
            throw AgentError.invalid("Expected a registered built-in action.")
        }
        guard args["ids"] == nil || args["id"] == nil else { throw AgentError.invalid("Supply id or ids, not both.") }
        let ids = try args["ids"] == nil ? [args.id()] : args.ids("ids")
        var seen: Set<UUID> = [], items: [DropItem] = []
        for id in ids where seen.insert(id).inserted {
            guard let item = try await store.card(id) else { throw AgentError("not_found", "No such item.") }
            items.append(item)
        }
        guard let first = items.first, QuickActionRules.localCapabilities(items).contains(action) else {
            throw AgentError.unavailable(model.ui("ActionUnavailable"))
        }
        let directory = try args.optionalString("destinationDirectory").map { try selectedPath($0, directory: true) } ?? model.exportDirectory
        let output: URL
        let registered: UUID?
        var digest: String?
        if action == .resizeImage || action == .convertImage {
            let source = try await model.checkedContentURL(first)
            let width = try args["width"] == nil ? nil : args.int("width", range: 1...ImageRules.maximumDimension)
            let height = try args["height"] == nil ? nil : args.int("height", range: 1...ImageRules.maximumDimension)
            let format = try args.optionalString("outputFormat", max: 32)?.lowercased()
            guard (width == nil) == (height == nil), action != .resizeImage || width != nil,
                  action != .convertImage || format != nil else { throw AgentError.invalid("Missing image parameters.") }
            let type = format == "jpg" ? "jpeg" : format ?? ImageRules.nativeOutputFormat(forPath: source.path)
            output = try await model.actions.image(first, format: type, width: width, height: height, stripMetadata: true,
                                                   keepAspectRatio: args.bool("keepAspectRatio", default: true),
                                                   outputSuffix: action == .resizeImage ? "resized" : "converted", directory: directory)
            registered = await model.registerOutput(output, operation: action.rawValue)
        } else {
            let result = try await model.exportAction(action, items, directory: directory)
            output = result.output; registered = result.id; digest = result.digest
        }
        let outputIDs = registered.map { [AgentJSON.uuid($0)] } ?? []
        return .object(["succeeded": .bool(true), "isPartial": .bool(false), "outputPaths": .array([.string(output.path)]),
                        "outputItemIds": .array(outputIDs), "resultText": digest.map(AgentJSON.string) ?? .null,
                        "messageResourceKey": .string(registered == nil ? "ActionOutputRegistrationFailed" : "ActionCompleted")])
    }
}
