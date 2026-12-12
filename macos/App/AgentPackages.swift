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
            let page = await manager.historyPage(limit: try args.int("historyLimit", default: 100, range: 0...500))
            return .object(["recoveryError": page.recoveryError ? .string("DownloadRecoveryWarning") : .null,
                            "tasks": .array(page.records.map { PackageProjection.download($0) })])
        }
        if command == "downloads.enqueue" {
            let directory = try args.optionalString("directory") ?? downloadDirectory(model)
            guard directory.hasPrefix("/"), !directory.contains("\0"),
                  let url = try URL(string: args.string("url", max: 16384)), ["https", "http"].contains(url.scheme?.lowercased() ?? "") else {
                throw AgentError.invalid("Choose an absolute output folder and an HTTP(S) URL.")
            }
            let id = try await manager.add(source: url, directory: URL(fileURLWithPath: directory),
                                           name: args.optionalString("fileName", max: 255))
            return .object(["status": .string("queued"), "tasks": .array([try await PackageProjection.download(task(id))])])
        }
        let row = try await task(args.id())
        try Task.checkCancellation()
        switch command {
        case "downloads.get": return PackageProjection.download(row)
        case "downloads.pause": try await manager.pause(row.id)
        case "downloads.resume": try await manager.resume(row.id)
        case "downloads.cancel": try await manager.cancel(row.id)
        case "downloads.remove_history":
            guard [.completed, .cancelled].contains(row.phase) else { throw AgentError.unavailable("Only completed or cancelled history can be removed.") }
            try await manager.removeHistory(row.id)
            return .done
        default: throw AgentError.unknown
        }
        return try await PackageProjection.download(task(row.id))
    }

    private func resourcePackage(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let models = model.aiModels else { throw AgentError.unavailable("The model store is unavailable.") }
        func bytes(_ item: AIModelDescriptor) -> Int64 {
            item.fullsize + models.store.catalog.licenses(item).reduce(0) { $0 + $1.bytes }
        }
        func package(_ item: AIModelDescriptor) -> AgentJSON {
            PackageProjection.resource(item, models: models, downloadBytes: bytes(item))
        }
        if command == "dlc.refresh" || command == "dlc.list" {
            if command == "dlc.refresh" {
                await models.refresh()
                try Task.checkCancellation()
                await model.neteaseControls.refresh()
            }
            let inventory = AgentJSON.array(models.catalog.map { package($0) } + [PackageProjection.netease(model)])
            if command == "dlc.refresh" { return inventory }
            let busy = !models.running.isEmpty || !models.removing.isEmpty || model.neteaseControls.busy
            return .object(["isBusy": .bool(busy), "packages": inventory])
        }
        let id = try args.string("id", max: 128)
        if id == PackageProjection.neteaseID { return try await neteaseComponent(command) }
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

    /// Windows distributes the player adapter. The Mac adapter ships in the
    /// app, so its only managed state is a user-approved player connection.
    private func neteaseComponent(_ command: String) async throws -> AgentJSON {
        let controls = model.neteaseControls
        switch command {
        case "dlc.download":
            guard NSWorkspace.shared.urlForApplication(withBundleIdentifier: NativeNeteaseControls.bundleID) != nil else {
                throw AgentError.unavailable(model.ui("Mac.PlayerNotInstalled"))
            }
            let options = AgentArguments(["reinstall": .bool(controls.connected)])
            let response = try await netease("music.netease_install", options, confirmation: command)
            if response == .cancelled { return .cancelled }
        case "dlc.delete":
            let details = model.ui("NeteaseEnhancementTitle") + "\n\n" + model.ui("Mac.PlayerDisconnect")
            guard try await confirm(command, details) else { return .cancelled }
            try Task.checkCancellation()
            _ = try await netease("music.netease_remove", AgentArguments([:]))
        case "dlc.cancel":
            throw AgentError.unavailable("The native NetEase connection has no file transfer to cancel.")
        default: throw AgentError.unknown
        }
        return PackageProjection.netease(model)
    }

    private func officialModule(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        guard let modules = model.modules else { throw AgentError.unavailable("The official module runtime is unavailable.") }
        let runtime = modules.runtime
        try await runtime.initialize()
        if command == "modules.list" || command == "modules.refresh" {
            if command == "modules.refresh" { try await modules.refreshCatalog() }
            let catalog = await runtime.availablePackages(), snapshots = await runtime.snapshots()
            return .object(["catalog": try PackageProjection.moduleValue(catalog),
                            "snapshots": .array(try snapshots.map { try PackageProjection.module($0) })])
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
            try await runtime.clearData(id, expected: item)
        case "modules.settings_get": return try await .value(runtime.readSettings(id))
        case "modules.settings_set":
            try await runtime.writeSetting(id, key: args.string("key", max: 128), value: args.string("value", max: 8192))
            return try await .value(runtime.readSettings(id))
        case "modules.invoke":
            guard let input = args["input"], case .object = input else { throw AgentError.invalid("Expected an input object.") }
            let reply = try await runtime.invoke(id, action: args.string("action", max: 128), input: input, expectedGeneration: item.generation)
            return .object(["result": reply.result, "island": try PackageProjection.moduleValue(reply.island)])
        default: throw AgentError.unknown
        }
        guard let result = await runtime.snapshots().first(where: { $0.installation.id == id }) else { return .null }
        return try PackageProjection.module(result)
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
        return try PackageProjection.update(updates, model: model)
    }
}

