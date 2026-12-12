import SwiftUI
import Accessibility
import AppKit
import DropSpaceCore

/// Execute each gesture against the last committed placement. Repeating an arrow
/// while the previous write is pending must produce another one-cell movement.
@MainActor @Observable private final class WidgetEdits {
    typealias Change = (inout WidgetLayout) -> Bool
    var selected: WidgetID?
    private(set) var undo: WidgetLayout?
    private(set) var pending = 0
    private(set) var noRoom = false
    private var revision = 0
    @ObservationIgnored private var tail: Task<Void, Never>?

    func select(_ id: WidgetID?) {
        revision += 1
        noRoom = false
        selected = id
    }
    func enqueue(_ model: WorkspaceModel, id: WidgetID? = nil, undoing: Bool = false, _ change: @escaping Change) {
        select(id)
        pending += 1
        let previous = tail, intent = revision
        tail = Task {
            await previous?.value
            defer { pending -= 1 }
            guard !model.isQuitting else { return }
            let current = model.settings.widgets.layout
            var next = current
            guard change(&next) else {
                if revision == intent { noRoom = true }
                return
            }
            guard next != current else { return }
            await model.update { $0.widgets.layout = next }.value
            guard model.settings.widgets.layout == next else { return }
            undo = undoing ? nil : current
            if intent == revision, !next.expanded.contains(where: { $0.id == selected }) { selected = nil }
        }
    }
    func undoLast(_ model: WorkspaceModel) {
        guard let undo, pending == 0 else { return }
        enqueue(model, undoing: true) { $0 = undo; return true }
    }
}

struct WidgetEditor: View {
    let model: WorkspaceModel
    @State private var edits = WidgetEdits()
    @State private var board = CGRect.zero
    @State private var library = CGRect.zero
    @State private var width: CGFloat = 640
    @FocusState private var focused: WidgetID?
    @GestureState private var drag: Drag?
    @Namespace private var space
    init(model: WorkspaceModel) { self.model = model }
    private let gap: CGFloat = 6
    private var layout: WidgetLayout { model.settings.widgets.layout }
    private var xStep: CGFloat { max(24, (width + gap) / 8) }
    private var yStep: CGFloat { min(xStep, 70) }
    private var selected: WidgetPlacement? { layout.expanded.first { $0.id == edits.selected } }
    private struct Drag {
        let item: WidgetPlacement
        let value: DragGesture.Value
        let fromLibrary: Bool
    }
    var body: some View {
        SettingsRow(title: model.ui("WidgetsEnabled")) {
            Toggle(model.ui("WidgetsEnabled"), isOn: controlBinding(get: { model.settings.widgets.enabled }, set: { enabled in
                model.update { $0.widgets.enabled = enabled }
            })).toggleStyle(.switch)
        }
        VStack(alignment: .leading, spacing: 12) {
            Text(model.ui("WidgetsExpandedMode")).font(.title3.weight(.semibold))
            Text(model.ui("Mac.Widget.EditHelp")).font(.callout).foregroundStyle(.secondary)
            if edits.noRoom {
                Text(model.ui("WidgetNoRoom")).foregroundStyle(.red)
                    .onAppear { AccessibilityNotification.Announcement(model.ui("WidgetNoRoom")).post() }
            }
            grid(layout.expanded, isLibrary: false)
            selectionControls
            Text(model.ui("WidgetLibrary")).font(.title3.weight(.semibold))
            grid(layout.library, isLibrary: true)
            Button(model.ui("WidgetsReset"), systemImage: "arrow.counterclockwise") {
                edits.enqueue(model) { $0 = .default; return true }
            }.accessibilityIdentifier("widgets-reset")
        }
        .coordinateSpace(name: space)
        .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
        SettingsGroup(model.ui("WidgetsCompactMode")) {
            Text(model.ui("WidgetsCompactHelp")).font(.callout).foregroundStyle(.secondary)
            HStack {
                ForEach(0..<3, id: \.self) { index in
                    Picker(model.ui(["WidgetLeft", "WidgetCenter", "Mac.WidgetRight"][index]),
                           selection: controlBinding(get: { layout.compact[index] }, set: { id in
                        edits.enqueue(model) { $0.setCompact(id, at: index); return true }
                    })) {
                        Text(model.ui("WidgetNone")).tag(nil as WidgetID?)
                        ForEach([WidgetID.clock, .resourceUsage], id: \.self) { id in
                            Label(model.ui(id.titleKey), systemImage: id.symbol).tag(Optional(id))
                        }
                    }.accessibilityIdentifier("widgets-compact-\(index)")
                }
            }
        }
    }

