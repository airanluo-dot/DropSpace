import AppKit
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension WorkspaceModel {
    func finishedDownload(_ output: URL) async {
        await registerOutput(output, operation: "download")
        if !isQuitting { await activities.notify(title: ui("DownloadStageCompleted"), body: output.lastPathComponent) }
    }

    /// A committed result is a real user file even if the originating sheet was
    /// just dismissed. Complete its registration before returning to its owner.
    @discardableResult func registerOutput(_ url: URL, operation: String, partial: Bool = false) async -> UUID? {
        guard let recentFiles else { return nil }
        return await Task<UUID?, Never> {
            do {
                let item = try await recentFiles.registerOutput(url, operation: operation, partial: partial)
                if item == nil { self.error = ui("ActionOutputRegistrationFailed") }
                return item?.id
            } catch { self.error = ui("ActionOutputRegistrationFailed"); return nil }
        }.value
    }

    func retainRecent(_ item: DropItem) {
        Task {
            do {
                try await store?.retainRecent(item.id)
                refresh()
            } catch { self.error = error.localizedDescription }
        }
    }

    func openReference(_ item: DropItem) {
        guard item.canReference, !isQuitting else { return }
        referenceWindow.show(item, in: self)
    }

    func pinBatch(_ id: UUID) { mutateItems { try await $0.toggleBatchPin(id) } }
    func removeBatch(_ id: UUID) { mutateItems { try await $0.removeBatch(id) } }

    func pin(_ items: [DropItem], _ pinned: Bool) {
        mutateItems { try await $0.setPinned(items.map(\.id), pinned: pinned) }
    }

    func remove(_ items: [DropItem]) {
        guard !items.isEmpty else { return }
        mutateItems { store in
            let result = try await store.remove(items.map(\.id))
            self.recentFiles?.forget(items)
            return result
        }
    }

    func requestClipboardClear(_ range: ClipboardClearRange = .all) {
        Task {
            do { clearRequest = try await prepareClear(range) }
            catch { self.error = error.localizedDescription }
        }
    }

    func prepareClear(_ range: ClipboardClearRange) async throws -> ClipboardClearRequest {
        guard let store else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        return try await store.prepareClear(range)
    }

    func clearClipboard(_ request: ClipboardClearRequest) {
        mutateItems { try await $0.clearClipboard(request) }
    }

    private func mutateItems(_ change: @escaping @MainActor (ItemStore) async throws -> UndoReceipt?) {
        guard let store, !isQuitting else { return }
        Task {
            do {
                let receipt = try await change(store)
                publishMutation(receipt)
            } catch is CancellationError { }
            catch { self.error = error.localizedDescription }
        }
    }

    func publishMutation(_ receipt: UndoReceipt?) {
        if receipt?.kind != .pin { clipboard?.resetSequence() }
        undoReceipt = receipt
        scheduleUndo()
        refresh()
        referenceWindow.recheck()
    }

    func undo() {
        guard let receipt = undoReceipt else { return }
        Task {
            do { try await undoNow(receipt) }
            catch { self.error = error.localizedDescription }
        }
    }

    func undoNow(_ receipt: UndoReceipt) async throws {
        guard let store else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        try await store.undo(receipt.id)
        if undoReceipt?.id == receipt.id { publishMutation(nil) }
        else { refresh() }
        if receipt.kind == .remove { try await recentFiles?.resumeWaiting() }
    }

    func scheduleUndo() {
        undoTask?.cancel()
        guard let receipt = undoReceipt, let store else { return }
        undoTask = Task {
            do {
                try await Task.sleep(for: .seconds(max(0, receipt.expiresAt.timeIntervalSinceNow)))
                try await store.finalizeUndo()
                if undoReceipt?.id == receipt.id { undoReceipt = nil }
                if receipt.kind == .pin && receipt.pinValue == false { await applyClipboardRetention() }
                else { try await payloads.reconcile(store) }
            } catch is CancellationError { }
            catch { self.error = error.localizedDescription }
        }
    }

    func applyClipboardRetention() async {
        guard let store else { return }
        do {
            try await store.applyRetention(days: settings.retentionDays, count: settings.retentionItemCount)
            try await payloads.reconcile(store)
            refresh()
        } catch { self.error = error.localizedDescription }
    }

    func fullItem(_ item: DropItem) async throws -> DropItem {
        guard item.deferredTextLength != nil else { return item }
        guard let store else { throw DropSpaceError.unavailable(ui("ReferenceUnavailable")) }
        return try await store.expanded(item)
    }

    func fullItems(_ items: [DropItem]) async throws -> [DropItem] {
        var result = items
        for index in items.indices where items[index].deferredTextLength != nil {
            try Task.checkCancellation()
            result[index] = try await fullItem(items[index])
        }
        return result
    }

    /// Resolve off the main actor, then reconfirm the exact record. A recently
    /// created file must also pass the relay's two-sample stability check.
    func checkedContentURL(_ item: DropItem) async throws -> URL {
        guard !isQuitting else { throw CancellationError() }
        if item.recent != nil, let recentFiles { return try await recentFiles.resolve(item) }
        guard let store else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        let availability: FileAvailability
        if let name = item.payloadPath {
            availability = try await payloads.availability(name)
        } else if let reference = item.file {
            availability = try await fileReferences.check(reference, kind: item.kind)
        } else { throw DropSpaceError.unavailable(ui("ItemCannotOpen")) }
        try Task.checkCancellation()
        let result = try await store.refreshFileStatus(expected: item, availability: availability)
        try Task.checkCancellation()
        guard !isQuitting else { throw CancellationError() }
        publishFileRefresh(expected: item, current: result.current)
        guard result.accepted else { throw DropSpaceError.unavailable(ui("ReferenceUnavailable")) }
        guard availability.status == .available, let url = availability.resolvedURL else { throw availability.reason ?? .storageUnavailable }
        return url
    }

    private func publishFileRefresh(expected: DropItem, current: DropItem?) {
        guard expected != current else { return }
        func reconcile(_ values: inout [DropItem]) -> Bool {
            guard let index = values.firstIndex(where: { $0.id == expected.id && $0.revision == expected.revision }) else { return false }
            if var current {
                current.batchCount = values[index].batchCount
                values[index] = current
            } else { values.remove(at: index) }
            return true
        }
        let mainChanged = reconcile(&items)
        let spaceChanged = reconcile(&islandSpace)
        let clipboardChanged = reconcile(&islandClipboard)
        if spaceChanged || clipboardChanged { island?.retrieval.refresh(); island?.refresh() }
        if mainChanged, let statusFilter, current?.status != statusFilter { refresh() }
    }

    func replaceReference(_ item: DropItem, previewAfter: Bool = false) {
        guard item.canLocate else { return }
        presentWorkspaceForAction()
        let panel = NSOpenPanel()
        panel.canChooseDirectories = item.kind == .folder
        panel.canChooseFiles = item.kind != .folder
        panel.begin { [weak self] result in
            guard let self, result == .OK, let url = panel.url else { return }
            Task {
                do {
                    let reference = try await locate(item, url: url)
                    if previewAfter { preview(reference) }
                } catch is CancellationError { }
                catch { self.error = error.localizedDescription }
            }
        }
    }

    @discardableResult func locate(_ item: DropItem, url: URL) async throws -> DropItem {
        guard let store, item.canLocate else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        // Repairing an existing reference uses explicit intake limits, even
        // when automatic clipboard capture is turned off.
        let result = try await fileReferences.prepare([url], source: .space, settings: settings)
        try Task.checkCancellation()
        guard !isQuitting else { throw CancellationError() }
        guard let replacement = result.items.first, replacement.kind == item.kind, replacement.status == .available else {
            throw DropSpaceError.unavailable(result.failures.first ?? ui("ReferenceUnavailable"))
        }
        // Preserve edits such as Pin made while the native picker was open.
        guard var changed = try await store.card(item.id), changed.canLocate,
              let expected = item.file, changed.file?.hasSameIdentity(as: expected) == true else {
            throw DropSpaceError.unavailable(ui("ReferenceUnavailable"))
        }
        changed.file = replacement.file
        changed.title = replacement.title
        changed.status = .available
        changed.revision += 1
        changed.recent?.watchDirectory = nil
        try await store.replace(changed)
        recentFiles?.forget([item])
        status = ui("FileReferenceUpdated")
        refresh()
        referenceWindow.recheck()
        return changed
    }
}
