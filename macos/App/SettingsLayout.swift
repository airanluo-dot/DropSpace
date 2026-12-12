import AppKit
import SwiftUI
import DropSpaceCore

struct SettingsNavigation: View {
    let model: WorkspaceModel
    let categories: [String]
    @Binding var selection: String
    @FocusState private var focused: String?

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
    private struct Tab: Identifiable {
        let id: String
        let title: String
        let width: CGFloat
    }
    private func layout(in width: CGFloat) -> [Tab] {
        let tabs = categories.map { category in
            let name = title(category)
            let size = (name as NSString).size(withAttributes: [.font: NSFont.systemFont(ofSize: NSFont.systemFontSize)])
            return Tab(id: category, title: name, width: ceil(size.width) + 24)
        }
        // Different title lengths need different widths. A native button toggle
        // keeps all twelve Chinese tabs visible at 820 pt without truncating
        // longer languages or moving the active page into the overflow menu.
        if tabs.reduce(CGFloat(0), { $0 + $1.width }) <= width { return tabs }
        guard let active = tabs.first(where: { $0.id == selection }) else { return [] }
        var remaining = width - active.width - 60
        var visible = [selection]
        for tab in tabs where tab.id != selection {
            guard tab.width <= remaining else { break }
            remaining -= tab.width
            visible.append(tab.id)
        }
        return tabs.filter { visible.contains($0.id) }
    }
    var body: some View {
        GeometryReader { geometry in
            let tabs = layout(in: geometry.size.width)
            let visible = tabs.map(\.id)
            let overflow = categories.filter { !visible.contains($0) }
            HStack(spacing: 0) {
                ForEach(tabs) { tab in
                    let category = tab.id
                    Toggle(isOn: controlBinding(get: { selection == category }, set: { if $0 { selection = category } })) {
                        Text(tab.title).lineLimit(1).minimumScaleFactor(0.9)
                    }
                    .toggleStyle(.button)
                    .frame(width: tab.width, height: 44)
                    .help(tab.title)
                    .focused($focused, equals: category)
                    .onKeyPress(keys: [.leftArrow, .rightArrow]) { press in
                        guard press.modifiers.intersection([.command, .control, .option, .shift]).isEmpty else { return .ignored }
                        let next = Self.adjacent(to: category, in: categories, backwards: press.key == .leftArrow)
                        selection = next
                        focused = next
                        return .handled
                    }
                    .accessibilityAddTraits(selection == category ? .isSelected : [])
                    .accessibilityIdentifier("settings-tab-" + category)
                }
                if !overflow.isEmpty {
                    Menu {
                        ForEach(overflow, id: \.self) { category in
                            Button(title(category)) { selection = category }
                                .accessibilityIdentifier("settings-tab-" + category)
                        }
                    } label: {
                        Label(model.ui("Mac.SettingsOverflow"), systemImage: "ellipsis.circle")
                            .labelStyle(.iconOnly).frame(width: 36, height: 44)
                    }.menuStyle(.borderlessButton).fixedSize()
                        .accessibilityLabel(model.ui("Mac.SettingsOverflow"))
                        .help(model.ui("Mac.SettingsOverflow"))
                }
                Spacer(minLength: 0)
            }
        }.frame(height: 44).padding(.horizontal, 8)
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
