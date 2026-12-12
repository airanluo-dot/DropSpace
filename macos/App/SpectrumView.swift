import SwiftUI
import AppKit
import DropSpaceCore
import DropSpacePlatform

extension ArtworkColor {
    var color: Color { Color(.sRGB, red: Double(red) / 255, green: Double(green) / 255, blue: Double(blue) / 255) }
}

struct SpectrumView: View {
    let model: WorkspaceModel
    var active = true
    var height: CGFloat = 24
    var island = true
    var width: CGFloat = 39
    var showPlaceholder = false
    @Environment(\.colorScheme) private var theme
    @Environment(\.colorSchemeContrast) private var contrast

    private var tint: Color {
        if island, model.settings.islandActivity.matchSpectrumToArtwork, contrast == .standard,
           let accent = model.media.artworkPalette?.accent {
            return accent.forTheme(dark: theme == .dark).color
        }
        return .primary
    }

    var body: some View {
        ZStack {
            if model.settings.islandActivity.showSpectrum, model.spectrum.hasPresentation {
                let levels = model.spectrum.barLevels, color = tint
                Canvas { context, size in
                    let unit = size.width / (39 + 4 * 0.145)
                    for i in 0..<6 {
                        let energy = CGFloat(min(1, max(0, levels[i])))
                        let w = 4 * unit * (1 + 0.145 * energy)
                        let h = 4 * unit + (0.9 * size.height - 4 * unit) * energy
                        let x = (2 * 1.145 + 7 * CGFloat(i)) * unit - w / 2
                        let rect = CGRect(x: x, y: (size.height - h) / 2, width: w, height: h)
                        context.fill(Path(roundedRect: rect, cornerRadius: w / 2), with: .color(color))
                    }
                }.frame(width: width, height: height).accessibilityHidden(true)
            } else if showPlaceholder && model.settings.islandActivity.showSpectrum {
                Image(systemName: model.media.snapshot.playing ? "waveform" : "pause.fill")
                    .font(.system(size: height * 0.8, weight: .medium))
                    .foregroundStyle(tint)
                    .frame(width: width, height: height)
                    .accessibilityHidden(true)
            } else {
                Color.clear.frame(width: 1, height: 1)
            }
        }
        // Presence stays installed before the first packet, even with no bars.
        .background(SpectrumPresence(service: model.spectrum, active: active && model.settings.islandActivity.showSpectrum))
    }
}
struct SpectrumStatus: View {
    let model: WorkspaceModel
    var body: some View {
        if model.settings.islandActivity.showSpectrum || model.settings.lyrics.glowMode != "off" {
            VStack(alignment: .leading, spacing: 4) {
                switch model.spectrum.state {
                case .stopped: EmptyView()
                case .starting: Text(model.ui("Mac.SpectrumStarting"))
                case .sourceUnconfirmed: Text(model.ui("Mac.SpectrumSourceUnavailable"))
                case .waiting: Text(model.ui("Mac.SpectrumWaiting"))
                case .capturing: Text(model.ui("Mac.SpectrumSource", model.media.snapshot.sourceName))
                case .failed:
                    Text(model.ui("Mac.SpectrumFailed", model.spectrum.failure ?? ""))
                    Button(model.ui("Mac.SpectrumRetry"), systemImage: "arrow.clockwise") { model.spectrum.retry() }.accessibilityIdentifier("spectrum-retry")
                }
            }.font(.caption).foregroundStyle(.secondary).accessibilityIdentifier("spectrum-status")
        }
    }
}
private struct SpectrumPresence: NSViewRepresentable {
    let service: NativeSpectrumService
    let active: Bool
    func makeNSView(context: Context) -> PresenceView { PresenceView(service: service) }
    func updateNSView(_ view: PresenceView, context: Context) {
        guard view.active != active else { return }
        view.active = active
        Task { @MainActor [weak view] in view?.publish() }
    }
    static func dismantleNSView(_ view: PresenceView, coordinator: ()) { view.retire() }
    final class PresenceView: NSView {
        let owner = UUID()
        weak var service: NativeSpectrumService?
        var active = false
        private var presented = false
        private var observers: [NSObjectProtocol] = []
        init(service: NativeSpectrumService) { self.service = service; super.init(frame: .zero) }
        required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            observers.forEach(NotificationCenter.default.removeObserver); observers = []
            if let window {
                for name in [NSWindow.didChangeOcclusionStateNotification, NSWindow.didMiniaturizeNotification, NSWindow.didDeminiaturizeNotification, NSWindow.willCloseNotification] {
                    observers.append(NotificationCenter.default.addObserver(forName: name, object: window, queue: .main) { [weak self] note in
                        let closing = note.name == NSWindow.willCloseNotification
                        MainActor.assumeIsolated {
                            if closing { self?.setPresented(false) } else { self?.publish() }
                        }
                    })
                }
                if let clip = enclosingScrollView?.contentView {
                    observers.append(NotificationCenter.default.addObserver(forName: NSView.boundsDidChangeNotification,
                        object: clip, queue: .main) { [weak self] _ in
                        MainActor.assumeIsolated { self?.publish() }
                    })
                }
            }
            publish()
        }
        override func viewDidHide() { super.viewDidHide(); setPresented(false) }
        override func viewDidUnhide() { super.viewDidUnhide(); publish() }
        override func layout() { super.layout(); publish() }
        func publish() {
            setPresented(active && window?.isVisible == true && window?.occlusionState.contains(.visible) == true &&
                window?.isMiniaturized == false && !isHiddenOrHasHiddenAncestor && !visibleRect.isEmpty)
        }
        private func setPresented(_ visible: Bool) {
            guard presented != visible else { return }
            presented = visible
            service?.setPresentation(owner, visible: visible)
        }
        func retire() {
            observers.forEach(NotificationCenter.default.removeObserver); observers = []
            setPresented(false); service = nil
        }
    }
}
