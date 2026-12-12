import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

private struct ShortcutTarget: Identifiable {
    let id: String
    var key: String {
        switch id {
        case "QuickPanel": "ShortcutOpenIsland"
        case "MusicWindow": "ShortcutOpenMusicWindow"
        default: "Shortcut" + id
        }
    }
    var global: Bool { id == "QuickPanel" || id == "MusicWindow" }
    func current(_ settings: AppSettings) -> String {
        switch id {
        case "QuickPanel": settings.quickPanelHotkey
        case "MusicWindow": settings.musicWindowHotkey
        default: settings.shortcut(id)
        }
    }
    func set(_ value: String, on settings: inout AppSettings) {
        switch id {
        case "QuickPanel": settings.quickPanelHotkey = value
        case "MusicWindow": settings.musicWindowHotkey = value
        default: settings.keyboardShortcuts[id] = value
        }
    }
}
struct ShortcutSettings: View {
    let model: WorkspaceModel
    @State private var target: ShortcutTarget?
    @State private var unavailable = Set<String>()
    private let windowActions = ["Space", "Clipboard", "Pinned", "Search", "SearchAlternate", "Settings", "SettingsAlternate", "Undo"]
    private let fixedActions = [
        ("ShortcutItemOpen", "↩"), ("ShortcutItemRemove", "⌫"), ("ShortcutSearchClear", "⎋"),
        ("ShortcutIslandClose", "⎋"), ("ShortcutEditCommit", "↩ / ⎋"), ("Mac.Shortcut.Placement", "← / → / ↑ / ↓"),
        ("ShortcutNavigate", "⇥ / ⇧⇥ / ← / → / ↑ / ↓"), ("ShortcutTextEdit", "⌘A / ⌘C / ⌘X / ⌘V / ⌘Z")
    ]
    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(model.ui("ShortcutGlobal")) {
                editable("QuickPanel")
                editable("MusicWindow")
            }
            SettingsGroup(model.ui("ShortcutMainWindow")) {
                ForEach(windowActions, id: \.self) { id in editable(id) }
            }
            SettingsGroup(model.ui("ShortcutContext")) {
                ForEach(fixedActions, id: \.0) { row in
                    SettingsRow(title: model.ui(row.0)) { Text(row.1).monospacedDigit().foregroundStyle(.secondary) }
                }
            }
        }
        .onAppear(perform: refresh)
        .onChange(of: model.settings.quickPanelHotkey) { _, _ in refresh() }
        .onChange(of: model.settings.musicWindowHotkey) { _, _ in refresh() }
        .sheet(item: $target, onDismiss: refresh) { target in
            ShortcutRecorder(model: model, target: target)
        }
    }
    private func refresh() {
        unavailable = []
        if !model.hotkey.isRegistered { unavailable.insert("QuickPanel") }
        if !model.settings.musicWindowHotkey.isEmpty && !model.musicWindowHotkey.isRegistered { unavailable.insert("MusicWindow") }
    }
    private func editable(_ id: String) -> some View {
        let item = ShortcutTarget(id: id)
        let label = model.ui(item.key)
        let current = Hotkey.parse(item.current(model.settings))?.symbols ?? model.ui("ShortcutUnassigned")
        return SettingsCard {
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text(label)
                    Spacer()
                    Button { target = item } label: { Text(current).frame(minWidth: 134) }
                        .accessibilityIdentifier("Shortcut-" + id)
                        .accessibilityLabel(label)
                        .accessibilityValue(current)
                }
                if unavailable.contains(id) { Text(model.ui("HotkeyUnavailable")).font(.caption).foregroundStyle(.red) }
            }
        }
    }
}