/// Keep application journals and filesystem identity fields private. Agent
/// property names and enum spellings follow the Windows web JSON contract.
private enum PackageProjection {
    static let neteaseID = "netease-music-enhancement"
    private static func title(_ value: String) -> String { value.prefix(1).uppercased() + value.dropFirst() }
    static func download(_ item: DownloadRecord) -> AgentJSON {
        let state = switch item.phase {
        case .queued: "Queued"
        case .connecting: "Resolving"
        case .downloading: "DownloadingFile"
        case .verifying: "Finalizing"
        case .paused: "Paused"
        case .completed: "Completed"
        case .failed: "Failed"
        case .cancelled: "Cancelled"
        }
        let operation = item.phase == .completed ? "Committed" : item.received > 0 ? "Transferring" : "Preparing"
        let request = AgentJSON.object([
            "taskId": .uuid(item.id), "url": .string(item.source.absoluteString),
            "outputDirectory": .string(item.destination.deletingLastPathComponent().path),
            "outputFileName": .string(item.destination.lastPathComponent)
        ])
        var fields: [String: AgentJSON] = [
            "id": .uuid(item.id), "request": request, "state": .string(state),
            "operationState": .string(operation), "stage": .string(title((item.stage ?? .queued).rawValue)),
            "runId": .int(item.runID ?? 0), "createdAt": .string(item.created.ISO8601Format()),
            "updatedAt": .string((item.updated ?? item.created).ISO8601Format()), "outputPath": .string(item.destination.path),
            "downloadedBytes": .int(item.received), "activeConnections": .int(item.activeConnections ?? 0)
        ]
        fields["totalBytes"] = item.total.map(AgentJSON.int) ?? .null
        fields["bytesPerSecond"] = .double(item.bytesPerSecond ?? 0)
        fields["errorCode"] = item.error.map(AgentJSON.string) ?? .null
        fields["cleanupPending"] = .bool(item.cleanupPending == true)
        fields["cleanupErrorCode"] = item.cleanupError.map(AgentJSON.string) ?? .null
        fields["historyRemovalPending"] = .bool(item.historyRemovalPending == true)
        return .object(fields)
    }

