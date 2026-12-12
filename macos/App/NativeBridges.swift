import SwiftUI
import AppKit
import Quartz
import UniformTypeIdentifiers
import DropSpacePlatform

/// AppKit owns the search glyph, cancel button, focus ring and field editor.
struct WorkspaceSearchField: NSViewRepresentable {
    let model: WorkspaceModel
    @Binding var requestFocus: Bool

    func makeCoordinator() -> Delegate { Delegate(model: model) }

    func makeNSView(context: Context) -> NSSearchField {
        let field = NSSearchField()
        field.controlSize = .large
        field.sendsSearchStringImmediately = true
        field.sendsWholeSearchString = false
        field.delegate = context.coordinator
        field.target = context.coordinator
        field.action = #selector(Delegate.searchChanged(_:))
        field.setAccessibilityIdentifier("workspace-search")
        return field
    }

    func updateNSView(_ field: NSSearchField, context: Context) {
        let title = model.ui("SearchBox.PlaceholderText")
        field.placeholderString = title
        field.setAccessibilityLabel(title)
        context.coordinator.apply(model.search, to: field)
        if requestFocus {
            Task { @MainActor [weak field] in
                guard requestFocus, let field, let window = field.window else { return }
                window.makeFirstResponder(field)
                field.selectText(nil)
                requestFocus = false
            }
        }
    }

    @MainActor final class Delegate: NSObject, NSSearchFieldDelegate {
        let model: WorkspaceModel
        private var lastValue: String?
        init(model: WorkspaceModel) { self.model = model }

        func apply(_ value: String, to field: NSSearchField) {
            // A focus or list update may arrive before AppKit dispatches the
            // field's action. Never replace an edit with an unchanged model.
            guard lastValue != value, (field.currentEditor() as? NSTextView)?.hasMarkedText() != true else { return }
            lastValue = value
            if field.stringValue != value { field.stringValue = value }
        }

        func controlTextDidChange(_ notification: Notification) {
            guard let field = notification.object as? NSSearchField else { return }
            searchChanged(field)
        }

        // Read edits from the live field editor. Native clear and history
        // actions can also arrive after that editor has been released.
        @objc func searchChanged(_ field: NSSearchField) {
            let editor = field.currentEditor() as? NSTextView
            guard editor?.hasMarkedText() != true else { return }
            let value = editor?.string ?? field.stringValue
            lastValue = value
            if model.search != value { model.search = value }
        }

        func control(_ control: NSControl, textView: NSTextView, doCommandBy command: Selector) -> Bool {
            guard !textView.hasMarkedText() else { return false }
            switch command {
            case #selector(NSResponder.insertNewline(_:)):
                guard !model.loadingItems, let item = model.batchProjection.visible.first else { return true }
                model.selection = [item.id]
            case #selector(NSResponder.cancelOperation(_:)):
                if !textView.string.isEmpty {
                    control.stringValue = ""
                    lastValue = ""
                    model.search = ""
                    return true
                }
            default: return false
            }
            control.window?.makeFirstResponder(nil)
            model.listFocusRequest = UUID()
            return true
        }
    }
}

struct NativeTextPreview: NSViewRepresentable {
    let text: String
    let monospaced: Bool
    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSTextView.scrollableTextView()
        guard let view = scroll.documentView as? NSTextView else { return scroll }
        view.isEditable = false; view.isSelectable = true; view.isRichText = false
        view.textContainerInset = .init(width: 10, height: 10)
        return scroll
    }
    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let view = scroll.documentView as? NSTextView else { return }
        if view.string != text { view.string = text }
        view.font = monospaced ? .monospacedSystemFont(ofSize: 13, weight: .regular) : .systemFont(ofSize: 13)
    }
}

