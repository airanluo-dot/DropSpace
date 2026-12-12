import SwiftUI
import DropSpaceCore

/// Preserve an in-progress draft while an earlier save completes. Return, focus
/// loss and navigation commit. Escape restores the persisted value.
struct SettingTextField: View {
    let title: String
    let model: WorkspaceModel
    let key: WritableKeyPath<AppSettings, String>
    @State private var draft = ""
    @State private var submitted: String?
    @FocusState private var focused: Bool
    private var current: String { model.settings[keyPath: key] }
    var body: some View {
        TextField(title, text: $draft).focused($focused)
            .onAppear { draft = current }
            .onChange(of: current) { _, value in if !focused && submitted == nil { draft = value } }
            .onChange(of: focused) { _, value in if !value { commit() } }
            .onSubmit { commit() }
            .onExitCommand { draft = current; focused = false }
            .onDisappear(perform: commit)
    }
    private func commit() {
        guard draft != (submitted ?? current) else { return }
        let value = draft
        submitted = value
        let task = model.update { $0[keyPath: key] = value }
        Task {
            await task.value
            if submitted == value {
                submitted = nil
                if draft == value { draft = current }
            }
        }
    }
}

struct SettingsNumber: View {
    let title: String
    let current: Int
    let range: ClosedRange<Int>
    let save: @MainActor (Int) async throws -> Void
    @State private var draft = ""
    @State private var submitted: Int?
    @FocusState private var focus: Bool
    var body: some View {
        HStack(spacing: 5) {
            TextField(title, text: $draft).multilineTextAlignment(.trailing)
                .focused($focus).frame(width: 112).textFieldStyle(.roundedBorder)
                .help("\(range.lowerBound)…\(range.upperBound)")
                .onSubmit { commit() }
                .onExitCommand { draft = String(current); focus = false }
                .onChange(of: focus) { _, value in if !value { commit() } }
            Stepper(title, value: controlBinding(get: {
                min(range.upperBound, max(range.lowerBound, Int(draft) ?? current))
            }, set: { draft = String($0); commit() }), in: range)
                .labelsHidden()
        }
        .onAppear { draft = String(current) }
        .onChange(of: current) { _, value in if !focus && submitted == nil { draft = String(value) } }
        .onDisappear(perform: commit)
    }
    private func commit() {
        guard let value = Int(draft), range.contains(value) else { draft = String(current); return }
        guard value != (submitted ?? current) else { return }
        submitted = value
        Task {
            do { try await save(value) }
            catch { if draft == String(value) { draft = String(current) } }
            if submitted == value { submitted = nil }
        }
    }
}
