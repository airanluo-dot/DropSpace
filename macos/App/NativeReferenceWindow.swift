import AppKit
import SwiftUI
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

/// A single session-only window follows an item by identity. Only show()
/// activates it. Passive changes update content without raising the window.
@MainActor @Observable final class NativeReferenceWindow: NSObject, NSWindowDelegate {
    private(set) var itemID: UUID?
    private(set) var title = ""
    private(set) var text: String?
    private(set) var image: NSImage?
    private(set) var code = false
    private(set) var truncated = false
    private(set) var statusKey: String?
    private(set) var copying = false
    private(set) var zoom = 1.0
    var topmost = true { didSet { window?.level = topmost ? .floating : .normal } }
    var isOpen: Bool { window != nil }
    var hasContent: Bool { text != nil || image != nil }
    var bounds: CGRect? { window?.frame }
    @ObservationIgnored private var window: NSWindow?
    @ObservationIgnored private weak var model: WorkspaceModel?
    @ObservationIgnored weak var scroller: NSScrollView?
    @ObservationIgnored private var fitting = true
    @ObservationIgnored private var viewport = CGSize.zero
    @ObservationIgnored private let reader = ReferencePreview()
    @ObservationIgnored private var displayed: DropItem?
    @ObservationIgnored private var source: ReferencePreview.Stamp?
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var read: Task<Void, Never>?
    @ObservationIgnored private var polling: Task<Void, Never>?
    @ObservationIgnored private var copyingTask: Task<Void, Never>?
    @ObservationIgnored private var protection: Task<Void, Never>?

    func show(_ item: DropItem, in model: WorkspaceModel) {
        guard item.canReference, !model.isQuitting, let store = model.store else { return }
        self.model = model
        itemID = item.id
        title = item.title
        protect(item.id, in: store)
        copyingTask?.cancel()
        copying = false
        clearContent(status: "ReferenceLoading")
        fitting = true; zoom = 1
        if window == nil {
            let panel = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 560, height: 560),
                                 styleMask: [.titled, .resizable, .miniaturizable, .closable], backing: .buffered, defer: false)
            window = panel
            panel.identifier = .init("reference-window")
            panel.delegate = self
            panel.isReleasedWhenClosed = false
            panel.minSize = NSSize(width: 320, height: 180)
            topmost = true
            let host = NSHostingView(rootView: ReferenceWindowView(owner: self, model: model))
            host.sizingOptions = []
            panel.contentView = host
            panel.center()
            polling = Task { [weak self] in
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(2)) } catch { return }
                    if self?.read == nil { self?.recheck() }
                }
            }
        }
        refreshTitle()
        if window?.isMiniaturized == true { window?.deminiaturize(nil) }
        NSApp.activate()
        window?.makeKeyAndOrderFront(nil)
        recheck()
    }

    private func protect(_ id: UUID?, in store: ItemStore) {
        let previous = protection
        protection = Task {
            await previous?.value
            await store.protectReference(id)
        }
    }

    func refreshTitle() {
        guard let model else { return }
        window?.title = title + " — " + model.ui("ReferenceWindowTitle")
    }

    func waitForContent() async { await read?.value }

    func recheck() {
        guard let model, let id = itemID, let store = model.store else { return }
        generation += 1
        let run = generation
        read?.cancel()
        read = Task { [weak self] in
            guard let self else { return }
            defer { if generation == run { read = nil } }
            do {
                await protection?.value
                try Task.checkCancellation()
                if let displayed, displayed.text != nil, try await store.revision(id) == displayed.revision { return }
                guard let item = try await store.card(id), item.canReference else { throw FileAvailabilityReason.missing }
                try Task.checkCancellation()
                let body: ReferencePreview.Body
                var stamp: ReferencePreview.Stamp?
                if item.text != nil {
                    guard item.status == .available, let text = try await model.fullItem(item).text else { throw FileAvailabilityReason.missing }
                    body = await reader.body(text, code: item.kind == .code)
                } else {
                    let url = try await model.checkedContentURL(item)
                    let current = try await reader.stamp(url)
                    try Task.checkCancellation()
                    if hasContent, current == source, displayed?.id == item.id {
                        displayed = item
                        return
                    }
                    stamp = current
                    body = try await reader.read(current, image: QuickActionRules.isImage(item))
                }
                try Task.checkCancellation()
                guard generation == run else { return }
                displayed = item
                source = stamp
                title = item.title
                refreshTitle()
                statusKey = nil
                switch body {
                case let .text(content, monospaced, partial):
                    image = nil
                    text = content
                    code = monospaced
                    truncated = partial
                case let .image(bitmap, size):
                    text = nil; truncated = false
                    image = NSImage(cgImage: bitmap, size: size)
                    updateFit()
                }
            } catch is CancellationError { }
            catch { if generation == run { clearContent(status: "ReferenceUnavailable") } }
        }
    }

    private func clearContent(status: String) {
        text = nil; image = nil; source = nil; displayed = nil
        truncated = false; statusKey = status
    }

    func copy() {
        guard !copying, hasContent, let model, let itemID else { return }
        copying = true
        copyingTask = Task {
            defer { if !Task.isCancelled { copying = false } }
            recheck()
            await waitForContent()
            do {
                try Task.checkCancellation()
                guard let displayed, displayed.id == itemID else { throw FileAvailabilityReason.missing }
                if let text, displayed.file != nil {
                    // Text-file reference copies the displayed text. For stored
                    // text, always hydrate the original even when preview-limited.
                    try await model.copyNow([DropItem(source: .space, kind: .text, title: "", text: text)])
                } else { try await model.copyNow([displayed]) }
                if !Task.isCancelled { statusKey = "ItemCopied" }
            } catch is CancellationError { }
            catch { if !Task.isCancelled, hasContent { statusKey = "ReferenceCopyFailed" } }
        }
    }

    func setZoom(_ value: Double) { fitting = false; zoom = min(8, max(0.05, value)) }
    func fit() { fitting = true; updateFit() }
    func resized(_ size: CGSize) { viewport = size; updateFit() }
    private func updateFit() {
        guard fitting, let image, viewport.width > 0, viewport.height > 0 else { return }
        zoom = min(1, max(0.01, min((viewport.width - 8) / image.size.width, (viewport.height - 8) / image.size.height)))
    }

    func setBounds(_ frame: CGRect) { window?.setFrame(frame, display: true) }
    func scroll(horizontal: CGFloat, vertical: CGFloat) {
        guard let scroller else { return }
        let clip = scroller.contentView
        let target = NSRect(origin: NSPoint(x: horizontal, y: vertical), size: clip.bounds.size)
        clip.scroll(to: clip.constrainBoundsRect(target).origin)
        scroller.reflectScrolledClipView(clip)
    }

    func close() { window?.close() }
    func windowWillClose(_ notification: Notification) {
        generation += 1
        read?.cancel(); read = nil
        polling?.cancel(); polling = nil
        copyingTask?.cancel(); copyingTask = nil; copying = false
        if let store = model?.store { protect(nil, in: store) }
        itemID = nil; title = ""; clearContent(status: "ReferenceLoading")
        window?.delegate = nil
        window?.contentView = nil
        window = nil; model = nil; scroller = nil
    }
}

