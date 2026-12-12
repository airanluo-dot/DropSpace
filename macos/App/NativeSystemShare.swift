import AppKit
import DropSpaceCore

/// Snapshot the Services pasteboard during the callback. Services can clear it
/// as soon as we return, before the main workspace finishes opening.
enum NativeServiceRequest {
    case files([URL])
    case text(String, acquisition: String)
    case image(Data)

    @MainActor init?(_ board: NSPasteboard, maximumImageBytes: Int64?) {
        let types = Set(board.types ?? [])
        if types.contains(.fileURL),
           let files = board.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL],
           !files.isEmpty {
            self = .files(Array(files.prefix(1_000)))
            return
        }
        if types.contains(.URL), let value = board.string(forType: .URL), let link = ContentRules.actionableURL(value) {
            self = .text(link.absoluteString, acquisition: "macos-service-url")
            return
        }
        if types.contains(.string), !types.contains(.fileURL), let text = board.string(forType: .string) {
            let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
            // A file URL must arrive through the file contract. A selected
            // sentence that mentions a path remains ordinary text.
            if !trimmed.isEmpty, trimmed.prefix(5).lowercased() != "file:",
               !types.contains(.URL) || ContentRules.actionableURL(trimmed) != nil {
                self = .text(text, acquisition: "macos-service-text")
                return
            }
        }
        let formats: [NSPasteboard.PasteboardType] = [.png, .init("public.jpeg"), .init("public.heic"), .tiff]
        for type in formats where types.contains(type) {
            if let bytes = board.data(forType: type), !bytes.isEmpty, bytes.count <= (maximumImageBytes ?? 268_435_456) {
                self = .image(bytes)
                return
            }
        }
        return nil
    }

    @MainActor func submit(to model: WorkspaceModel) {
        switch self {
        case .files(let urls): model.intake(urls, acquisition: "macos-finder-services")
        case .text(let text, let acquisition): model.addText(text, acquisition: acquisition)
        case .image(let bytes): model.addImage(bytes, acquisition: "macos-service-image")
        }
    }
}

extension WorkspaceModel {
    func canShareUsingSystem(_ items: [DropItem]) -> Bool {
        ready && !isQuitting && !items.isEmpty && items.allSatisfy {
            $0.status == .available && ($0.file != nil || $0.payloadPath != nil || $0.text != nil)
        }
    }
    func shareUsingSystem(_ items: [DropItem]) {
        guard canShareUsingSystem(items) else { error = ui("ShareNoAccessibleItems"); return }
        NativeSystemShare.shared.show(items, in: self)
    }
}

/// One system picker for the workspace. AppKit decides which services can
/// consume the actual selection and owns the handoff after the user chooses.
@MainActor private final class NativeSystemShare: NSObject, NSSharingServicePickerDelegate, NSSharingServiceDelegate {
    static let shared = NativeSystemShare()
    private weak var model: WorkspaceModel?
    private var preparing: Task<Void, Never>?
    private var picker: NSSharingServicePicker?

    func show(_ items: [DropItem], in model: WorkspaceModel) {
        if model.workspaceWindow?.isVisible != true { model.openMainWindow?() }
        self.model = model
        preparing?.cancel()
        preparing = Task { [weak model] in
            guard let model else { return }
            do {
                guard let window = model.workspaceWindow, let view = window.contentView else {
                    throw DropSpaceError.unavailable(model.ui("ShareProcessingFailed"))
                }
                let mouse = view.convert(window.mouseLocationOutsideOfEventStream, from: nil)
                let anchor = view.bounds.contains(mouse) ? mouse : NSPoint(x: view.bounds.midX, y: view.bounds.midY)
                let complete = try await model.fullItems(items)
                var values: [Any] = []
                for item in complete {
                    try Task.checkCancellation()
                    if item.file != nil || item.payloadPath != nil {
                        let file = try await model.checkedContentURL(item)
                        values.append(file as NSURL)
                    } else if let text = item.text {
                        if item.kind == .url, let link = ContentRules.actionableURL(text) { values.append(link as NSURL) }
                        else { values.append(text as NSString) }
                    } else { throw DropSpaceError.unavailable(model.ui("ShareNoAccessibleItems")) }
                }
                try Task.checkCancellation()
                guard !model.isQuitting, view.window?.isVisible == true else { return }
                let picker = NSSharingServicePicker(items: values)
                self.picker = picker
                picker.delegate = self
                picker.show(relativeTo: NSRect(origin: anchor, size: NSSize(width: 1, height: 1)),
                            of: view, preferredEdge: .minY)
            } catch is CancellationError {}
            catch { model.error = error.localizedDescription }
        }
    }
    nonisolated func sharingServicePicker(_ sharingServicePicker: NSSharingServicePicker,
                                          delegateFor sharingService: NSSharingService) -> (any NSSharingServiceDelegate)? { self }
    nonisolated func sharingServicePicker(_ sharingServicePicker: NSSharingServicePicker, didChoose service: NSSharingService?) {
        let id = ObjectIdentifier(sharingServicePicker)
        Task { @MainActor [weak self] in
            guard let self, let current = self.picker, ObjectIdentifier(current) == id else { return }
            self.picker = nil
        }
    }
    func sharingService(_ sharingService: NSSharingService, didFailToShareItems items: [Any], error: any Error) {
        guard let model, !model.isQuitting, (error as? CocoaError)?.code != .userCancelled else { return }
        model.error = model.ui("ShareProcessingFailed") + "\n" + error.localizedDescription
    }
}
