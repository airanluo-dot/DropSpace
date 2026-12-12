import SwiftUI
import AppKit
import DropSpaceCore
import DropSpacePlatform

struct MainView: View {
    @Bindable var model: WorkspaceModel
    @Environment(\.openWindow) private var openWindow
    @State private var requestSearchFocus = false

    var body: some View {
        Group {
            if model.ready { workspace }
            else if let failure = model.startupFailure {
                ContentUnavailableView {
                    Label(model.ui("StartupRecoveryTitle"), systemImage: "exclamationmark.triangle")
                } description: {
                    VStack(spacing: 10) {
                        Text(failure).textSelection(.enabled)
                        Text(model.ui("Mac.Workspace.Recovery"))
                    }.frame(maxWidth: 520)
                } actions: {
                    Button(model.ui("Mac.Workspace.Retry"), systemImage: "arrow.clockwise") {
                        Task { await model.start() }
                    }.keyboardShortcut(.defaultAction)
                    Button(model.ui("Mac.OpenData"), systemImage: "folder") { NSWorkspace.shared.open(model.paths.root) }
                    Button(model.ui("Mac.Quit"), systemImage: "power") { model.requestQuit?() }
                }
            } else {
                ProgressView(model.ui(model.upgradingWorkspace ? "Mac.Workspace.Upgrading" : "Mac.Workspace.Opening"))
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .frame(minWidth: 780, minHeight: 480)
        .onAppear {
            model.openMainWindow = { openWindow(id: "workspace"); NSApp.activate() }
            model.openSettings = { openWindow(id: "settings"); NSApp.activate() }
        }
    }

    private var workspace: some View {
        HStack(spacing: 0) {
            WorkspaceNavigation(model: model)
            Divider()
            GeometryReader { viewport in
                VStack(spacing: 0) {
                    if let selected = model.selectedModule, let modules = model.modules {
                        NativeModulePage(model: model, modules: modules, manifest: selected.manifest, page: selected.page)
                            .id(model.section + "/" + selected.manifest.version)
                    } else {
                        WorkspaceHeader(model: model, requestSearchFocus: $requestSearchFocus, availableWidth: viewport.size.width)
                        WorkspaceNotices(model: model)
                        if model.section == "music" { MusicView(model: model) }
                        else {
                            WorkspaceCollection(model: model)
                            WorkspaceFooter(model: model)
                        }
                    }
                }
            }
        }
        .overlay(alignment: .bottom) { WorkspaceMessage(model: model) }
        .onChange(of: model.searchFocusRequest) {
            if !model.isItemSection { model.section = "space" }
            requestSearchFocus = true
        }
        .onChange(of: model.section) {
            model.search = ""
            model.clearFilters()
            model.resetQuery()
        }
        .onChange(of: model.workspaceQuery) { _, value in
            if value != model.previousQuery { model.resetQuery() }
        }
        .modifier(WorkspaceDialogs(model: model))
        .alert(clearTitle, isPresented: controlBinding(get: { model.clearRequest != nil }, set: { if !$0 { model.clearRequest = nil } }),
               presenting: model.clearRequest) { request in
            if request.count > 0 {
                Button(model.ui("ClearConfirmButton"), role: .destructive) { model.clearClipboard(request) }
                Button(model.ui("CommonCancel"), role: .cancel) { }
            } else { Button(model.ui("CommonAcknowledge"), role: .cancel) { } }
        } message: { request in
            Text(request.count == 0 ? model.ui("ClearNothingContent") : model.ui("ClearConfirmContent", String(request.count)))
        }
    }

    private var clearTitle: String {
        guard let request = model.clearRequest, request.count > 0 else { return model.ui("ClearNothingTitle") }
        return model.ui("ClearConfirmTitle", model.ui(request.rangeResource))
    }
}

private struct WorkspaceCollection: View {
    @Bindable var model: WorkspaceModel
    @State private var dropping = false
    @State private var atTop = true
    @FocusState private var listFocused: Bool

    private struct ListPosition: Equatable {
        let atTop: Bool
        let nearEnd: Bool
    }
    private var projection: BatchProjection { model.batchProjection }

    var body: some View {
        DropContainer(onFiles: { model.intake($0, acquisition: "main-window-drop") },
                      onText: { model.addText($0, acquisition: "main-window-text-drop") },
                      onURL: { model.addText($0, acquisition: "main-window-url-drop") },
                      onImage: model.addImage, onPromised: model.intakePromised,
                      onFailure: { model.error = $0 }, onDragPresence: { dropping = $0 }, onDropAccepted: { dropping = false }) {
            VStack(spacing: 0) {
                if model.items.isEmpty { empty }
                else { list }
                if model.queryFailed {
                    Button(model.ui("Mac.Workspace.Retry"), systemImage: "arrow.clockwise", action: model.refresh).padding(8)
                } else if model.hasMoreItems {
                    Button(model.ui("ReleaseHistoryLoadMore"), systemImage: "chevron.down", action: model.loadMore).disabled(model.loadingItems).padding(8)
                }
            }
            .padding(.horizontal, model.items.isEmpty ? 28 : 20)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .overlay {
                if dropping {
                    RoundedRectangle(cornerRadius: 14)
                        .strokeBorder(Color.accentColor, style: StrokeStyle(lineWidth: 2, dash: [6, 4]))
                        .background(Color.accentColor.opacity(0.05), in: RoundedRectangle(cornerRadius: 14))
                        .padding(.horizontal, 18).allowsHitTesting(false)
                }
            }
        }
    }

    private var list: some View {
        ScrollViewReader { reader in
            rows.onChange(of: projection.visible.first?.id) { _, first in
                // AppKit can retain the previous first row's offset when a
                // capture arrives, even if both rows fit in the viewport.
                guard atTop, let first else { return }
                reader.scrollTo(first, anchor: .top)
            }
        }
    }

    private var rows: some View {
        List(selection: $model.selection) {
            ForEach(projection.visible) { item in
                WorkspaceItemRow(item: item, model: model, isHeader: projection.headers.contains(item.id))
                    .tag(item.id)
                    .contextMenu { WorkspaceItemMenu(item: item, model: model, useSelection: true) }
                    .onTapGesture(count: 2) { model.open(item) }
                    .nativeDragRegion(item.id, space: "workspace-file-drag")
                    .listRowInsets(EdgeInsets())
                    .listRowSeparator(.hidden)
            }
        }
        .listStyle(.inset).scrollContentBackground(.hidden)
        .defaultScrollAnchor(.top, for: .alignment)
        .onScrollGeometryChange(for: ListPosition.self) { geometry in
            let scrollable = geometry.contentSize.height > geometry.containerSize.height
            return ListPosition(atTop: !scrollable || geometry.visibleRect.minY <= 1,
                                nearEnd: scrollable && geometry.visibleRect.maxY + 260 >= geometry.contentSize.height)
        } action: { _, position in
            atTop = position.atTop
            if position.nearEnd && model.hasMoreItems && !model.queryFailed { model.loadMore() }
        }
        .nativeDragSource(space: "workspace-file-drag", prepare: { id in
            try await model.prepareNativeDrag(id, rows: projection.visible, useSelection: true)
        }, failure: { model.error = $0 })
        .focused($listFocused)
        .onChange(of: model.listFocusRequest) { listFocused = true }
        .onDeleteCommand { model.requestRemoval(model.selected) }
        .onKeyPress(.return) {
            guard let item = model.selected.first else { return .ignored }
            model.open(item); return .handled
        }
        .onKeyPress(.space) {
            guard let item = model.selected.first else { return .ignored }
            model.preview(item); return .handled
        }
        .onKeyPress(.escape) {
            if !model.search.isEmpty { model.search = ""; return .handled }
            if !model.selection.isEmpty { model.selection.removeAll(); return .handled }
            return .ignored
        }
        .background(WorkspaceKeyboard(model: model, focused: listFocused))
        .accessibilityIdentifier("workspace-items")
    }

    @ViewBuilder private var empty: some View {
        let page = model.section.capitalized
        if model.loadingItems || !model.ready { ProgressView() }
        else if model.queryFailed {
            ContentUnavailableView(model.ui("SearchUnavailable"), systemImage: "exclamationmark.triangle")
        } else if model.isSearching || model.hasFilters {
            ContentUnavailableView {
                Label(model.ui("SearchNoMatches"), systemImage: "magnifyingglass")
            } actions: {
                Button(model.ui("Mac.Workspace.ClearFilters"), systemImage: "eraser") {
                    model.search = ""
                    model.clearFilters()
                }
            }
        } else {
            let symbol = switch page {
            case "Pinned": "pin"
            case "Clipboard": "clipboard"
            case "Recent": "clock"
            default: "tray"
            }
            ContentUnavailableView(model.ui(page == "Recent" ? "ItemSourceRecent" : "Empty" + page + "Title"),
                                   systemImage: symbol,
                                   description: Text(model.ui(page == "Recent" ? "Mac.Workspace.RecentDescription" : "Empty" + page + "Description")))
        }
    }
}

private struct WorkspaceFooter: View {
    @Bindable var model: WorkspaceModel
    var body: some View {
        HStack(spacing: 12) {
            filters
            if model.hasFilters {
                Button(model.ui("Mac.Workspace.ClearFilters"), systemImage: "eraser", action: model.clearFilters).buttonStyle(.link)
            }
            if !model.selection.isEmpty {
                Text(model.ui("Mac.Workspace.Selected", String(model.selection.count))).foregroundStyle(.secondary).lineLimit(1)
            }
            if model.loadingItems && !model.items.isEmpty { ProgressView().controlSize(.small) }
            Spacer(minLength: 0)
            if model.section == "clipboard" {
                Menu {
                    Button(model.ui("ClearLastHourButton.Content"), systemImage: "clock.arrow.circlepath") { model.requestClipboardClear(.lastHour) }
                    Button(model.ui("ClearTodayButton.Content"), systemImage: "calendar") { model.requestClipboardClear(.today) }
                    Button(model.ui("ClearAllButton.Content"), systemImage: "trash") { model.requestClipboardClear(.all) }
                } label: { Label(model.ui("ClearConfirmButton"), systemImage: "trash") }
                .fixedSize().accessibilityIdentifier("workspace-clear-history")
            }
        }.padding(.horizontal, 28).padding(.vertical, 12)
    }

    private var filters: some View {
        Menu {
            Picker(model.ui("Mac.Workspace.Source"), selection: $model.sourceFilter) {
                Text(model.ui("Mac.Workspace.DefaultSource")).tag(ItemSource?.none)
                Text(model.ui("ItemSourceSpace")).tag(Optional(ItemSource.space))
                Text(model.ui("ItemSourceClipboard")).tag(Optional(ItemSource.clipboard))
                Text(model.ui("ItemSourceRecent")).tag(Optional(ItemSource.recent))
            }
            Picker(model.ui("Mac.Workspace.Type"), selection: $model.kindFilter) {
                Text(model.ui("RetrievalAll.Content")).tag(ItemKind?.none)
                ForEach(ItemKind.allCases, id: \.self) { Text(model.ui($0.labelResource)).tag(Optional($0)) }
            }
            Picker(model.ui("Mac.Workspace.Status"), selection: $model.statusFilter) {
                Text(model.ui("RetrievalAll.Content")).tag(ItemStatus?.none)
                ForEach(ItemStatus.allCases, id: \.self) { status in
                    Text(model.ui(status == .available ? "ItemStatusCurrent" : "ItemStatus" + String(describing: status).capitalized))
                        .tag(Optional(status))
                }
            }
            if model.section != "pinned" || model.isSearching { Toggle(model.ui("NavPinned.Content"), isOn: $model.pinnedFilter) }
            Divider()
            Button(model.ui("Mac.Workspace.ClearFilters"), systemImage: "eraser", action: model.clearFilters)
        } label: {
            Label(model.ui("Mac.Workspace.Filters"), systemImage: model.hasFilters ? "line.3.horizontal.decrease.circle.fill" : "line.3.horizontal.decrease.circle")
        }.fixedSize().accessibilityIdentifier("workspace-filters")
    }


}

private struct WorkspaceMessage: View {
    let model: WorkspaceModel
    var body: some View {
        if let message = model.error ?? model.status {
            HStack(alignment: .top) {
                Image(systemName: model.error == nil ? "checkmark.circle" : "exclamationmark.triangle").accessibilityHidden(true)
                Text(message).lineLimit(5).textSelection(.enabled).help(message)
                Spacer()
                Button(model.ui("CommonClose"), systemImage: "xmark") { model.error = nil; model.status = nil }
                    .buttonStyle(.borderless).labelStyle(.iconOnly).help(model.ui("CommonClose"))
            }
            .padding().background(.regularMaterial, in: RoundedRectangle(cornerRadius: 12)).padding()
            .accessibilityIdentifier(model.error == nil ? "workspace-status" : "statusError")
            .task(id: message) {
                guard model.error == nil else { return }
                do { try await Task.sleep(for: .seconds(3)); if model.status == message { model.status = nil } }
                catch { }
            }
        }
    }
}