private struct ReferenceWindowView: View {
    @Bindable var owner: NativeReferenceWindow
    let model: WorkspaceModel
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(owner.title).font(.headline).lineLimit(1).truncationMode(.middle).help(owner.title)
            HStack {
                Toggle(model.ui("ReferenceKeepOnTop"), isOn: $owner.topmost).accessibilityIdentifier("ReferenceTopmost")
                Spacer()
                Button(model.ui("CopyItemButton.Content"), systemImage: QuickAction.copy.symbol, action: owner.copy)
                    .disabled(!owner.hasContent || owner.copying).accessibilityIdentifier("ReferenceCopy")
            }
            if let key = owner.statusKey {
                Text(model.ui(key)).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            if owner.truncated { Text(model.ui("Mac.Workspace.Truncated")).font(.caption).foregroundStyle(.secondary) }
            if owner.hasContent {
                GeometryReader { reader in
                    ReferenceScroller(owner: owner, size: reader.size)
                        .onChange(of: reader.size, initial: true) { _, size in owner.resized(size) }
                }.accessibilityIdentifier("ReferenceContent")
            } else { Spacer() }
            if owner.image != nil {
                HStack {
                    Button(model.ui("ReferenceZoomOut"), systemImage: "minus.magnifyingglass") { owner.setZoom(owner.zoom / 1.25) }
                        .labelStyle(.iconOnly).help(model.ui("ReferenceZoomOut")).accessibilityIdentifier("ReferenceZoomOut")
                    Text(owner.zoom, format: .percent.precision(.fractionLength(0))).monospacedDigit().frame(minWidth: 46)
                    Button(model.ui("ReferenceZoomIn"), systemImage: "plus.magnifyingglass") { owner.setZoom(owner.zoom * 1.25) }
                        .labelStyle(.iconOnly).help(model.ui("ReferenceZoomIn")).accessibilityIdentifier("ReferenceZoomIn")
                    Button(model.ui("ReferenceFitImage"), systemImage: "arrow.up.left.and.arrow.down.right", action: owner.fit)
                }
            }
        }.padding(16)
            .environment(\.locale, Locale(identifier: model.ui.language))
    }
}

private struct ReferenceScroller: NSViewRepresentable {
    let owner: NativeReferenceWindow
    let size: CGSize

    private final class Document: NSView { override var isFlipped: Bool { true } }

    func makeNSView(context: Context) -> NSScrollView {
        let view = NSScrollView()
        view.hasVerticalScroller = true
        view.drawsBackground = false
        owner.scroller = view
        return view
    }

    func updateNSView(_ view: NSScrollView, context: Context) {
        if let image = owner.image {
            let imageView: NSImageView
            let document: Document
            if let previous = view.documentView as? Document, let content = previous.subviews.first as? NSImageView {
                document = previous; imageView = content
            } else {
                view.hasHorizontalScroller = true
                imageView = NSImageView()
                imageView.imageScaling = .scaleProportionallyUpOrDown
                document = Document()
                document.addSubview(imageView)
                view.documentView = document
            }
            imageView.image = image
            let width = image.size.width * owner.zoom, height = image.size.height * owner.zoom
            document.setFrameSize(.init(width: max(size.width, width), height: max(size.height, height)))
            imageView.frame = NSRect(x: max(0, size.width - width) / 2, y: max(0, size.height - height) / 2,
                                     width: width, height: height)
        } else if let text = owner.text {
            let editor: NSTextView
            if let previous = view.documentView as? NSTextView { editor = previous }
            else {
                view.hasHorizontalScroller = false
                editor = NSTextView(frame: NSRect(origin: .zero, size: size))
                editor.isEditable = false; editor.isSelectable = true; editor.isRichText = false
                editor.isHorizontallyResizable = false; editor.isVerticallyResizable = true
                editor.autoresizingMask = [.width]
                editor.textContainer?.widthTracksTextView = true
                editor.textContainerInset = NSSize(width: 10, height: 10)
                view.documentView = editor
            }
            if editor.string != text { editor.string = text }
            editor.font = owner.code ? .monospacedSystemFont(ofSize: 13, weight: .regular) : .systemFont(ofSize: 13)
        }
    }
}