    private func grid(_ items: [WidgetPlacement], isLibrary: Bool) -> some View {
        let coordinate = space
        let rows = max(4, items.map { $0.row + $0.size.rows }.max() ?? 0)
        return ZStack(alignment: .topLeading) {
            ForEach(0..<(8 * rows), id: \.self) { index in
                RoundedRectangle(cornerRadius: 8).stroke(.secondary.opacity(0.18))
                    .frame(width: xStep - gap, height: yStep - gap)
                    .offset(x: CGFloat(index % 8) * xStep, y: CGFloat(index / 8) * yStep)
            }
            ForEach(items) { item in
                tile(item, inLibrary: isLibrary)
            }
            if !isLibrary, let drag, let target = proposal(drag), target.valid {
                RoundedRectangle(cornerRadius: 8).fill(.tint.opacity(0.16))
                    .overlay { RoundedRectangle(cornerRadius: 8).stroke(.tint, lineWidth: 2) }
                    .frame(width: xStep * CGFloat(target.size.columns) - gap, height: yStep * CGFloat(target.size.rows) - gap)
                    .offset(x: CGFloat(target.column) * xStep, y: CGFloat(target.row) * yStep)
                    .allowsHitTesting(false)
            }
            if isLibrary, let drag, !drag.fromLibrary, library.contains(drag.value.location) {
                RoundedRectangle(cornerRadius: 10).fill(.secondary.opacity(0.15))
                    .overlay { Label(model.ui("WidgetRemove"), systemImage: "minus.circle").padding(10).background(.regularMaterial, in: Capsule()) }
                    .allowsHitTesting(false)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .frame(height: yStep * CGFloat(rows) - gap, alignment: .top)
        .onGeometryChange(for: CGRect.self) { $0.frame(in: .named(coordinate)) } action: {
            if isLibrary { library = $0 } else { board = $0 }
        }
        .zIndex(drag?.fromLibrary == isLibrary ? 1 : 0)
    }
    private func tile(_ item: WidgetPlacement, inLibrary: Bool) -> some View {
        let id = item.id
        let title = model.ui(id.titleKey)
        let active = edits.selected == id && !inLibrary
        let moving = drag?.item.id == id
        let delta = moving ? (drag?.value.translation ?? .zero) : .zero
        let location = "\(model.ui("WidgetColumn")) \(item.column + 1), \(model.ui("WidgetRow")) \(item.row + 1)"
        return Button {
            if inLibrary {
                edits.enqueue(model, id: id) { $0.place(id, column: 0, row: 0, exact: false) }
            } else {
                edits.select(id)
                focused = id
            }
        } label: {
            VStack(spacing: 4) {
                Image(systemName: id.symbol).font(.system(size: 18)).accessibilityHidden(true)
                Text(title).font(.system(size: 12, weight: active ? .semibold : .regular))
                    .lineLimit(2).minimumScaleFactor(0.72).multilineTextAlignment(.center)
            }
            .padding(4)
            .frame(width: xStep * CGFloat(item.size.columns) - gap, height: yStep * CGFloat(item.size.rows) - gap)
            .background(active ? Color.accentColor.opacity(0.15) : Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 8))
            .overlay { RoundedRectangle(cornerRadius: 8).stroke(active ? Color.accentColor : .secondary.opacity(0.25), lineWidth: active ? 2 : 1) }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focused($focused, equals: id)
        .accessibilityLabel(title).accessibilityValue(inLibrary ? model.ui("WidgetAdd") : location)
        .accessibilityAddTraits(active ? .isSelected : [])
        .accessibilityIdentifier("widgets-" + (inLibrary ? "library-" : "placement-") + id.rawValue)
        .help(title + " · " + (inLibrary ? model.ui("WidgetAdd") : model.ui("WidgetMove") + " ← ↑ → ↓"))
        .onKeyPress(keys: [.leftArrow, .rightArrow, .upArrow, .downArrow, .delete], phases: [.down, .repeat]) { press in
            guard !inLibrary, press.modifiers.intersection([.command, .control, .option, .shift]).isEmpty else { return .ignored }
            if press.key == .delete { remove(id); return .handled }
            let dx = press.key == .leftArrow ? -1 : press.key == .rightArrow ? 1 : 0
            let dy = press.key == .upArrow ? -1 : press.key == .downArrow ? 1 : 0
            move(id, dx: dx, dy: dy)
            return .handled
        }
        .highPriorityGesture(DragGesture(minimumDistance: 6, coordinateSpace: .named(space))
            .updating($drag) { value, state, _ in state = Drag(item: item, value: value, fromLibrary: inLibrary) }
            .onEnded { drop(Drag(item: item, value: $0, fromLibrary: inLibrary)) })
        .opacity(moving ? 0.7 : 1)
        .offset(x: CGFloat(item.column) * xStep + delta.width, y: CGFloat(item.row) * yStep + delta.height)
        .zIndex(moving ? 2 : 0)
    }
    private var selectionControls: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 12) {
                if let item = selected {
                    Text(model.ui(item.id.titleKey)).lineLimit(1)
                    sizeControl(item)
                } else { Text(model.ui("WidgetSelect")).foregroundStyle(.secondary) }
                Spacer()
                Button(model.ui("WidgetRemove"), systemImage: "minus.circle") { if let selected { remove(selected.id) } }
                    .disabled(selected == nil)
                Button(model.ui("WidgetUndo"), systemImage: "arrow.uturn.backward") { edits.undoLast(model) }
                    .disabled(edits.undo == nil || edits.pending != 0)
            }.frame(minHeight: 34)
            if let item = selected {
                HStack(spacing: 20) {
                    Stepper("\(model.ui("WidgetColumn")) \(item.column + 1)",
                            onIncrement: { move(item.id, dx: 1, dy: 0) }, onDecrement: { move(item.id, dx: -1, dy: 0) })
                    Stepper("\(model.ui("WidgetRow")) \(item.row + 1)",
                            onIncrement: { move(item.id, dx: 0, dy: 1) }, onDecrement: { move(item.id, dx: 0, dy: -1) })
                }.fixedSize()
            }
        }
    }
    @ViewBuilder private func sizeControl(_ item: WidgetPlacement) -> some View {
        if item.id.sizes.count > 1 {
            Picker(model.ui("WidgetSize"), selection: controlBinding(get: { item.size }, set: { size in
                edits.enqueue(model, id: item.id) { $0.resize(item.id, to: size) }
            })) {
                ForEach(item.id.sizes, id: \.self) { size in
                    sizeLabel(size).tag(size)
                }
            }
            .pickerStyle(.segmented).labelsHidden().fixedSize()
            .accessibilityIdentifier("widgets-size-" + item.id.rawValue)
        } else {
            sizeLabel(item.size).foregroundStyle(.secondary)
        }
    }
    private func sizeLabel(_ size: WidgetSize) -> some View {
        let dimensions = "\(size.columns) × \(size.rows)"
        let symbol = size.rows > 1 ? "square.grid.2x2" : size.columns > 1 ? "rectangle" : "square"
        let description = model.ui("WidgetSize") + " " + dimensions
        return Label(dimensions, systemImage: symbol).accessibilityLabel(description).help(description)
    }
    private func move(_ id: WidgetID, dx: Int, dy: Int) {
        edits.enqueue(model, id: id) { layout in
            guard let item = layout.expanded.first(where: { $0.id == id }) else { return true }
            return layout.place(id, column: item.column + dx, row: item.row + dy)
        }
    }
    private func remove(_ id: WidgetID) {
        edits.enqueue(model, id: id) { $0.expanded.removeAll { $0.id == id }; return true }
    }
    private func target(_ drag: Drag) -> (column: Int, row: Int) {
        let point = drag.value.location
        if drag.fromLibrary { return (Int((point.x - board.minX) / xStep), Int((point.y - board.minY) / yStep)) }
        return (drag.item.column + Int((drag.value.translation.width / xStep).rounded()),
                drag.item.row + Int((drag.value.translation.height / yStep).rounded()))
    }
    private func proposal(_ drag: Drag) -> WidgetPlacement? {
        guard board.contains(drag.value.location) else { return nil }
        let destination = target(drag)
        var next = layout
        guard next.place(drag.item.id, column: destination.column, row: destination.row) else { return nil }
        return next.expanded.first { $0.id == drag.item.id }
    }
    private func drop(_ drag: Drag) {
        let id = drag.item.id
        if !drag.fromLibrary && library.contains(drag.value.location) { remove(id); return }
        guard board.contains(drag.value.location) else { return }
        let destination = target(drag)
        edits.enqueue(model, id: id) { $0.place(id, column: destination.column, row: destination.row) }
    }
}
