import AppKit
import Foundation
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable public final class ClipboardCapture {
    public nonisolated static var imageTypes: [NSPasteboard.PasteboardType] {
        [.png, .init("public.jpeg"), .init("public.heic"), .init("com.compuserve.gif"),
         .init("org.webmproject.webp"), .tiff]
    }

    private let store: ItemStore
    private let payloads: PayloadStore
    private let board: NSPasteboard
    #if DEBUG
    public var pasteboardName: NSPasteboard.Name { board.name }
    #endif
    private let references: FileReferenceService
    private let ownsReferences: Bool
    private let commitGate = DownloadPermitPool(limit: 1)
    private let imageReads = ClipboardImageReadLifetime()
    private var disposed = false
    @ObservationIgnored private var timer: Timer?
    @ObservationIgnored private var retention: Task<Void, Never>?
    public private(set) var accessDenied = false
    public private(set) var recordedCount = 0
    private var task: Task<Void,Never>?
    private var generation = 0
    private var observed = -1
    private var persistedFingerprint: String?
    private var lastObservedFingerprint: String?
    private var selfAuthoredCount: Int?
    private var settings = AppSettings()
    public var onChange: (() -> Void)?
    public var onCaptured: ((DropItem) -> Void)?
    public var isPaused: Bool { settings.clipboardPaused || !settings.privacyChoicesCompleted || disposed }
    public var onError: ((String) -> Void)?
    public private(set) var missedObservations = 0
    public init(store: ItemStore, payloads: PayloadStore, pasteboard: NSPasteboard = .general, references: FileReferenceService? = nil) {
        self.store = store; self.payloads = payloads; board = pasteboard
        self.references = references ?? FileReferenceService(); ownsReferences = references == nil
    }
    public func configure(_ value: AppSettings) async throws {
        let permit = try await commitGate.acquire()
        guard !disposed else { await commitGate.release(permit); throw CancellationError() }
        // A lazy pasteboard provider can finish after the user has switched
        // off that kind of capture. Retire only reads affected by the change.
        if value.clipboardPaused || !value.privacyChoicesCompleted {
            stop()
        } else if settings.captureImages != value.captureImages || settings.captureFiles != value.captureFiles ||
                    settings.captureFolders != value.captureFolders || settings.maxImageBytes != value.maxImageBytes ||
                    settings.maxImagePixels != value.maxImagePixels || settings.maxTextCharacters != value.maxTextCharacters ||
                    settings.maxClipboardFileItems != value.maxClipboardFileItems ||
                    settings.maxClipboardFileBytes != value.maxClipboardFileBytes ||
                    settings.maxClipboardFileTotalBytes != value.maxClipboardFileTotalBytes {
            generation += 1
            task?.cancel()
            resetSequence()
        }
        settings = value
        await commitGate.release(permit)
        if retention == nil {
            retention = Task { [weak self] in
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(300)) } catch { return }
                    await self?.expireHistory()
                }
            }
        }
        guard !isPaused, timer == nil else { return }
        accessDenied = board.accessBehavior == .alwaysDeny
        guard !accessDenied else { return }
        observed = board.changeCount
        timer = Timer.scheduledTimer(withTimeInterval: 0.2,repeats: true) { [weak self] _ in Task { @MainActor in self?.poll() } }
    }
    public func retryAccess() async throws { try await configure(settings) }

    private func expireHistory() async {
        do {
            let removed = try await store.applyRetention(days: settings.retentionDays, count: settings.retentionItemCount)
            if !removed.isEmpty { onChange?() }
            try await payloads.reconcile(store)
        } catch is CancellationError { }
        catch { onError?(error.localizedDescription) }
    }

    public func resetSequence() {
        persistedFingerprint = nil; lastObservedFingerprint = nil
    }

    public func stop() {
        generation += 1; timer?.invalidate(); timer = nil; task?.cancel()
        persistedFingerprint = nil; lastObservedFingerprint = nil
    }
    public func stopAndDrain() async {
        disposed = true; let pending = task; stop()
        retention?.cancel(); await retention?.value; retention = nil
        if ownsReferences, !(await references.shutdown()) { onError?("File metadata native IO is still retiring") }
        await pending?.value
        if let permit = try? await commitGate.acquire() { await commitGate.release(permit) }
        await imageReads.drain()
    }
    private func poll() {
        let pasteboard = board
        let count = pasteboard.changeCount
        guard count != observed, task == nil else { return }
        if observed >= 0 && count > observed + 1 { missedObservations += count - observed - 1 }
        observed = count
        if count == selfAuthoredCount { selfAuthoredCount = nil; lastObservedFingerprint = nil; return }
        guard pasteboard.accessBehavior != .alwaysDeny else { accessDenied = true; stop(); return }
        let settings = settings; let run = generation
        task = Task { [weak self] in
            guard let self else { return }
            defer { task = nil }
            var createdPayload: String?
            do {
                let name = board.name
                let snapshot = try await Task.detached(priority: .utility) { try Self.read(name: name, count: count,settings: settings) }.value
                try Task.checkCancellation()
                guard generation == run else { return }
                guard let snapshot else { lastObservedFingerprint = nil; return }
                let duplicate = lastObservedFingerprint == snapshot.fingerprint && persistedFingerprint == snapshot.fingerprint
                lastObservedFingerprint = snapshot.fingerprint
                if duplicate { return }
                persistedFingerprint = nil
                let items: [DropItem]
                switch snapshot.content {
                case .text(let item): items = [item]
                case .files(let urls):
                    let result = try await references.prepare(urls,source: .clipboard,settings: settings)
                    if !result.failures.isEmpty { onError?(result.failures.joined(separator: "\n")) }
                    items = result.items
                case .image(let data, let info):
                    let path = try await payloads.write(data, extension: info.suffix); createdPayload = path
                    var image = DropItem(source: .clipboard, kind: .image, title: Localizer(settings.language)("ItemKindImage"),
                                         payloadPath: path, fingerprint: snapshot.fingerprint)
                    image.image = ImageDetails(width: info.width, height: info.height, bytes: Int64(data.count))
                    items = [image]
                }
                try Task.checkCancellation()
                guard generation == run else { throw CancellationError() }
                if !items.isEmpty {
                    let permit = try await commitGate.acquire()
                    do {
                        try Task.checkCancellation()
                        guard generation == run, !isPaused else { throw CancellationError() }
                        try await store.insert(items); createdPayload = nil
                        persistedFingerprint = snapshot.fingerprint; recordedCount += items.count; onChange?()
                        for item in items { onCaptured?(item) }
                        await commitGate.release(permit)
                    } catch { await commitGate.release(permit); throw error }
                }
            } catch is CancellationError { }
            catch { if generation == run { onError?(error.localizedDescription) } }
            if let createdPayload { try? await payloads.remove(createdPayload) }
        }
    }
    private struct Snapshot: Sendable {
        enum Content: Sendable { case text(DropItem), files([URL]), image(Data,ClipboardImageInfo) }
        let fingerprint: String; let content: Content
    }
    nonisolated private static func read(name: NSPasteboard.Name, count: Int, settings: AppSettings) throws -> Snapshot? {
        let board = NSPasteboard(name: name)
        guard board.changeCount == count else { return nil }
        // Respect password managers and ephemeral local-only transfers before
        // requesting any potentially lazy data from the pasteboard provider.
        let privateTypes = ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType",
                            "org.nspasteboard.AutoGeneratedType", "com.agilebits.onepassword"]
        let types = board.types ?? []
        if types.contains(where: { privateTypes.contains($0.rawValue) }) { return nil }
        if !settings.captureFiles, types.contains(.fileURL) { return nil }
        let result: Snapshot?
        if settings.captureFiles, let urls = board.readObjects(forClasses: [NSURL.self],options: [.urlReadingFileURLsOnly: true]) as? [URL], !urls.isEmpty {
            guard urls.count <= settings.maxClipboardFileItems else { throw DropSpaceError.limit("Clipboard file count exceeds limit") }
            result = Snapshot(fingerprint: Digests.sha256(Data(("files\0" + urls.map(\.path).joined(separator: "\0")).utf8)),content: .files(urls))
        } else if let type = board.availableType(from: imageTypes) {
            guard settings.captureImages, let bytes = board.data(forType: type) else { return nil }
            let info = try FileIntake.imageInfo(bytes, settings: settings)
            result = Snapshot(fingerprint: Digests.sha256(bytes), content: .image(bytes, info))
        } else if let text = board.string(forType: .string), !text.isEmpty {
            let item = try FileIntake.text(text, source: .clipboard, settings: settings)
            guard let fingerprint = item.fingerprint else { return nil }
            result = Snapshot(fingerprint: fingerprint, content: .text(item))
        } else { result = nil }
        return board.changeCount == count ? result : nil
    }
    /// Imported events update history/UI but never become locally originated events.
    /// Pause and commit share a gate through the best-effort OS clipboard mutation.
    @discardableResult public func importRemote(_ envelope: ClipboardEnvelope) async throws -> DropItem {
        try ClipboardEnvelopePolicy.validate(envelope)
        return try await importValidatedRemote(envelope)
    }
    @discardableResult func importValidatedRemote(_ envelope: ClipboardEnvelope) async throws -> DropItem {
        let permit = try await commitGate.acquire()
        do {
            try Task.checkCancellation()
            guard !isPaused else { throw ClipboardReceiveError.paused }
            let item: DropItem
            var image: (Data, ClipboardImageInfo)?
            if envelope.isTextLike, let text = envelope.text {
                // The baseline applies the wire 2 MiB limit here, not the local capture character limit.
                let normalized = try ContentRules.normalizedBody(text)
                item = DropItem(source: .clipboard, kind: ItemPolicy.classify(normalized), title: ContentRules.title(normalized), text: normalized, fingerprint: Digests.sha256(Data(normalized.utf8)))
                try await store.insert([item])
            } else if let bytes = envelope.imageBytes {
                let config = settings
                guard bytes.count <= config.maxImageBytes else { throw DropSpaceError.limit("Image encoded byte budget exceeded") }
                let info = try await imageReads.run { try FileIntake.imageInfo(bytes, settings: config) }
                try Task.checkCancellation()
                guard !disposed else { throw CancellationError() }
                let name = try await payloads.write(bytes, extension: info.suffix)
                var value = DropItem(source: .clipboard, kind: .image, title: Localizer(config.language)("ItemKindImage"),
                                     payloadPath: name, fingerprint: envelope.sha256.lowercased())
                value.image = ImageDetails(width: info.width, height: info.height, bytes: Int64(bytes.count))
                item = value
                do { try Task.checkCancellation(); try await store.insert([item]) }
                catch { try? await payloads.remove(name); throw error }
                image = (bytes, info)
            } else { throw DropSpaceError.invalid("Clipboard payload") }
            // No throws after durable commit: a clipboard failure must not turn the
            // same successfully stored envelope into a retryable duplicate import.
            recordedCount += 1
            onChange?()
            if !disposed {
                board.clearContents()
                let written: Bool
                if let (bytes, info) = image { written = board.setData(bytes, forType: .init(info.typeIdentifier)) }
                else { written = board.setString(item.text ?? "", forType: .string) }
                selfAuthoredCount = board.changeCount
                if !written { onError?("Remote clipboard content was saved, but the system clipboard could not be updated") }
            }
            await commitGate.release(permit); return item
        } catch { await commitGate.release(permit); throw error }
    }
    public func copy(_ items: [DropItem], resolvedFileURLs: [URL]? = nil) async throws {
        guard !disposed else { throw CancellationError() }
        guard ItemSelection.supportsCopy(items), items.allSatisfy({ $0.deferredTextLength == nil }) else {
            throw DropSpaceError.invalid(Localizer(settings.language)("ActionUnavailable"))
        }
        let writers: [NSPasteboardWriting]
        if items.allSatisfy({ $0.file != nil }) {
            if let resolvedFileURLs {
                guard resolvedFileURLs.count == items.count else { throw DropSpaceError.invalid("File selection changed") }
                writers = resolvedFileURLs.map { $0 as NSURL }
            } else {
                var urls: [NSURL] = []
                for item in items {
                    let availability = try await references.check(item.file!, kind: item.kind)
                    guard availability.status == .available, let url = availability.resolvedURL else { throw availability.reason ?? .storageUnavailable }
                    urls.append(url as NSURL)
                }
                writers = urls
            }
        }
        else if items.count == 1, let path = items.first?.payloadPath {
            let url = try await payloads.url(path)
            guard let image = NSImage(contentsOf: url) else { throw DropSpaceError.unavailable("Image payload is unavailable") }
            writers = [image]
        } else { writers = [items.compactMap(\.text).joined(separator: "\n") as NSString] }
        try Task.checkCancellation()
        guard !disposed else { throw CancellationError() }
        board.clearContents()
        guard board.writeObjects(writers) else { throw DropSpaceError.unavailable("Clipboard write failed") }
        selfAuthoredCount = board.changeCount
    }
}

/// A setup prompt carries a one-time pairing secret. Keep it off Handoff and out of
/// history/sync, including other clipboard managers that observe these conventions.
extension ClipboardCapture {
    public func copySensitive(_ text: String) throws {
        guard !disposed else { throw CancellationError() }
        let item = NSPasteboardItem()
        guard item.setData(Data(), forType: .init("org.nspasteboard.ConcealedType")),
              item.setData(Data(), forType: .init("org.nspasteboard.TransientType")),
              item.setString(text, forType: .string) else { throw DropSpaceError.unavailable("Clipboard write failed") }
        board.prepareForNewContents(with: [.currentHostOnly])
        defer { selfAuthoredCount = board.changeCount }
        guard board.writeObjects([item]) else { throw DropSpaceError.unavailable("Clipboard write failed") }
    }
}
