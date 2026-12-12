import AppKit
import DropSpaceCore
import DropSpacePlatform

extension WorkspaceModel {
    var workspaceWindow: NSWindow? {
        NSApp.windows.first { $0.isDropSpaceWorkspace }
    }
    func navigate(to section: String) {
        if section == "settings" { openSettings?(); return }
        self.section = section
        refresh()
        openMainWindow?()
    }
}

extension NSWindow {
    var isDropSpaceWorkspace: Bool {
        !(self is NSPanel) && (identifier?.rawValue == "workspace" || title == "DropSpace" && styleMask.contains(.titled))
    }
}

extension AgentCommandHandler {
    func windows(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        switch command {
        case "app.state":
            let section = model.section.hasPrefix("module:") ? model.section : model.section.capitalized
            return .object(["currentVersionText": .string(Baseline.display), "currentSection": .string(section),
                            "statusMessage": .string(model.status ?? ""), "hasUndo": .bool(model.undoReceipt != nil),
                            "isAvailable": .bool(model.ready && !model.isQuitting)])
        case "windows.show":
            model.openMainWindow?()
            return .requested
        case "windows.hide":
            guard model.workspaceWindow?.attachedSheet == nil else { throw AgentError("busy", "Finish the open dialog first.") }
            model.workspaceWindow?.orderOut(nil)
            return .requested
        case "windows.navigate":
            let section = try args.string("section", max: 40)
            guard ["Space", "Clipboard", "Pinned", "Recent", "Music", "Settings"].contains(section) else {
                throw AgentError.invalid("Unknown main section.")
            }
            if ["Space", "Clipboard", "Pinned", "Recent"].contains(section) {
                // The workspace's onChange is not called when an agent requests
                // the current page with an active cross-source search.
                model.search = ""
                model.clearFilters()
            }
            model.navigate(to: section.lowercased())
            return .done
        case "windows.exit":
            model.requestQuit?()
            return .requested
        case "activities.state":
            let activity = model.activities.agentVisible
            return .object(["title": .string(activity?.title ?? ""), "detail": .string(activity?.body ?? ""),
                            "isVolume": .bool(activity?.volume != nil), "percent": .int(activity?.volume?.percent ?? 0)])
        case "activities.dismiss":
            model.activities.clear()
            return .done
        default:
            guard let island = model.island else { throw AgentError.unavailable("Island is not ready.") }
            if command == "island.state" {
                return .object(["current": try islandState(island.snapshot), "query": .string(island.retrieval.query),
                                "filter": .int(island.retrieval.filter),
                                "selectedId": island.retrieval.selection.map(AgentJSON.uuid) ?? .null])
            }
            guard !island.editingPosition else { throw AgentError("busy", "Finish editing the island position first.") }
            switch command {
            case "island.search":
                let query = try args.optionalString("query", max: 4_096) ?? ""
                let filter = try args.int("filter", default: 0, range: 0...2)
                island.showFromHotkey(query: query, filter: filter)
                return .requested
            case "island.open":
                var page: IslandPage?
                if let name = try args.optionalString("page", max: 40) {
                    page = IslandPage.allCases.first { String(describing: $0).caseInsensitiveCompare(name) == .orderedSame }
                    guard page != nil else { throw AgentError.invalid("Unknown island page.") }
                }
                island.openPage(page)
            case "island.collapse": island.collapse()
            case "island.dismiss": island.dismiss()
            default: throw AgentError.unknown
            }
            return try islandState(island.snapshot)
        }
    }

    private func islandState(_ current: IslandExperienceSnapshot) throws -> AgentJSON {
        func name<T>(_ value: T) -> AgentJSON {
            let text = String(describing: value)
            return .string(text.prefix(1).uppercased() + text.dropFirst())
        }
        return .object(["state": name(current.state), "compactContent": name(current.content), "page": name(current.page),
                        "mediaPresent": .bool(current.mediaPresent), "nextDeadline": try .value(current.nextDeadline),
                        "revision": .int(current.revision), "variant": name(current.variant), "pendingHide": .bool(current.pendingHide)])
    }
}
