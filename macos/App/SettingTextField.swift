import SwiftUI
import DropSpaceCore

/// A second edit to the same field must use the first write's result as its
/// baseline. This matters when a user moves back to the original value before
/// the first save finishes. Other controls can keep using the model's queue.
@MainActor final class SettingWrites<Value: Equatable> {
    private(set) var submitted: Value?
    private var tail: Task<Void, Never>?
    private var revision = 0

    func commit(_ value: Value, model: WorkspaceModel, write: @escaping (inout AppSettings, Value) -> Void,
                settled: @escaping () -> Void) {
        guard submitted != value else { return }
        submitted = value
        revision += 1
        let previous = tail, intent = revision
        let first = previous == nil ? model.update { write(&$0, value) } : nil
        tail = Task {
            await previous?.value
            if let first { await first.value }
            else { await model.update { write(&$0, value) }.value }
            guard intent == revision else { return }
            submitted = nil
            tail = nil
            settled()
        }
    }
}

/// Only user edits commit. Losing focus without typing must never restore an
/// old settings snapshot after another window has made a change.
struct SettingTextField: View {
    let title: String
    let model: WorkspaceModel
    let key: WritableKeyPath<AppSettings, String>
    @State private var draft = ""
    @State private var changed = false
    @State private var writes = SettingWrites<String>()
    @FocusState private var focused: Bool
    private var current: String { model.settings[keyPath: key] }
    var body: some View {
        TextField(title, text: controlBinding(get: { draft }, set: { draft = $0; changed = true }))
            .focused($focused)
            .onAppear { draft = current }
            .onChange(of: current) { _, value in if !changed && writes.submitted == nil { draft = value } }
            .onChange(of: focused) { _, value in if !value { commit() } }
            .onSubmit { commit() }
            .onExitCommand { changed = false; draft = writes.submitted ?? current; focused = false }
            .onDisappear(perform: commit)
    }
    private func commit() {
        guard changed else { return }
        changed = false
        guard draft != (writes.submitted ?? current) else { return }
        writes.commit(draft, model: model, write: { $0[keyPath: key] = $1 }) {
            if !changed { draft = current }
        }
    }
}

struct SettingsNumber: View {
    let title: String
    let model: WorkspaceModel
    let key: WritableKeyPath<AppSettings, Int>
    let range: ClosedRange<Int>
    @State private var draft = ""
    @State private var changed = false
    @State private var writes = SettingWrites<Int>()
    @FocusState private var focus: Bool
    private var current: Int { model.settings[keyPath: key] }
    private var parsed: Int? {
        guard let value = Int(draft.trimmingCharacters(in: .whitespaces)), range.contains(value) else { return nil }
        return value
    }
    private var limits: String { "\(range.lowerBound)…\(range.upperBound)" }
    var body: some View {
        VStack(alignment: .trailing, spacing: 4) {
            HStack(spacing: 5) {
                TextField(title, text: controlBinding(get: { draft }, set: { draft = $0; changed = true }))
                    .multilineTextAlignment(.trailing)
                    .focused($focus).frame(width: 112).textFieldStyle(.roundedBorder)
                    .help(limits).accessibilityHint(limits)
                    .onSubmit { if parsed != nil { commit() } }
                    .onExitCommand { restore(); focus = false }
                    .onChange(of: focus) { _, value in if !value { commit() } }
                Stepper(title, value: controlBinding(get: { parsed ?? writes.submitted ?? current },
                    set: { draft = String($0); changed = true; commit() }), in: range)
                    .labelsHidden()
            }
            if changed && parsed == nil {
                Label(limits, systemImage: "exclamationmark.triangle").font(.caption).foregroundStyle(.red)
            }
        }
        .onAppear { draft = String(current) }
        .onChange(of: current) { _, value in if !changed && writes.submitted == nil { draft = String(value) } }
        .onDisappear(perform: commit)
    }
    private func restore() {
        changed = false
        draft = String(writes.submitted ?? current)
    }
    private func commit() {
        guard changed else { return }
        guard let value = parsed, value != (writes.submitted ?? current) else { restore(); return }
        changed = false
        draft = String(value)
        writes.commit(value, model: model, write: { $0[keyPath: key] = $1 }) {
            if !changed { draft = String(current) }
        }
    }
}
