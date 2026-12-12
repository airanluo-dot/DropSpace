import AppKit
import Observation
import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure

/// A short-lived projection over the same repository as the main window.
/// A media tick never reissues a query or moves the current choice.
@MainActor @Observable final class IslandRetrieval {
    enum Preview {
        case text(String, code: Bool)
        case file(URL)
    }
    private weak var model: WorkspaceModel?
    private(set) var rows = [DropItem]()
    private(set) var selection: UUID?
    private(set) var preview: Preview?
    private(set) var showingPreview = false
    private(set) var query = ""
    private(set) var filter = 0
    private(set) var focusRequest = 0
    private(set) var busy = false
    private(set) var messageKey: String?
    private(set) var active = false
    private var searching = false
    private var pendingReset = false
    var canAct: Bool { active && selection != nil && !busy && !pendingReset && !composing && !dragging }
    private var pendingRefresh = false
    private var reading: Task<Void, Never>?
    private var previewRead: Task<Void, Never>?
    private var copyJob: Task<Void, Never>?
    private var composing = false
    private var dragging = false
    private var interaction = 0
    var selected: DropItem? { rows.first { $0.id == selection } }

    init(model: WorkspaceModel) { self.model = model }

    func open(query: String? = nil, filter: Int? = nil) {
        if let filter { setFilter(filter) }
        if let query { setQuery(query) }
        closePreview()
        focusRequest &+= 1
    }
    // Start on the exact card that was clicked, even when an older search
    // excluded it. Activation refreshes the remaining results in the background.
    func preparePreview(_ item: DropItem) {
        closePreview()
        filter = 0
        query = ""
        pendingReset = false
        rows = [item]
        selection = item.id
        messageKey = nil
    }
    func setActive(_ value: Bool) {
        guard active != value else { return }
        active = value
        if value {
            refresh()
            if showingPreview { showPreview() }
            else { focusRequest &+= 1 }
        } else {
            reading?.cancel(); reading = nil
            previewRead?.cancel(); previewRead = nil
            copyJob?.cancel(); copyJob = nil; busy = false
            searching = false; composing = false; dragging = false
            interaction &+= 1
        }
    }
    func setQuery(_ text: String) {
        let trimmed = String(text.prefix(4096))
        guard query != trimmed else { return }
        query = trimmed
        refresh(reset: true)
    }
    func setFilter(_ value: Int) {
        guard value != filter else { return }
        filter = value
        refresh(reset: true)
        focusRequest &+= 1
    }
    func setComposing(_ value: Bool) {
        guard composing != value else { return }
        composing = value
        holdChanged()
    }
    func setDragging(_ value: Bool) {
        guard dragging != value else { return }
        dragging = value
        holdChanged()
    }
    private func holdChanged() {
        if composing || dragging {
            reading?.cancel(); reading = nil; searching = false; pendingRefresh = true
        } else if pendingRefresh { refresh() }
    }
    func refresh(reset: Bool = false) {
        if reset {
            closePreview()
            messageKey = nil
            interaction &+= 1
            pendingReset = true
        }
        guard active, !composing, !dragging, let store = model?.store else { pendingRefresh = true; return }
        if !reset && searching { return }
        reading?.cancel()
        pendingRefresh = false
        searching = true
        var request = ItemQuery(source: filter == 1 ? .recent : nil, pinnedOnly: filter == 2, text: query)
        request.limit = 100
        reading = Task { [weak self] in
            do {
                try await Task.sleep(for: .milliseconds(180))
                guard let self else { return }
                searching = false
                var results = try await store.cards(request).items
                try Task.checkCancellation()
                if !pendingReset, let current = selected, !results.contains(where: { $0.id == current.id }) {
                    let retained = try await store.card(current.id)
                    try Task.checkCancellation()
                    if let selected, selected.id != current.id, !results.contains(where: { $0.id == selected.id }) {
                        // An arrow key moved the selection to another overflow row during the read.
                        refresh()
                        return
                    }
                    if let retained, selection == current.id, (request.source == nil || retained.source == request.source),
                       !request.pinnedOnly || retained.isPinned { results.append(retained) }
                }
                try Task.checkCancellation()
                apply(results)
                if messageKey == "SearchUnavailable" { messageKey = nil }
            } catch is CancellationError {
            } catch {
                guard !Task.isCancelled else { return }
                self?.messageKey = "SearchUnavailable"
            }
        }
    }
    private func apply(_ items: [DropItem]) {
        let old = selected
        if pendingReset {
            rows = items
        } else {
            // Preserve the order under the pointer across passive arrivals.
            var remaining = Dictionary(uniqueKeysWithValues: items.map { ($0.id, $0) })
            let live = rows.compactMap { remaining.removeValue(forKey: $0.id) }
            rows = live + items.filter { remaining[$0.id] != nil }
        }
        pendingReset = false
        if let old {
            guard let current = selected, old.file?.path == current.file?.path,
                  old.file?.volumeID == current.file?.volumeID, old.payloadPath == current.payloadPath,
                  old.fingerprint == current.fingerprint, old.file?.modifiedAt == current.file?.modifiedAt else {
                select(nil)
                return
            }
            if showingPreview && old.text != current.text { showPreview() }
        }
    }
    func select(_ id: UUID?) {
        guard selection != id else { return }
        interaction &+= 1
        closePreview()
        selection = id
        messageKey = nil
    }
    func move(_ offset: Int) {
        guard !rows.isEmpty, !showingPreview, !composing else { return }
        let index = selection.flatMap { id in rows.firstIndex { $0.id == id } } ?? -1
        select(rows[min(rows.count - 1, max(0, index + offset))].id)
    }
    func clearSelection() {
        select(nil)
        focusRequest &+= 1
    }
    func escape() {
        if composing { return }
        if showingPreview { closePreview() }
        else if selection != nil { clearSelection() }
        else if !query.isEmpty { setQuery("") }
        else { model?.island?.closeDetail() }
    }
    func closePreview() {
        previewRead?.cancel(); previewRead = nil; preview = nil
        guard showingPreview else { return }
        showingPreview = false; interaction &+= 1; focusRequest &+= 1
        model?.island?.updateLayout()
    }
    func showPreview() {
        guard let model, let item = selected, canAct else { return }
        previewRead?.cancel(); preview = nil; showingPreview = true
        interaction &+= 1
        model.island?.updateLayout()
        previewRead = Task { [weak self] in
            do {
                let actual = try await model.fullItem(item)
                let content: Preview
                if let text = actual.text {
                    content = .text(text, code: actual.kind == .code)
                } else {
                    content = .file(try await model.checkedContentURL(actual))
                }
                try Task.checkCancellation()
                self?.preview = content
            } catch {
                guard !Task.isCancelled else { return }
                self?.closePreview()
                self?.messageKey = "RetrievalUnavailable"
            }
        }
    }
    func copy(path: Bool = false) {
        guard canAct, let model, let item = selected else { return }
        busy = true
        let run = interaction
        copyJob = Task { [weak self] in
            defer { if !Task.isCancelled { self?.busy = false } }
            do {
                try await model.copyNow([item], pathOnly: path)
                try Task.checkCancellation()
                guard let self, active, interaction == run, selection == item.id else { return }
                model.island?.collapse()
            } catch {
                if !Task.isCancelled { self?.messageKey = "RetrievalUnavailable" }
            }
        }
    }
}

