import AppKit
import SwiftUI
import DropSpaceCore

struct SettingsNavigation: NSViewRepresentable {
    let model: WorkspaceModel
    let categories: [String]
    @Binding var selection: String

    static func adjacent(to page: String, in pages: [String], backwards: Bool) -> String {
        guard let index = pages.firstIndex(of: page) else { return pages.first ?? page }
        return pages[(index + (backwards ? pages.count - 1 : 1)) % pages.count]
    }
    private func title(_ category: String) -> String {
        switch category {
        case "Agents": model.ui("AgentConnectionsTitle")
        case "Relay": model.ui("RelayTitle")
        case "DLC": model.ui("SettingsPageDlc")
        default: model.ui("SettingsPage" + category)
        }
    }
    struct Tab: Equatable {
        let id: String
        let title: String
        let symbol: String
        var identifier: NSToolbarItem.Identifier { .init("settings-tab-" + id) }
    }

    private func tab(_ category: String) -> Tab {
        let symbol = switch category {
        case "Island": "capsule.fill"
        case "Shortcuts": "keyboard"
        case "Relay": "folder.badge.plus"
        case "Agents": "curlybraces"
        case "Widgets": "square.grid.2x2"
        case "DLC": "shippingbox"
        case "Downloads": "arrow.down.circle"
        case "SystemActivities": "bell"
        case "Devices": "desktopcomputer"
        case "Updates": "arrow.triangle.2.circlepath"
        case "About": "info.circle"
        default: "gearshape"
        }
        return Tab(id: category, title: title(category), symbol: symbol)
    }

    func makeNSView(context: Context) -> Host { Host(frame: .zero) }

    func updateNSView(_ host: Host, context: Context) {
        let binding = $selection
        host.select = { binding.wrappedValue = $0 }
        host.configure(categories.map { tab($0) }, selection: selection)
    }

    // Let AppKit measure translated labels, route keyboard and VoiceOver
    // actions, and move lower-priority items into the native overflow menu.
    final class Host: NSView, NSToolbarDelegate {
        private var tabs: [Tab] = []
        private var selected = ""
        private var bar: NSToolbar?
        var select: ((String) -> Void)?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window == nil { bar = nil }
            else { install() }
        }

        func configure(_ tabs: [Tab], selection: String) {
            let rebuild = self.tabs != tabs
            self.tabs = tabs
            selected = selection
            if rebuild || window?.toolbar !== bar { install() }
            else { highlight() }
        }

        private func install() {
            guard let window, !tabs.isEmpty else { return }
            let toolbar = NSToolbar(identifier: "DropSpace.Settings")
            toolbar.delegate = self
            toolbar.displayMode = .iconAndLabel
            toolbar.allowsUserCustomization = false
            window.toolbarStyle = .preference
            bar = toolbar
            window.toolbar = toolbar
            highlight()
        }

        private func highlight() {
            guard let bar, let tab = tabs.first(where: { $0.id == selected }) else { return }
            for item in bar.items {
                item.visibilityPriority = item.itemIdentifier == tab.identifier ? .high : .standard
            }
            bar.selectedItemIdentifier = tab.identifier
        }

        func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { tabs.map(\.identifier) }
        func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { tabs.map(\.identifier) }
        func toolbarSelectableItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] { tabs.map(\.identifier) }

        func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier id: NSToolbarItem.Identifier,
                     willBeInsertedIntoToolbar flag: Bool) -> NSToolbarItem? {
            guard let tab = tabs.first(where: { $0.identifier == id }) else { return nil }
            let item = NSToolbarItem(itemIdentifier: id)
            item.label = tab.title
            item.toolTip = tab.title
            item.image = NSImage(systemSymbolName: tab.symbol, accessibilityDescription: tab.title)
            item.target = self
            item.action = #selector(choose(_:))
            return item
        }

        @objc private func choose(_ sender: NSToolbarItem) {
            if let tab = tabs.first(where: { $0.identifier == sender.itemIdentifier }) { select?(tab.id) }
        }
    }
}

/// The workspace can also report a list of failed file imports. Keep the
/// settings controls reachable even when that list is taller than the window.
struct SettingsError: View {
    let model: WorkspaceModel
    var body: some View {
        if let error = model.error {
            HStack(alignment: .top, spacing: 8) {
                Label {
                    Text(error).lineLimit(4).textSelection(.enabled).help(error)
                } icon: {
                    Image(systemName: "exclamationmark.triangle")
                }.foregroundStyle(.red)
                Spacer(minLength: 4)
                Button(model.ui("CommonClose"), systemImage: "xmark") { model.error = nil }
                    .labelStyle(.iconOnly).buttonStyle(.borderless)
                    .help(model.ui("CommonClose"))
            }
            .padding(.vertical, 8).accessibilityIdentifier("settings-error")
        }
    }
}