struct QuickLookPreview: NSViewRepresentable {
    let url: URL
    func makeNSView(context: Context) -> QLPreviewView { let view = QLPreviewView(frame: .zero,style: .normal)!; view.autostarts = true; return view }
    func updateNSView(_ view: QLPreviewView, context: Context) {
        // Avoid resetting the user's PDF page or zoom on unrelated refreshes.
        if (view.previewItem as? NSURL) != (url as NSURL) { view.previewItem = url as NSURL }
    }
    static func dismantleNSView(_ view: QLPreviewView,coordinator: ()) { view.close() }
}
struct DropContainer<Content: View>: NSViewRepresentable {
    let onFiles: ([URL]) -> Void
    let onText: (String) -> Void
    var onURL: ((String) -> Void)? = nil
    var onImage: ((Data) -> Void)? = nil
    var onPromised: (([NSFilePromiseReceiver]) -> Bool)? = nil
    var onFailure: ((String) -> Void)? = nil
    var onDragPresence: ((Bool) -> Void)? = nil
    var onDropAccepted: (() -> Void)? = nil
    @ViewBuilder let content: () -> Content
    func makeNSView(context: Context) -> NativeDropView<Content> { let view = NativeDropView(content: content(),onFiles: onFiles,onText: onText); configure(view); return view }
    func updateNSView(_ view: NativeDropView<Content>,context: Context) { view.host.rootView = content(); configure(view) }
    private func configure(_ view: NativeDropView<Content>) { view.onFiles = onFiles; view.onText = onText; view.onURL = onURL; view.onImage = onImage; view.onPromised = onPromised; view.onFailure = onFailure; view.onDragPresence = onDragPresence; view.onDropAccepted = onDropAccepted }
}
final class NativeDropView<Content: View>: NSView {
    let host: NSHostingView<Content>
    var onFiles: ([URL]) -> Void
    var onText: (String) -> Void
    var onURL: ((String) -> Void)?
    var onImage: ((Data) -> Void)? = nil
    var onPromised: (([NSFilePromiseReceiver]) -> Bool)?
    var onFailure: ((String) -> Void)?
    var onDragPresence: ((Bool) -> Void)?
    var onDropAccepted: (() -> Void)?
    init(content: Content,onFiles: @escaping ([URL]) -> Void,onText: @escaping (String) -> Void) {
        host = NSHostingView(rootView: content); self.onFiles = onFiles; self.onText = onText
        super.init(frame: .zero)
        host.safeAreaRegions = []
        host.translatesAutoresizingMaskIntoConstraints = false; addSubview(host)
        NSLayoutConstraint.activate([host.leadingAnchor.constraint(equalTo: leadingAnchor),host.trailingAnchor.constraint(equalTo: trailingAnchor),host.topAnchor.constraint(equalTo: topAnchor),host.bottomAnchor.constraint(equalTo: bottomAnchor)])
        let promises = NSFilePromiseReceiver.readableDraggedTypes.map { NSPasteboard.PasteboardType($0) }
        registerForDraggedTypes([.fileURL, .URL, .string] + ClipboardCapture.imageTypes + promises)
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }
    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        // The camera controls and the list have separate AppKit windows but
        // belong to one drop destination. Never reimport a row onto itself.
        if let source = sender.draggingSource as? NSView, source is WorkspaceDragOrigin,
           source.window === window || (source.window is IslandPanel && window is IslandPanel) { return [] }
        var acceptedTypes: [NSPasteboard.PasteboardType] = [.fileURL, .URL, .string]
        if onImage != nil { acceptedTypes += ClipboardCapture.imageTypes }
        let accepts = sender.draggingPasteboard.availableType(from: acceptedTypes + NSFilePromiseReceiver.readableDraggedTypes.map { NSPasteboard.PasteboardType($0) }) != nil
        if accepts { onDragPresence?(true) }; return accepts ? .copy : []
    }
    override func draggingExited(_ sender: NSDraggingInfo?) { onDragPresence?(false) }
    override func draggingEnded(_ sender: NSDraggingInfo) { onDragPresence?(false) }
    override func prepareForDragOperation(_ sender: NSDraggingInfo) -> Bool { true }
    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let board = sender.draggingPasteboard
        // Like the frozen OLE classifier's filesystem-before-virtual ordering,
        // a real file URL remains a reference even if the source also promises it.
        if let urls = board.readObjects(forClasses: [NSURL.self],options: [.urlReadingFileURLsOnly: true]) as? [URL], !urls.isEmpty { onFiles(urls); onDropAccepted?(); return true }
        if let onPromised, let promises = board.readObjects(forClasses: [NSFilePromiseReceiver.self]) as? [NSFilePromiseReceiver], !promises.isEmpty {
            // No materialization happens in draggingEntered. The application
            // owner survives this view's removal and owns cancellation/cleanup.
            let accepted = onPromised(promises)
            if accepted { onDropAccepted?() }
            return accepted
        }
        if let onImage, let type = board.availableType(from: ClipboardCapture.imageTypes), let data = board.data(forType: type) {
            onImage(data); onDropAccepted?(); return true
        }
        if let url = board.string(forType: .URL) { (onURL ?? onText)(url); onDropAccepted?(); return true }
        if let text = board.string(forType: .string) { onText(text); onDropAccepted?(); return true }
        return false
    }
}

/// Route keyboard equivalents before the Edit menu can consume them. The
/// observer is present only while this native collection is in a window.
struct WorkspaceKeyboard: NSViewRepresentable {
    let model: WorkspaceModel
    let focused: Bool

    func makeNSView(context: Context) -> Receiver { Receiver() }
    func updateNSView(_ view: Receiver, context: Context) { view.model = model; view.focused = focused }
    static func dismantleNSView(_ view: Receiver, coordinator: ()) { view.retire() }

    final class Receiver: NSView {
        weak var model: WorkspaceModel?
        var focused = false
        private var monitor: Any?
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window == nil { retire(); return }
            guard monitor == nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, focused, let window, event.window === window, window.isKeyWindow,
                      window.attachedSheet == nil, !(window.firstResponder is NSText), let model else { return event }
                let flags = event.modifierFlags.intersection([.command, .control, .shift, .option])
                let key = event.charactersIgnoringModifiers?.lowercased()
                if key == "a", flags == .command {
                    model.selection = Set(model.batchProjection.visible.map(\.id))
                } else if key == "c", flags == .command || flags == [.command, .shift] {
                    let chosen = model.selected
                    guard !chosen.isEmpty else { return event }
                    model.copy(chosen, pathOnly: flags.contains(.shift))
                } else if key == "p", flags == .command {
                    let chosen = model.selected
                    guard !chosen.isEmpty else { return event }
                    model.pin(chosen, chosen.contains { !$0.isPinned })
                } else { return event }
                return nil
            }
        }
        func retire() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
        }
    }
}