struct IslandRetrievalView: View {
    let model: WorkspaceModel
    let state: IslandRetrieval
    var body: some View {
        VStack(spacing: 8) {
            HStack(spacing: 8) {
                RetrievalSearchField(state: state, prompt: model.ui("RetrievalSearch.PlaceholderText"))
                    .frame(height: 32)
                Button {
                    if state.showingPreview { state.closePreview() } else { model.island?.closeDetail() }
                } label: { Image(systemName: "chevron.backward").frame(width: 24, height: 24) }
                    .accessibilityLabel(model.ui("RetrievalBack.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"))
            }
            HStack {
                Picker(model.ui("RetrievalOpen.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"), selection: controlBinding(get: { state.filter }, set: state.setFilter)) {
                    Text(model.ui("RetrievalAll.Content")).tag(0)
                    Text(model.ui("RetrievalRecent.Content")).tag(1)
                    Text(model.ui("RetrievalPinned.Content")).tag(2)
                }.labelsHidden().pickerStyle(.segmented).fixedSize()
                Spacer()
                Button(model.ui("RetrievalClearSelection.Content"), action: state.clearSelection)
                    .disabled(state.selection == nil)
            }
            if state.showingPreview { preview }
            else { results }
            if let key = state.messageKey { Text(model.ui(key)).foregroundStyle(.secondary).font(.caption) }
            actions
        }.padding(.horizontal, 18).padding(.vertical, 14)
            .onExitCommand { state.escape() }
    }

