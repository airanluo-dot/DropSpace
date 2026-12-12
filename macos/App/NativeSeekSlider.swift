import SwiftUI
import AppKit

/// NSSlider owns native pointer tracking and accessibility. While a drag or
/// keyboard preview is in flight, playback samples do not overwrite the thumb.
struct NativeSeekSlider: NSViewRepresentable {
    var value: Double
    var duration: Double
    var editing: (Bool, Double) -> Void
    var preview: (Double) -> Void
    var commit: (Double) -> Void
    var trackID = ""
    var label = "Playback position"
    var identifier = "playback-position"
    var trackFillColor: NSColor? = nil
    @Environment(\.isEnabled) private var enabled

    func makeNSView(context: Context) -> SeekControl {
        let view = SeekControl()
        view.minValue = 0; view.isContinuous = true
        if let trackFillColor { view.trackFillColor = trackFillColor }
        view.target = view; view.action = #selector(SeekControl.changed)
        view.identifier = NSUserInterfaceItemIdentifier(identifier)
        return view
    }
    func updateNSView(_ view: SeekControl, context: Context) {
        view.editing = editing; view.preview = preview; view.commit = commit
        view.setAccessibilityLabel(label)
        view.update(trackID: trackID, duration: duration, value: value, enabled: enabled)
    }
    static func dismantleNSView(_ view: SeekControl, coordinator: ()) { view.retire() }

    @MainActor final class SeekControl: NSSlider {
        var editing: ((Bool, Double) -> Void)?
        var preview: ((Double) -> Void)?
        var commit: ((Double) -> Void)?
        private var revision: UInt64 = 0
        private var trackID = ""
        private var dragging = false
        private var keyCommit: Task<Void, Never>?
        private var playback = 0.0

        func update(trackID: String, duration: Double, value: Double, enabled: Bool) {
            let available = enabled && duration > 0 && duration.isFinite
            if self.trackID != trackID || (isEnabled && !available) {
                cancelPreview(); self.trackID = trackID
            }
            if isEnabled != available { isEnabled = available }
            if maxValue != max(1, duration) { maxValue = max(1, duration) }
            playback = min(maxValue, max(0, value))
            if !dragging && keyCommit == nil && doubleValue != playback { doubleValue = playback }
        }

        override func mouseDown(with event: NSEvent) {
            guard isEnabled else { return }
            cancelPreview()
            let run = revision
            dragging = true; editing?(true, doubleValue)
            super.mouseDown(with: event)
            let completed = doubleValue
            dragging = false
            // A player switch or lost window can happen inside AppKit's tracking loop.
            guard run == revision, isEnabled, window?.isVisible == true, window?.isMiniaturized == false else {
                doubleValue = playback; editing?(false, playback); return
            }
            editing?(false, completed)
            commit?(completed)
        }

        override func keyDown(with event: NSEvent) {
            if [123, 124, 125, 126].contains(event.keyCode), isEnabled {
                let step = event.modifierFlags.contains(.option) ? 5.0 : 1
                let direction = event.keyCode == 123 || event.keyCode == 125 ? -1.0 : 1
                doubleValue = min(maxValue, max(0, doubleValue + step * direction))
                changed()
            } else { super.keyDown(with: event) }
        }

        @objc func changed() {
            guard isEnabled else { return }
            preview?(doubleValue)
            guard !dragging else { return }
            keyCommit?.cancel()
            editing?(true, doubleValue)
            keyCommit = Task { [weak self] in
                do { try await Task.sleep(for: .milliseconds(120)) } catch { return }
                guard let self else { return }
                keyCommit = nil
                let completed = doubleValue
                editing?(false, completed)
                if isEnabled, window?.isVisible == true, window?.isMiniaturized == false { commit?(completed) }
            }
        }
        override func cancelOperation(_ sender: Any?) {
            cancelPreview()
            doubleValue = playback
            editing?(false, playback)
        }
        private func cancelPreview() {
            revision &+= 1
            keyCommit?.cancel(); keyCommit = nil
        }
        func retire() {
            cancelPreview()
            editing = nil; preview = nil; commit = nil
        }
        override func setAccessibilityValue(_ value: Any?) {
            guard isEnabled, let number = value as? NSNumber, number.doubleValue.isFinite else { return }
            cancelPreview()
            doubleValue = min(maxValue, max(minValue, number.doubleValue))
            let completed = doubleValue
            editing?(false, completed); preview?(completed); commit?(completed)
        }
    }
}
