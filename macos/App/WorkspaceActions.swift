import AppKit
import UniformTypeIdentifiers
import DropSpaceCore
import DropSpacePlatform

extension WorkspaceModel {
    var exportDirectory: URL { paths.exports }

    /// A panel can invoke an action while the workspace is closed or hidden.
    /// Restore the sheet host without navigating away from the current results.
    func presentWorkspaceForAction() {
        guard workspaceWindow?.isKeyWindow != true else { return }
        island?.dismiss()
        openMainWindow?()
    }

    private func reportActionFailure(_ failure: any Error) {
        guard !isQuitting, !(failure is CancellationError) else { return }
        guard let reason = failure as? FileAvailabilityReason else {
            error = failure.localizedDescription
            return
        }
        switch reason {
        case .accessDenied: error = ui("ActionAccessDenied")
        case .volumeUnavailable: error = ui("FileUnavailableRelocate")
        case .missing, .storageUnavailable, .typeChanged: error = ui("ActionSourceUnavailable")
        }
    }

    func copy(_ values: [DropItem], pathOnly: Bool = false) {
        Task {
            do {
                try await copyNow(values, pathOnly: pathOnly)
                status = ui("ItemCopied")
            } catch { reportActionFailure(error) }
        }
    }

    func copyNow(_ values: [DropItem], pathOnly: Bool = false) async throws {
        guard let clipboard, ItemSelection.supportsCopy(values) else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
        let items = try await fullItems(values)
        var urls: [URL] = []
        if items.allSatisfy({ $0.file != nil }) {
            for item in items { urls.append(try await checkedContentURL(item)) }
        } else if let first = items.first, first.payloadPath != nil {
            _ = try await checkedContentURL(first)
        }
        try Task.checkCancellation()
        guard !isQuitting else { throw CancellationError() }
        if pathOnly {
            guard urls.count == items.count else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
            try await clipboard.copy([DropItem(source: .space, kind: .text, title: "", text: urls.map(\.path).joined(separator: "\n"))])
        } else { try await clipboard.copy(items, resolvedFileURLs: urls.isEmpty ? nil : urls) }
        // The pasteboard write has already committed. A bookkeeping failure
        // must not report that Copy failed, or trigger another write.
        do { try await store?.markUsed(items.map(\.id)) }
        catch { reportActionFailure(error) }
    }

    func open(_ item: DropItem) {
        if item.canLocate { replaceReference(item); return }
        Task {
            do { try await openNow(item) }
            catch { reportActionFailure(error) }
        }
    }

    func openNow(_ item: DropItem) async throws {
        let url: URL
        if item.kind == .url {
            guard let text = try await fullItem(item).text, let link = ContentRules.actionableURL(text) else {
                throw DropSpaceError.unavailable(ui("ItemCannotOpen"))
            }
            url = link
        } else if item.text != nil || item.kind == .image {
            preview(item)
            return
        } else { url = try await checkedContentURL(item) }
        try Task.checkCancellation()
        guard NSWorkspace.shared.open(url) else { throw DropSpaceError.unavailable(ui("ItemCannotOpen")) }
        try await store?.markUsed([item.id])
    }

    func preview(_ item: DropItem) {
        previewTask?.cancel()
        if item.canLocate { replaceReference(item, previewAfter: true); return }
        presentWorkspaceForAction()
        previewTask = Task {
            do {
                if item.text != nil {
                    let full = try await fullItem(item)
                    try Task.checkCancellation()
                    textPreview = full
                } else {
                    let url = try await checkedContentURL(item)
                    let current = try await store?.card(item.id)
                    try Task.checkCancellation()
                    guard let current, !isQuitting, current.status == .available,
                          current.payloadPath == item.payloadPath,
                          current.file?.path == url.path || current.payloadPath != nil else { return }
                    previewItem = current
                    previewURL = url
                }
            } catch is CancellationError { }
            catch {
                guard !Task.isCancelled, !isQuitting else { return }
                if let latest = try? await store?.card(item.id), latest.canLocate, !Task.isCancelled {
                    replaceReference(latest, previewAfter: true)
                } else if !Task.isCancelled { reportActionFailure(error) }
            }
        }
    }

    func reveal(_ item: DropItem) {
        Task {
            do { NSWorkspace.shared.activateFileViewerSelecting([try await checkedContentURL(item)]) }
            catch { reportActionFailure(error) }
        }
    }

