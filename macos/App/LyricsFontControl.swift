import SwiftUI
import DropSpaceCore

/// Keep the preview responsive while a previous app settings transaction is
/// persisting. An invalid edit never replaces the last valid font size.
struct LyricsFontControl: View {
    let model: WorkspaceModel
    @State private var draft: Double
    @State private var text = ""
    @State private var invalid = false
    @State private var restored = false
    @State private var pending = false
    @State private var editingSlider = false
    @State private var timer: Task<Void, Never>?
    @FocusState private var editingText: Bool

    init(model: WorkspaceModel) {
        self.model = model
        _draft = State(initialValue: model.settings.lyrics.fontSize)
    }
    private var locale: Locale { Locale(identifier: model.ui.language) }
    private var formatted: String { draft.formatted(.number.precision(.fractionLength(0...15)).locale(locale)) }
    var body: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Slider(value: controlBinding(get: { draft }, set: { select(($0 * 10).rounded() / 10) }),
                           in: 12...28, step: 0.1, onEditingChanged: { editing in
                        editingSlider = editing
                        if !editing { flush() }
                    }) { Text(model.ui("LyricsFontSize")) }
                    .accessibilityValue(formatted).accessibilityIdentifier("LyricsFontSizeSlider")
                    .help(model.ui("LyricsFontSizeKeyboardHelp"))
                    .onKeyPress(keys: [.pageUp, .pageDown]) { press in
                        select(min(28, max(12, draft + (press.key == .pageUp ? 1 : -1))))
                        return .handled
                    }
                    TextField(model.ui("LyricsFontSizeNumber"), text: controlBinding(get: { text }, set: edit))
                        .frame(width: 76).focused($editingText)
                        .onSubmit { finishText() }
                        .onExitCommand { restored = false; invalid = false; text = formatted; editingText = false }
                        .accessibilityIdentifier("lyrics-font-size")
                    ViewThatFits(in: .horizontal) {
                        resetButton.fixedSize()
                        resetButton.labelStyle(.iconOnly)
                    }
                }
                Text(model.ui("LyricsOriginalFontPreview")).font(.system(size: draft, weight: .semibold))
                Text(model.ui("LyricsTranslationFontPreview")).font(.system(size: draft * 0.875)).foregroundStyle(.secondary)
                Text(model.ui(invalid ? "LyricsFontSizeInvalid" : restored ? "LyricsFontSizeRestored" : "LyricsFontSizeHelp"))
                    .font(.caption).foregroundStyle(invalid || restored ? Color.orange : Color.secondary)
            }
        }
        .onAppear { text = formatted }
        .onChange(of: editingText) { _, editing in if !editing { finishText() } }
        .onChange(of: model.settings.lyrics.fontSize) { _, size in
            if !pending && !editingText && !editingSlider { draft = size; text = formatted }
        }
        .onChange(of: model.ui.language) { _, _ in text = formatted; invalid = false; restored = false }
        .onDisappear { flush() }
    }
    private var resetButton: some View {
        Button(model.ui("LyricsResetFonts"), systemImage: "arrow.counterclockwise") { select(16); flush() }
            .help(model.ui("LyricsResetFonts"))
            .accessibilityIdentifier("LyricsFontSizeReset")
    }
    private func edit(_ input: String) {
        text = input; restored = false
        let raw = input.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: locale.decimalSeparator ?? ".", with: ".")
        guard raw.range(of: #"^\+?[0-9]+(\.[0-9]*)?$"#, options: .regularExpression) != nil,
              let value = Double(raw), (12...28).contains(value) else { invalid = true; return }
        select(value, typing: true)
    }
    private func select(_ value: Double, typing: Bool = false) {
        invalid = false; restored = false; draft = value; pending = true
        if !typing { text = formatted }
        timer?.cancel()
        timer = Task {
            do { try await Task.sleep(for: .milliseconds(350)) } catch { return }
            flush()
        }
    }
    private func finishText() {
        if invalid { restored = true }
        invalid = false; text = formatted
        flush()
    }
    private func flush() {
        timer?.cancel(); timer = nil
        guard pending else { return }
        pending = false
        let value = draft
        if model.settings.lyrics.fontSize != value { model.update { $0.lyrics.fontSize = value } }
    }
}