    @MainActor static func resource(_ item: AIModelDescriptor, models: NativeAIModels, downloadBytes: Int64) -> AgentJSON {
        let id = item.id, info = models.inventory[id], status = models.progress[id]
        let state: String
        if models.removing.contains(id) { state = "Removing" }
        else if models.cancelling.contains(id) { state = "Canceling" }
        else if models.running.contains(id) { state = "Downloading" }
        else if models.failures[id] != nil { state = "Failed" }
        else if info?.installed == true { state = "Installed" }
        else { state = info == nil ? "Checking" : "Available" }
        let purpose = id == "hy-mt2-7b-q8-plain-beta" ? "DlcLargeModelPurpose" : "DlcModelPurpose"
        let descriptor = AgentJSON.object([
            "id": .string(id), "name": .string(item.name), "source": .string(AIModelCatalog.releaseBase),
            "purposeResourceKey": .string(purpose), "downloadBytes": .int(downloadBytes), "canDownload": .bool(true)
        ])
        let inspection: AgentJSON = info.map { value in
            .object(["isInstalled": .bool(value.installed), "hasArtifacts": .bool(value.artifactBytes > 0),
                     "installedBytes": .int(value.artifactBytes), "enabled": .bool(value.enabled), "pendingCleanup": .bool(value.pendingCleanup),
                     "canDownload": .bool(!models.running.contains(id)), "unavailableReasonResourceKey": .null,
                     "canDelete": .bool(value.artifactBytes > 0 || value.pendingCleanup)])
        } ?? .null
        let transfer: AgentJSON = status.map { progress in
            let sample = progress.metrics
            return .object([
                "type": .string("File"), "downloadedBytes": .int(progress.received), "totalBytes": .int(progress.total),
                "stage": .string(title(sample?.stage.rawValue ?? progress.phase.rawValue)), "attempt": .int(sample?.attempt ?? 0),
                "activeConnections": .int(sample?.activeConnections ?? 0), "bytesPerSecond": .double(sample?.bytesPerSecond ?? 0),
                "lastByteAt": sample?.lastByteAt.map { .string($0.ISO8601Format()) } ?? .null
            ])
        } ?? .null
        let fraction = status.map { AgentJSON.double(Double($0.received) / Double(max(1, $0.total))) }
        return .object(["package": descriptor, "installation": inspection, "state": .string(state),
                        "progress": fraction ?? .null, "wasCanceled": .bool(models.cancelled.contains(id)),
                        "failedAction": models.failedActions[id].map(AgentJSON.string) ?? .null, "transfer": transfer])
    }

    @MainActor static func netease(_ model: WorkspaceModel) -> AgentJSON {
        let controls = model.neteaseControls, activity = model.settings.islandActivity
        let source = NativeNeteaseControls.bundleID
        let enabled = activity.accessibilityPlayerIDs.contains(source)
        let allowed = activity.enableMediaActivity && MediaSourcePolicy.allows(source, settings: activity)
        let reason: AgentJSON = if controls.state == .notInstalled { .string("Mac.PlayerNotInstalled") }
                                else if !allowed { .string("Mac.PlayerAccessBlocked") }
                                else { .null }
        let descriptor = AgentJSON.object([
            "id": .string(neteaseID), "name": .string(model.ui("NeteaseEnhancementTitle")),
            "purposeResourceKey": .string("Mac.PlayerConnectionHelp"), "source": .string("macOS Accessibility"),
            "downloadBytes": .int(0), "canDownload": .bool(true)
        ])
        let inspection = AgentJSON.object([
            "isInstalled": .bool(enabled), "hasArtifacts": .bool(false), "installedBytes": .int(0),
            "enabled": .bool(controls.connected), "status": .string(controls.state.rawValue),
            "version": controls.version.map(AgentJSON.string) ?? .null,
            "canDownload": .bool(reason == .null && !controls.busy), "unavailableReasonResourceKey": reason,
            "canDelete": .bool(enabled && !controls.busy)
        ])
        return .object(["package": descriptor, "installation": inspection,
                        "state": .string(controls.busy ? "Checking" : enabled ? "Installed" : "Available"),
                        "progress": .null, "wasCanceled": .bool(false), "failedAction": .null, "transfer": .null])
    }