    @ViewBuilder private var preview: some View {
        switch state.preview {
        case .none: ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
        case .file(let url): QuickLookPreview(url: url).id(url)
        case .text(let text, let code): NativeTextPreview(text: text, monospaced: code)
        }
    }
    private var results: some View {
        ScrollViewReader { scroll in
            GeometryReader { viewport in
                ScrollView {
                    LazyVStack(spacing: 2) {
                        ForEach(state.rows) { item in
                            let selected = item.id == state.selection
                            Button { state.select(selected ? nil : item.id) } label: {
                                HStack(spacing: 10) {
                                    ItemThumbnail(item: item, model: model, side: 32)
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(item.title).lineLimit(1).fontWeight(.medium)
                                        let preview = item.previewText
                                        if !preview.isEmpty, preview != item.title {
                                            Text(preview).lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary).font(.caption)
                                        }
                                    }.frame(maxWidth: .infinity, alignment: .leading)
                                    if item.isPinned { Image(systemName: "pin.fill").foregroundStyle(.tint) }
                                    VStack(alignment: .trailing, spacing: 2) {
                                        Text(model.ui(item.sourceResource))
                                        if let status = item.statusResource { Text(model.ui(status)) }
                                    }.font(.caption).foregroundStyle(.secondary).lineLimit(1)
                                }
                                .padding(.vertical, 5).padding(.horizontal, 8)
                                .background(selected ? Color.accentColor.opacity(0.23) : .clear, in: RoundedRectangle(cornerRadius: 8))
                                .contentShape(Rectangle())
                            }
                            .buttonStyle(.plain)
                            .accessibilityAddTraits(selected ? .isSelected : [])
                            .contextMenu { WorkspaceItemMenu(item: item, model: model, useSelection: false) }
                            .nativeDragRegion(item.id, space: "island-retrieval-drag")
                            .id(item.id)
                        }
                    }
                    .frame(maxWidth: .infinity, minHeight: viewport.size.height, alignment: .topLeading)
                    .background {
                        Color.clear.contentShape(Rectangle()).onTapGesture { state.select(nil) }
                    }
                }
            }.frame(maxHeight: .infinity)
            .onChange(of: state.selection) { _, id in if let id { scroll.scrollTo(id) } }
            .onKeyPress(.downArrow) { state.move(1); return .handled }
            .onKeyPress(.upArrow) { state.move(-1); return .handled }
            .onKeyPress(.return) { state.copy(); return .handled }
            .onKeyPress(.space) {
                guard state.canAct else { return .ignored }
                state.showPreview()
                return .handled
            }
            .overlay {
                if state.rows.isEmpty { Text(model.ui("RetrievalEmpty.Text")).foregroundStyle(.secondary) }
            }
            .nativeDragSource(space: "island-retrieval-drag", prepare: { id in
                try await model.prepareNativeDrag(id, rows: state.rows, useSelection: false)
            }, failure: { model.error = $0 }, dragging: state.setDragging)
        }
    }

    private var actions: some View {
        let selected = state.selected
        return ViewThatFits(in: .horizontal) {
            HStack(spacing: 6) { actionButtons(selected) }
            ScrollView(.horizontal) { HStack(spacing: 6) { actionButtons(selected) } }.scrollIndicators(.hidden)
        }
        .controlSize(.small)
        .disabled(!state.canAct)
    }
    @ViewBuilder private func actionButtons(_ item: DropItem?) -> some View {
        Button(model.ui("RetrievalCopy.Content"), systemImage: "doc.on.doc") { state.copy() }.buttonStyle(.borderedProminent)
        Button(model.ui(state.showingPreview ? "RetrievalBack.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name" : "RetrievalPreview.Content"), systemImage: state.showingPreview ? "chevron.backward" : "eye") {
            if state.showingPreview { state.closePreview() } else { state.showPreview() }
        }
        if let item {
            if item.canReference { Button(model.ui("RetrievalReference.Content"), systemImage: "rectangle.on.rectangle") { model.openReference(item) } }
            if item.source == .recent { Button(model.ui("RetrievalKeep.Content"), systemImage: "tray.and.arrow.down") { model.retainRecent(item) } }
            if item.file != nil { Button(model.ui("RetrievalCopyPath.Content"), systemImage: QuickAction.copyPath.symbol) { state.copy(path: true) } }
            Spacer(minLength: 0)
            Button(model.ui("RetrievalRemove.Content"), systemImage: "trash", role: .destructive) { state.closePreview(); model.remove([item]) }
        }
    }
}

