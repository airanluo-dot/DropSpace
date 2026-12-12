import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

/// A single noninteractive backdrop sits behind the system surface. Only the
/// two disjoint side panels receive clicks and drops. Neither panel ever has a
/// frame in the reserved area, even while the body is changing width.
@MainActor final class IslandWings {
    private let left: IslandPanel
    private let right: IslandPanel

    init(controller: IslandController, model: WorkspaceModel) {
        func make(_ leading: Bool) -> IslandPanel {
            let panel = IslandPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
                                    backing: .buffered, defer: false)
            panel.identifier = .init(leading ? "dropspace-island-left" : "dropspace-island-right")
            panel.title = "DropSpace"
            panel.backgroundColor = .clear
            panel.isOpaque = false; panel.hasShadow = false
            panel.isExcludedFromWindowsMenu = true
            panel.isFloatingPanel = true; panel.hidesOnDeactivate = false
            panel.level = .statusBar
            let host = NSHostingView(rootView: IslandWing(controller: controller, model: model, leading: leading))
            host.sizingOptions = []; host.safeAreaRegions = []
            panel.contentView = host
            return panel
        }
        left = make(true); right = make(false)
    }
    func owns(_ window: NSWindow?) -> Bool { window === left || window === right }
    func present(_ layout: IslandWingFrames, owner: NSPanel, alpha: CGFloat) {
        guard layout.left.width >= 8, alpha > 0.002, owner.isVisible else { hide(); return }
        for (panel, frame) in [(left, layout.left), (right, layout.right)] {
            if panel.collectionBehavior != owner.collectionBehavior { panel.collectionBehavior = owner.collectionBehavior }
            if panel.frame != frame { panel.setFrame(frame, display: true) }
            panel.alphaValue = alpha
            if panel.parent == nil { owner.addChildWindow(panel, ordered: .above) }
            if !panel.isVisible { panel.order(.above, relativeTo: owner.windowNumber) }
        }
    }
    func hide() {
        for panel in [left, right] {
            if let parent = panel.parent { parent.removeChildWindow(panel) }
            if panel.isVisible { panel.orderOut(nil) }
        }
    }
    func stop() {
        hide()
        left.contentView = nil; right.contentView = nil
        left.close(); right.close()
    }
}

private struct IslandWing: View {
    let controller: IslandController
    let model: WorkspaceModel
    let leading: Bool

    var body: some View {
        if controller.wrapsCamera {
            DropContainer(onFiles: model.intake, onText: model.addText, onImage: model.addImage, onPromised: model.intakePromised,
                          onFailure: { model.error = $0 }, onDragPresence: controller.dragPresence, onDropAccepted: controller.dropAccepted) {
                Button(action: controller.open) {
                    GeometryReader { geometry in
                        let scale = controller.compactScale
                        content
                            .frame(width: max(0, geometry.size.width / scale - 18),
                                   height: geometry.size.height / scale)
                            .scaleEffect(scale)
                            .frame(width: geometry.size.width, height: geometry.size.height)
                            .offset(x: (leading ? 3 : -3) * scale)
                            .clipped()
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(IslandPressFeedback(motion: model.settings.overlayMotion))
                .clipShape(outline)
                .overlay {
                    if controller.directDropActive {
                        outline.strokeBorder(.tint, lineWidth: 3).allowsHitTesting(false)
                    }
                }
                .accessibilityLabel(model.ui("OverlayTitle"))
                .accessibilityValue(model.islandAccessibleValue(controller.snapshot.content))
                .accessibilityIdentifier(leading ? "island-compact-leading" : "island-compact-trailing")
                .environment(\.colorScheme, .dark)
                .environment(\.locale, Locale(identifier: model.ui.language))
            }
        }
    }

    private var outline: UnevenRoundedRectangle {
        let radius = controller.motion.radius
        return UnevenRoundedRectangle(topLeadingRadius: leading ? radius : 0,
                                      bottomLeadingRadius: leading ? radius : 0,
                                      bottomTrailingRadius: leading ? 0 : radius,
                                      topTrailingRadius: leading ? 0 : radius,
                                      style: .continuous)
    }

    @ViewBuilder private var content: some View {
        switch controller.snapshot.content {
        case .music:
            if leading {
                HStack(spacing: 8) {
                    if model.settings.islandActivity.showArtwork { IslandArtwork(model: model, side: 24, radius: 6) }
                    if model.settings.islandActivity.showSpectrum {
                        SpectrumView(model: model, height: 22, width: 32)
                    }
                    if !model.settings.islandActivity.showSpectrum || !model.spectrum.hasPresentation {
                        Text(model.media.snapshot.artist.isEmpty ? model.media.snapshot.sourceName : model.media.snapshot.artist)
                            .lineLimit(1).font(.callout)
                    }
                }
            } else { CompactLyricsView(model: model) }
        case .notification, .volume:
            if let activity = model.activities.current {
                if leading {
                    Label(model.islandActivityTitle(activity),
                          systemImage: activity.volume == nil ? "bell.fill" : activity.volume?.muted == true ? "speaker.slash.fill" : "speaker.wave.2.fill")
                        .font(.headline).lineLimit(1)
                } else {
                    VStack(spacing: 3) {
                        Text(activity.body).font(.callout).lineLimit(2)
                        if let volume = activity.volume { ProgressView(value: Double(volume.percent), total: 100) }
                    }
                }
            }
        case .files where model.islandSpaceCount > 0:
            if leading {
                HStack(spacing: 8) {
                    if let first = model.islandSpace.first { ItemThumbnail(item: first, model: model, side: 30) }
                    Text(model.ui("OverlayItemCount", String(model.islandSpaceCount))).lineLimit(1).minimumScaleFactor(0.75)
                }
            } else {
                HStack(spacing: 6) {
                    Text(model.islandSpace.first?.title ?? model.ui("OverlayExpandedTitle.Text"))
                        .truncationMode(.middle).lineLimit(1).fontWeight(.medium)
                    Image(systemName: "chevron.down").font(.caption)
                }
            }
        default:
            if !leading, let contribution = model.modules?.contributions.first, let manifest = contribution.manifest, let value = contribution.island {
                Text(ModuleContract.text(manifest, value.compact, language: model.ui.language)).font(.callout).lineLimit(1)
            } else {
                switch model.settings.islandAppearance.idleContent {
                case .empty: Color.clear
                case .logo:
                    if leading { IslandLogo().frame(width: 23, height: 23) }
                    else { Image(systemName: "chevron.down").font(.caption) }
                case .clock:
                    TimelineView(.everyMinute) { context in
                        Text(context.date, format: leading ? .dateTime.hour(.twoDigits(amPM: .omitted)) : .dateTime.minute(.twoDigits))
                            .monospacedDigit().font(.headline)
                    }
                }
            }
        }
    }
}