    static func moduleValue(_ value: some Encodable) throws -> AgentJSON {
        func web(_ input: AgentJSON) -> AgentJSON {
            switch input {
            case .array(let values): return .array(values.map(web))
            case .object(let members):
                return .object(members.map { pair in
                    let key = pair.name.prefix(1).lowercased() + pair.name.dropFirst()
                    // Resource identifiers are supplied and looked up verbatim.
                    return ModuleJSONMember(key, key == "resources" ? pair.value : web(pair.value))
                })
            default: return input
            }
        }
        return try web(.value(value))
    }

    static func module(_ item: ModuleSnapshot) throws -> AgentJSON {
        let value = item.installation
        let transaction = switch value.transaction {
        case .none: "None"
        case .downloading: "Downloading"
        case .preparing: "Preparing"
        case .activating: "Activating"
        case .cleaning: "Cleaning"
        case .pendingCleanup: "PendingCleanup"
        }
        let installed = AgentJSON.object([
            "id": .string(value.id), "version": value.version.map(AgentJSON.string) ?? .null,
            "enabled": .bool(value.enabled), "dataVersion": .int(value.dataVersion), "transaction": .string(transaction),
            "previousVersion": value.previousVersion.map(AgentJSON.string) ?? .null,
            "candidateVersion": value.candidateVersion.map(AgentJSON.string) ?? .null,
            "errorCode": value.errorCode.map(AgentJSON.string) ?? .null
        ])
        return .object(["installation": installed, "runState": .string(title(item.state.rawValue)),
                        "manifest": try moduleValue(item.manifest), "island": try moduleValue(item.island),
                        "retirementOnly": .bool(item.retirementOnly)])
    }

    @MainActor static func update(_ updates: NativeUpdateService, model: WorkspaceModel) throws -> AgentJSON {
        let state = switch updates.phase {
        case .idle, .cancelled: "Idle"
        case .recovering, .checking: "Checking"
        case .available: "UpdateAvailable"
        case .downloading: "Downloading"
        case .ready: "ReadyToInstall"
        case .preparing, .installing: "Installing"
        case .current: "UpToDate"
        case .failed: "Failed"
        }
        var candidate = AgentJSON.null, download = AgentJSON.null
        if let release = updates.release {
            func asset(_ file: MacUpdateManifest.Asset) -> AgentJSON {
                .object(["name": .string(file.name), "size": .int(file.size), "downloadUri": .string(file.url.absoluteString)])
            }
            let source = AgentJSON.object([
                "tagName": .string(release.tag), "isDraft": .bool(false), "isPrerelease": .bool(release.channel == .beta),
                "htmlUri": .string(release.releaseURL.absoluteString), "assets": .array([asset(release.archive), asset(release.installer)])
            ])
            candidate = .object(["release": source, "manifest": try .value(release), "selectedAsset": asset(release.archive),
                                 "deploymentMode": .string("ApplicationBundle")])
            if let archive = updates.archive {
                download = .object(["candidate": candidate, "filePath": .string(archive.path),
                                    "size": .int(release.archive.size), "sha256": .string(release.archive.sha256)])
            }
        }
        let progress: AgentJSON
        if updates.phase == .downloading, let total = updates.total {
            progress = .object(["bytesReceived": .int(updates.received), "totalBytes": .int(total),
                                "stage": .string(title(updates.metrics.stage.rawValue)),
                                "percentage": .double(Double(updates.received) * 100 / Double(max(1, total)))])
        } else { progress = .null }
        let message = updates.messageKey.map { model.ui($0) } ?? updates.statusTitle(model.ui)
        return .object([
            "state": .string(state), "message": .string(message), "deploymentMode": .string("ApplicationBundle"),
            "lastCheckedAtUtc": model.settings.lastUpdateCheck.map { .string($0.ISO8601Format()) } ?? .null,
            "candidate": candidate, "download": download, "progress": progress, "canInstall": .bool(updates.canInstall),
            "trustedAutoInstallAvailable": .bool(false), "previousInstallIncomplete": .bool(updates.messageKey == "UpdateLastInstallIncomplete")
        ])
    }
}