struct SettingsCard<Content: View>: View {
    @ViewBuilder let content: () -> Content
    var body: some View {
        content().padding(.horizontal, 14).padding(.vertical, 10).frame(maxWidth: .infinity, alignment: .leading)
            .background(.quaternary.opacity(0.45), in: RoundedRectangle(cornerRadius: 8))
            .overlay { RoundedRectangle(cornerRadius: 8).stroke(.primary.opacity(0.08), lineWidth: 1) }
    }
}
struct SettingsRow<Content: View>: View {
    let title: String
    @ViewBuilder let control: () -> Content
    var body: some View {
        SettingsCard { HStack(spacing: 20) { Text(title).frame(maxWidth: .infinity, alignment: .leading); control().labelsHidden() } }
    }
}
struct SettingsGroup<Content: View>: View {
    let title: String
    @ViewBuilder let content: () -> Content
    init(_ title: String, @ViewBuilder content: @escaping () -> Content) { self.title = title; self.content = content }
    var body: some View {
        VStack(alignment: .leading, spacing: 10) { Text(title).font(.system(size: 20, weight: .semibold)).padding(.top, 12).padding(.bottom, 4); content() }
    }
}

/// Windows SettingsForm's 350ms edit coalescing and a stable numeric readout. Saving
/// never disables a captured slider or replaces a newer local drag with a prior
/// completed transaction; blur, release and navigation flush the pending value.
struct SettingsValueSlider: View {
    let title: String
    let model: WorkspaceModel
    let read: (AppSettings) -> Double
    let write: (inout AppSettings, Double) -> Void
    let range: ClosedRange<Double>
    let step: Double
    let logarithmic: Bool
    let accept: (Double) -> Bool
    let format: (Double) -> String
    @State private var draft: Double
    @State private var editing = false
    @State private var pending = false
    @State private var writes = SettingWrites<Double>()
    @State private var delay: Task<Void, Never>?
    @FocusState private var focused: Bool
    init(title: String, model: WorkspaceModel, key: WritableKeyPath<AppSettings, Double>, range: ClosedRange<Double>, step: Double, format: @escaping (Double) -> String) {
        self.init(title: title, model: model, read: { $0[keyPath: key] }, write: { $0[keyPath: key] = $1 },
                  range: range, step: step, format: format)
    }
    init(title: String, model: WorkspaceModel, read: @escaping (AppSettings) -> Double,
         write: @escaping (inout AppSettings, Double) -> Void, range: ClosedRange<Double>, step: Double, logarithmic: Bool = false,
         accept: @escaping (Double) -> Bool = { _ in true }, format: @escaping (Double) -> String) {
        self.accept = accept
        self.title = title; self.model = model; self.read = read; self.write = write
        self.range = range; self.step = step; self.logarithmic = logarithmic; self.format = format
        _draft = State(initialValue: read(model.settings))
    }
    var body: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 4) {
                Text(title)
                HStack(spacing: 12) {
                    // A discrete macOS Slider draws a tick for every permitted
                    // value, even on the thousand-item scale. Quantize in queue.
                    Slider(value: controlBinding(get: { logarithmic ? log2(max(1, draft)) : draft },
                                                 set: { queue(logarithmic ? exp2($0) : $0) }),
                           in: sliderRange, onEditingChanged: edit)
                        .onKeyPress(keys: [.leftArrow, .rightArrow, .upArrow, .downArrow], phases: [.down, .repeat]) { press in
                            let increment = press.key == .rightArrow || press.key == .upArrow
                            queue(draft + (increment ? step : -step))
                            return .handled
                        }
                        .focused($focused)
                        .accessibilityLabel(title).accessibilityValue(format(draft))
                        .accessibilityAdjustableAction { direction in
                            switch direction {
                            case .increment: queue(draft + step)
                            case .decrement: queue(draft - step)
                            @unknown default: break
                            }
                        }
                    Text(format(draft)).monospacedDigit()
                        .frame(minWidth: 80, alignment: .trailing).help(format(draft))
                }
            }
        }.onChange(of: read(model.settings)) { _, value in
            if !editing && !pending && writes.submitted == nil { draft = value }
        }
            .onChange(of: focused) { _, value in if !value { editing = false; flush() } }
            .onDisappear { flush() }
    }
    private var sliderRange: ClosedRange<Double> {
        logarithmic ? log2(range.lowerBound)...log2(range.upperBound) : range
    }
    private func edit(_ value: Bool) {
        editing = value
        if !value { flush() }
    }
    private func queue(_ value: Double) {
        let next = min(range.upperBound, max(range.lowerBound, (value / step).rounded() * step))
        guard next != draft else { return }
        draft = next; pending = true
        delay?.cancel(); delay = Task { do { try await Task.sleep(for: .milliseconds(350)) } catch { return }; flush() }
    }
    private func flush() {
        delay?.cancel(); delay = nil
        let last = writes.submitted ?? read(model.settings)
        guard pending else { if !editing { draft = last }; return }
        pending = false
        guard draft != last, accept(draft) else { draft = last; return }
        writes.commit(draft, model: model, write: write) {
            if !editing && !pending { draft = read(model.settings) }
        }
    }
}