/// Keep the AppKit field editor in charge of input method composition. Arrow,
/// Escape and Return shortcuts become retrieval actions only after IME commit.
private struct RetrievalSearchField: NSViewRepresentable {
    let state: IslandRetrieval
    let prompt: String
    func makeCoordinator() -> Coordinator { Coordinator(state: state) }
    func makeNSView(context: Context) -> NSSearchField {
        let field = NSSearchField()
        field.delegate = context.coordinator
        field.controlSize = .large
        field.setAccessibilityIdentifier("island-retrieval-search")
        return field
    }
    func updateNSView(_ field: NSSearchField, context: Context) {
        field.placeholderString = prompt
        field.setAccessibilityLabel(prompt)
        if field.stringValue != state.query, (field.currentEditor() as? NSTextView)?.hasMarkedText() != true {
            field.stringValue = state.query
        }
        if state.active, context.coordinator.focusRequest != state.focusRequest {
            context.coordinator.focusRequest = state.focusRequest
            Task { @MainActor [weak field] in
                guard let field, state.active else { return }
                field.window?.makeFirstResponder(field)
            }
        }
    }
    @MainActor final class Coordinator: NSObject, NSSearchFieldDelegate {
        let state: IslandRetrieval
        var focusRequest = -1
        init(state: IslandRetrieval) { self.state = state }
        func controlTextDidChange(_ notification: Notification) {
            guard let field = notification.object as? NSSearchField else { return }
            let marked = (field.currentEditor() as? NSTextView)?.hasMarkedText() == true
            state.setComposing(marked)
            if !marked { state.setQuery(field.stringValue) }
        }
        func controlTextDidEndEditing(_ notification: Notification) { state.setComposing(false) }
        func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
            guard !textView.hasMarkedText() else { return false }
            switch selector {
            case #selector(NSResponder.moveDown(_:)): state.move(1)
            case #selector(NSResponder.moveUp(_:)): state.move(-1)
            case #selector(NSResponder.insertNewline(_:)): state.copy()
            case #selector(NSResponder.cancelOperation(_:)): state.escape()
            default: return false
            }
            return true
        }
    }
}