    func exportImage(_ item: DropItem) {
        guard item.kind == .image, item.payloadPath != nil else { error = ui("ExportOnlyClipboardImages"); return }
        presentWorkspaceForAction()
        Task {
            do {
                let source = try await checkedContentURL(item)
                let panel = NSSavePanel()
                if let type = UTType(filenameExtension: source.pathExtension) { panel.allowedContentTypes = [type] }
                panel.nameFieldStringValue = "DropSpace-" + Date().formatted(.iso8601).replacingOccurrences(of: ":", with: "-") + "." + source.pathExtension
                guard await panel.begin() == .OK, let destination = panel.url else { return }
                actionJobs.start(operation: { [self] in
                    try await actions.exportOwnedImage(item, to: destination)
                    await registerOutput(destination, operation: "exportImage")
                    return destination
                }, completed: { [weak self] outcome in
                    do { self?.lastOutput = try outcome.get() }
                    catch { self?.reportActionFailure(error) }
                })
            } catch { reportActionFailure(error) }
        }
    }

    func downloadItem(_ item: DropItem) {
        Task {
            do {
                guard let text = try await fullItem(item).text, let url = ContentRules.actionableURL(text) else {
                    throw DropSpaceError.unavailable(ui("ActionUnavailable"))
                }
                download(url)
            } catch { reportActionFailure(error) }
        }
    }

    func perform(_ action: QuickAction, _ values: [DropItem]) {
        guard !isQuitting, let first = values.first else { return }
        if QuickActionRules.registeredLocalActions.contains(action),
           !QuickActionRules.localCapabilities(values).contains(action) {
            error = ui("ActionUnavailable"); return
        }
        switch action {
        case .open: open(first)
        case .showInFolder: reveal(first)
        case .copy, .copyPath: copy(values, pathOnly: action == .copyPath)
        case .preview: preview(first)
        case .resizeImage, .convertImage:
            presentWorkspaceForAction()
            Task {
                do {
                    _ = try await checkedContentURL(first)
                    if !imageExport.begin(item: first, action: action, directory: exportDirectory) { error = ui("ActionUnavailable") }
                } catch { reportActionFailure(error) }
            }
        case .sendToDevice, .nearbyLink, .internetLink:
            presentWorkspaceForAction()
            Task {
                do {
                    let items = try await fullItems(values)
                    guard !isQuitting else { return }
                    if action == .sendToDevice, let devices { devices.send(items[0], selection: items) }
                    else if action == .nearbyLink, let shares { shares.create(items) }
                    else if action == .internetLink, let internetShares { internetShares.create(items) }
                    else { error = ui("NetworkActionSetupRequired") }
                } catch { reportActionFailure(error) }
            }
        default:
            presentWorkspaceForAction()
            actionJobs.start(operation: { [self] in
                try await exportAction(action, values, directory: exportDirectory)
            }, completed: { [weak self] result in
                guard let self, !isQuitting else { return }
                switch result {
                case .success(let value):
                    if let digest = value.digest { hashResult = digest; hashOutputURL = value.output }
                    else { lastOutput = value.output }
                case .failure(let failure): reportActionFailure(failure)
                }
            })
        }
    }

    func exportAction(_ action: QuickAction, _ values: [DropItem], directory: URL) async throws -> (output: URL, digest: String?, id: UUID?) {
        guard let first = values.first, QuickActionRules.localCapabilities(values).contains(action) else {
            throw DropSpaceError.unavailable(ui("ActionUnavailable"))
        }
        // Relay entries may still be changing, even after their row was rendered.
        for item in values where item.recent != nil { _ = try await checkedContentURL(item) }
        let output: URL
        var digest: String?
        switch action {
        case .hashSha256:
            let result = try await actions.exportHash(first, directory: directory)
            output = result.url; digest = result.digest
        case .compressZip:
            output = try await actions.zip(values, directory: directory)
        case .generateQr:
            guard let text = first.text else { throw DropSpaceError.unavailable(ui("ActionUnavailable")) }
            output = try await actions.qr(text, name: first.title, directory: directory)
        case .stripMetadata:
            let format = ImageRules.nativeOutputFormat(forPath: first.file?.path ?? first.payloadPath ?? "")
            output = try await actions.image(first, format: format, width: nil, height: nil, stripMetadata: true,
                                             outputSuffix: "clean", directory: directory)
        default: throw DropSpaceError.unavailable(ui("ActionUnavailable"))
        }
        let id = await registerOutput(output, operation: action.rawValue)
        return (output, digest, id)
    }
}
