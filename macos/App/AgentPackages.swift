import AppKit
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension AgentCommandHandler {
    func packages(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        try Task.checkCancellation()
        switch command.split(separator: ".").first {
        case "downloads": return try await ordinaryDownload(command, args)
        case "dlc": return try await resourcePackage(command, args)
        case "modules": return try await officialModule(command, args)
        case "updates": return try await appUpdate(command)
        default: throw AgentError.unknown
        }
    }

    private func ordinaryDownload(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let manager = model.downloads else { throw AgentError.unavailable("Downloads are unavailable.") }
        func task(_ id: UUID) async throws -> DownloadRecord {
            guard let row = await manager.task(id) else { throw AgentError("not_found", "Download task not found.") }
            return row
        }
        if command == "downloads.list" {
            let rows = await manager.history(limit: try args.int("historyLimit", default: 100, range: 0...500))
            return .object(["recoveryError": .bool(await manager.recoveryError), "tasks": try .value(rows)])
        }
        if command == "downloads.enqueue" {
            let directory = try args.optionalString("directory") ?? downloadDirectory(model)
            guard directory.hasPrefix("/"), !directory.contains("\0"),
                  let url = try URL(string: args.string("url", max: 16384)), ["https", "http"].contains(url.scheme?.lowercased() ?? "") else {
                throw AgentError.invalid("Choose an absolute output folder and an HTTP(S) URL.")
            }
            let id = try await manager.add(source: url, directory: URL(fileURLWithPath: directory),
                                           name: args.optionalString("fileName", max: 255))
            return .object(["status": .string("queued"), "tasks": try await .value([task(id)])])
        }
        let row = try await task(args.id())
        try Task.checkCancellation()
        switch command {
        case "downloads.get": return try .value(row)
        case "downloads.pause": try await manager.pause(row.id)
        case "downloads.resume": try await manager.resume(row.id)
        case "downloads.cancel": try await manager.cancel(row.id)
        case "downloads.remove_history":
            guard [.completed, .cancelled].contains(row.phase) else { throw AgentError.unavailable("Only completed or cancelled history can be removed.") }
            try await manager.removeHistory(row.id)
            return .done
        default: throw AgentError.unknown
        }
        return try await .value(task(row.id))
    }

    private func resourcePackage(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let models = model.aiModels else { throw AgentError.unavailable("The model store is unavailable.") }
        func bytes(_ item: AIModelDescriptor) -> Int64 {
            item.fullsize + models.store.catalog.licenses(item).reduce(0) { $0 + $1.bytes }
        }
        func package(_ item: AIModelDescriptor) -> AgentJSON {
            let info = models.inventory[item.id], progress = models.progress[item.id]
            let state: String
            if models.running.contains(item.id) { state = progress?.phase.rawValue ?? "checking" }
            else if models.failures[item.id] != nil { state = "failed" }
            else if info?.installed == true { state = "installed" }
            else if info == nil { state = "checking" }
            else { state = (info?.artifactBytes ?? 0) > 0 ? "incomplete" : "notInstalled" }
            return .object([
                "package": .object(["id": .string(item.id), "name": .string(item.name), "source": .string(AIModelCatalog.releaseBase),
                                    "downloadBytes": .int(bytes(item))]),
                "state": .string(state), "installed": .bool(info?.installed == true), "enabled": .bool(info?.enabled == true),
                "installedBytes": .int(info?.artifactBytes ?? 0), "pendingCleanup": .bool(info?.pendingCleanup == true),
                "received": .int(progress?.received ?? 0), "total": .int(progress?.total ?? bytes(item))
            ])
        }
        if command == "dlc.refresh" { await models.refresh(); return .array(models.catalog.map { package($0) }) }
        if command == "dlc.list" {
            return .object(["isBusy": .bool(!models.running.isEmpty), "packages": .array(models.catalog.map { package($0) })])
        }
        let id = try args.string("id", max: 128)
        guard let item = models.catalog.first(where: { $0.id == id }) else { throw AgentError("not_found", "DLC package not found.") }
        let ui = model.ui
        switch command {
        case "dlc.download":
            let count = bytes(item), locale = Locale(identifier: ui.language)
            let size = ui("DlcSizeFormat", (Double(count) / 1e9).formatted(.number.precision(.fractionLength(2)).locale(locale)),
                          count.formatted(.number.locale(locale)))
            let details = ui("DlcDownloadConfirm", item.name, size) + "\n\n" + ui("DlcSource", AIModelCatalog.releaseBase)
            guard try await confirm(command, details) else { return .cancelled }
            try Task.checkCancellation()
            models.install(id)
            await models.waitForInstallation(id)
        case "dlc.delete":
            var details = ui("DlcDeleteConfirm", item.name)
            if model.settings.lyrics.aiModelID == id && model.settings.lyrics.aiTranslationEnabled { details += "\n\n" + ui("DlcDeleteEnabledModel") }
            guard try await confirm(command, details) else { return .cancelled }
            try Task.checkCancellation()
            await models.remove(id)
        case "dlc.cancel":
            await models.cancel(id)
            return .object(["status": .string("requested"), "id": .string(id)])
        default: throw AgentError.unknown
        }
        return package(item)
    }

    private func officialModule(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let modules = model.modules else { throw AgentError.unavailable("The official module runtime is unavailable.") }
        let runtime = modules.runtime
        try await runtime.initialize()
        func project(_ item: ModuleSnapshot) throws -> AgentJSON {
            try .object(["installation": .value(item.installation), "state": .string(item.state.rawValue),
                         "manifest": .value(item.manifest), "island": .value(item.island), "retirementOnly": .bool(item.retirementOnly)])
        }
        if command == "modules.list" || command == "modules.refresh" {
            if command == "modules.refresh" { try await modules.refreshCatalog() }
            let catalog = await runtime.availablePackages(), snapshots = await runtime.snapshots()
            return .object(["catalog": try .value(catalog), "snapshots": .array(try snapshots.map(project))])
        }
        let id = try args.string("id", max: 128)
        guard let item = await runtime.snapshots().first(where: { $0.installation.id == id }) else {
            throw AgentError("not_found", "Official module not found.")
        }
        try Task.checkCancellation()
        switch command {
        case "modules.install": try await runtime.install(id)
        case "modules.enable": try await runtime.enable(id)
        case "modules.disable": try await runtime.disable(id)
        case "modules.uninstall": try await runtime.uninstall(id)
        case "modules.retry_cleanup": try await runtime.retryCleanup(id)
        case "modules.clear_data":
            guard try await confirm(command, id + "\n\n" + model.ui("ModuleClearDataConfirm")) else { return .cancelled }
            try Task.checkCancellation()
            guard let current = await runtime.snapshots().first(where: { $0.installation.id == id }),
                  current.installation == item.installation, current.generation == item.generation else {
                throw AgentError.unavailable("The selected module changed.")
            }
            try await runtime.clearData(id)
        case "modules.settings_get": return try await .value(runtime.readSettings(id))
        case "modules.settings_set":
            try await runtime.writeSetting(id, key: args.string("key", max: 128), value: args.string("value", max: 8192))
            return try await .value(runtime.readSettings(id))
        case "modules.invoke":
            guard let input = args["input"], case .object = input else { throw AgentError.invalid("Expected an input object.") }
            let reply = try await runtime.invoke(id, action: args.string("action", max: 128), input: input, expectedGeneration: item.generation)
            return .object(["result": reply.result, "island": try .value(reply.island)])
        default: throw AgentError.unknown
        }
        guard let result = await runtime.snapshots().first(where: { $0.installation.id == id }) else { return .null }
        return try project(result)
    }

    private func appUpdate(_ command: String) async throws -> AgentJSON {
        guard let updates = model.updates else { throw AgentError.unavailable("The updater is unavailable.") }
        switch command {
        case "updates.status": break
        case "updates.check":
            guard !updates.isBusy else { throw AgentError.unavailable("An update operation is already active.") }
            updates.check(allowInstallation: false)
            await updates.waitForOperation()
        case "updates.download":
            guard updates.canDownload else { throw AgentError.unavailable("No update is available to download.") }
            updates.download(allowInstallation: false)
            await updates.waitForOperation()
        case "updates.install":
            guard updates.canInstall, let release = updates.release else { throw AgentError.unavailable("No verified update is ready.") }
            let details = release.tag + "\n\n" + model.ui("Mac.InstallRestart") + "\n\n" + model.ui("Mac.UpdateSecurity")
            guard try await confirm(command, details) else { return .cancelled }
            try Task.checkCancellation()
            guard updates.canInstall, updates.release == release else { throw AgentError.unavailable("The selected update changed.") }
            updates.install()
            await updates.waitForOperation()
        case "updates.open_location":
            guard let archive = updates.archive, FileManager.default.fileExists(atPath: archive.path) else { return .object(["opened": .bool(false)]) }
            NSWorkspace.shared.activateFileViewerSelecting([archive])
            return .object(["opened": .bool(true)])
        case "updates.release_notes":
            let opened = updates.release.map { NSWorkspace.shared.open($0.releaseURL) } ?? false
            return .object(["opened": .bool(opened)])
        default: throw AgentError.unknown
        }
        return .object(["phase": .string(updates.phase.rawValue), "candidate": try .value(updates.release),
                        "message": updates.messageKey.map { .string(model.ui($0)) } ?? .null,
                        "verified": .bool(updates.archive != nil), "canInstall": .bool(updates.canInstall),
                        "received": .int(updates.received), "total": updates.total.map { .int($0) } ?? .null])
    }
}