private struct ShortcutRecorder: View {
    let model: WorkspaceModel
    let target: ShortcutTarget
    @Environment(\.dismiss) private var dismiss
    @State private var candidate: String?
    @State private var invalid = false
    @State private var saving = false
    private var title: String {
        guard let candidate else { return model.ui("HotkeyRecordPrompt") }
        return Hotkey.parse(candidate)?.symbols ?? model.ui("ShortcutUnassigned")
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(model.ui(target.key)).font(.title2.bold())
            Text(title).font(.title3).frame(maxWidth: .infinity, minHeight: 65)
                .background(.quaternary, in: RoundedRectangle(cornerRadius: 12))
                .accessibilityIdentifier("shortcut-candidate")
            if invalid { Text(model.ui("HotkeyUnavailable")).foregroundStyle(.red) }
            HStack {
                if target.id == "MusicWindow" {
                    Button(model.ui("HotkeyClearBinding")) { candidate = ""; invalid = false }
                        .accessibilityIdentifier("MusicWindowShortcutClear")
                }
                Spacer()
                Button(model.ui("Cancel")) { dismiss() }.keyboardShortcut(.cancelAction)
                Button(model.ui("HotkeySave"), action: save).keyboardShortcut(.defaultAction)
                    .disabled(candidate == nil || invalid)
            }
        }
        .padding(24).frame(minWidth: 440, idealWidth: 480)
        .background(ShortcutKeyMonitor(record: record))
        .disabled(saving)
        .interactiveDismissDisabled(saving)
        .onAppear(perform: suspend)
        .onDisappear(perform: restore)
    }
    private func suspend() {
        model.hotkey.unregister()
        model.musicWindowHotkey.unregister()
    }
    private func restore() {
        guard !model.isQuitting else { return }
        if !model.hotkey.isRegistered { try? model.hotkey.register(model.settings.quickPanelHotkey) }
        if !model.musicWindowHotkey.isRegistered && !model.settings.musicWindowHotkey.isEmpty {
            try? model.musicWindowHotkey.register(model.settings.musicWindowHotkey)
        }
    }
    private func record(_ event: NSEvent) -> Bool {
        // Leave Tab, Return and Escape to AppKit's focus, save and cancel controls.
        if [36, 48, 53, 76].contains(event.keyCode) { return false }
        if event.isARepeat || saving { return true }
        let flags = event.modifierFlags
        let modifiers = [
            flags.contains(.command) ? "Cmd" : nil, flags.contains(.control) ? "Ctrl" : nil,
            flags.contains(.option) ? "Alt" : nil, flags.contains(.shift) ? "Shift" : nil
        ].compactMap { $0 }
        guard let key = GlobalHotkey.keyCodes.first(where: { $0.value == UInt32(event.keyCode) })?.key,
              let chord = Hotkey.parse((modifiers + [key]).joined(separator: "+")) else {
            candidate = nil
            invalid = true
            return true
        }
        candidate = chord.canonical
        var next = model.settings
        target.set(chord.canonical, on: &next)
        do {
            _ = try next.validated()
            if target.global {
                let probe = GlobalHotkey(identifier: 3)
                defer { probe.stop() }
                try probe.register(chord.canonical)
            }
            invalid = false
        } catch { invalid = true }
        return true
    }
    private func save() {
        guard let candidate, !invalid, !saving else { return }
        saving = true
        Task {
            defer { saving = false }
            do {
                try await model.updateChecked { target.set(candidate, on: &$0) }
                dismiss()
            } catch {
                suspend()
                invalid = true
            }
        }
    }
}

/// Limit the event interception to the actual sheet, even if a different window
/// becomes key. Removing the NSView ends interception independently of dismissal.
private struct ShortcutKeyMonitor: NSViewRepresentable {
    let record: @MainActor (NSEvent) -> Bool
    final class Capture: NSView {
        var record: (@MainActor (NSEvent) -> Bool)?
        var monitor: Any?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            remove()
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                MainActor.assumeIsolated {
                    guard let self, let window = self.window, window.isKeyWindow, event.window === window,
                          self.record?(event) == true else { return event }
                    return nil
                }
            }
        }
        func remove() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
        }
    }
    func makeNSView(context: Context) -> Capture { Capture() }
    func updateNSView(_ view: Capture, context: Context) { view.record = record }
    static func dismantleNSView(_ view: Capture, coordinator: ()) { view.remove() }
}

extension Hotkey {
    var symbols: String {
        let prefix = [("Ctrl", "⌃"), ("Alt", "⌥"), ("Shift", "⇧"), ("Cmd", "⌘")].compactMap {
            modifiers.contains($0.0) ? $0.1 : nil
        }.joined()
        return prefix + (key == "Space" ? "␣" : key)
    }
}
extension Hotkey {
    var equivalent: KeyEquivalent {
        if key == "Space" { return .space }
        if key.hasPrefix("F"), let number = Int(key.dropFirst()), let scalar = UnicodeScalar(0xF704 + number - 1) { return KeyEquivalent(Character(scalar)) }
        return KeyEquivalent(Character(key.lowercased()))
    }
    var eventModifiers: EventModifiers {
        var result: EventModifiers = []
        if modifiers.contains("Cmd") { result.insert(.command) }
        if modifiers.contains("Ctrl") { result.insert(.control) }
        if modifiers.contains("Alt") { result.insert(.option) }
        if modifiers.contains("Shift") { result.insert(.shift) }
        return result
    }
}

extension View {
    func configuredShortcut(_ id: String,model: WorkspaceModel) -> some View {
        let chord = Hotkey.parse(model.settings.shortcut(id))!
        return keyboardShortcut(chord.equivalent,modifiers: chord.eventModifiers)
    }
}
