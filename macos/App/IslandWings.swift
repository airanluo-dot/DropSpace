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
    private let band: IslandPanel

    init(controller: IslandController, model: WorkspaceModel) {
        func make<Content: View>(_ part: String, content: Content) -> IslandPanel {
            let panel = IslandPanel.make()
            panel.identifier = .init("dropspace-island-" + part)
            panel.title = "DropSpace"
            panel.backgroundColor = .clear
            panel.isOpaque = false; panel.hasShadow = false
            panel.isExcludedFromWindowsMenu = true
            panel.isFloatingPanel = true; panel.hidesOnDeactivate = false
            panel.level = .statusBar
            let host = NSHostingView(rootView: content)
            host.sizingOptions = []; host.safeAreaRegions = []
            panel.contentView = host
            return panel
        }
        left = make("left", content: IslandWing(controller: controller, model: model, leading: true))
        right = make("right", content: IslandWing(controller: controller, model: model, leading: false))
        band = make("header", content: IslandBand(controller: controller, model: model))
        band.ignoresMouseEvents = true
    }
    func owns(_ window: NSWindow?) -> Bool { window === left || window === right }
    func present(_ layout: IslandWingFrames, owner: NSPanel, alpha: CGFloat, header: Bool) {
        guard layout.left.width >= 8, alpha > 0.002, owner.isVisible else { hide(); return }
        func place(_ panel: IslandPanel, in frame: CGRect, above parent: NSPanel) {
            if let previous = panel.parent, previous !== parent { previous.removeChildWindow(panel) }
            if panel.collectionBehavior != owner.collectionBehavior { panel.collectionBehavior = owner.collectionBehavior }
            if panel.frame != frame { panel.setFrame(frame, display: true) }
            panel.alphaValue = alpha
            if panel.parent == nil { parent.addChildWindow(panel, ordered: .above) }
            if !panel.isVisible { panel.order(.above, relativeTo: parent.windowNumber) }
        }
        if header { place(band, in: layout.body, above: owner) }
        let parent = header ? band : owner
        place(left, in: layout.left, above: parent)
        place(right, in: layout.right, above: parent)
        if !header { hide(band) }
    }
    private func hide(_ panel: IslandPanel) {
        if let parent = panel.parent { parent.removeChildWindow(panel) }
        if panel.isVisible { panel.orderOut(nil) }
    }
    func hide() {
        hide(left); hide(right); hide(band)
    }
    func stop() {
        hide()
        for panel in [left, right, band] { panel.contentView = nil; panel.close() }
    }
}

/// When the main panel continues below the camera it cannot handle clicks in
/// the status bar. Its shoulders keep the same two input windows as before.
private struct IslandBand: View {
    let controller: IslandController
    let model: WorkspaceModel
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.colorSchemeContrast) private var contrast

    var body: some View {
        if let header = controller.cameraHeader {
            IslandMaterial(appearance: model.settings.islandAppearance, radius: header.body.height / 2,
                           opaque: reduceTransparency || contrast == .increased, visible: false, expanded: 0,
                           cameraGap: header.right.minX - header.left.maxX)
                .accessibilityHidden(true)
        }
    }
}

private struct IslandWing: View {
    let controller: IslandController
    let model: WorkspaceModel
    let leading: Bool

    var body: some View {
        if controller.wrapsCamera || controller.cameraHeader != nil {
            DropContainer(onFiles: model.intake, onText: model.addText, onImage: model.addImage, onPromised: model.intakePromised,
                          onFailure: { model.error = $0 }, onDragPresence: controller.dragPresence, onDropAccepted: controller.dropAccepted) {
                Group {
                    if controller.expanded {
                        IslandPageButton(controller: controller, model: model, leading: leading)
                    } else {
                        Button(action: controller.open) {
                            GeometryReader { geometry in
                                if controller.wrapsCamera {
                                    let scale = controller.compactScale
                                    content
                                        .frame(width: max(0, geometry.size.width / scale - 18),
                                               height: geometry.size.height / scale)
                                        .scaleEffect(scale)
                                        .frame(width: geometry.size.width, height: geometry.size.height)
                                        .offset(x: (leading ? 3 : -3) * scale)
                                        .clipped()
                                } else {
                                    headerIcon.font(.body.weight(.medium))
                                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                                }
                            }
                            .contentShape(Rectangle())
                        }
                        .accessibilityLabel(model.ui("OverlayTitle"))
                        .accessibilityValue(model.islandAccessibleValue(controller.snapshot.content))
                        .accessibilityIdentifier(leading ? "island-compact-leading" : "island-compact-trailing")
                    }
                }
                .buttonStyle(.plain)
                .clipShape(outline)
                .overlay {
                    if controller.directDropActive {
                        outline.strokeBorder(.tint, lineWidth: 3).allowsHitTesting(false)
                    }
                }
                .environment(\.locale, Locale(identifier: model.ui.language))
            }
        }
    }

    private var outline: UnevenRoundedRectangle {
        let radius = controller.cameraHeader.map { $0.body.height / 2 } ?? controller.motion.radius
        return UnevenRoundedRectangle(topLeadingRadius: leading ? radius : 0,
                                      bottomLeadingRadius: leading ? radius : 0,
                                      bottomTrailingRadius: leading ? 0 : radius,
                                      topTrailingRadius: leading ? 0 : radius,
                                      style: .continuous)
    }

    @ViewBuilder private var headerIcon: some View {
        if controller.snapshot.state == .dragApproaching || controller.snapshot.state == .dragReady {
            Image(systemName: leading ? "doc" : "tray.and.arrow.down")
        } else if leading {
            let content = controller.snapshot.content
            let symbol = switch content {
            case .music: "music.note"
            case .files: "tray"
            case .notification: "bell"
            case .volume: "speaker.wave.2"
            case .none: "clock"
            }
            Image(systemName: symbol)
        } else {
            Image(systemName: "chevron.down")
        }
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
            let module = model.idleModuleLabel
            if !leading, let module {
                Text(module).font(.callout).lineLimit(1).help(module)
            } else {
                switch model.settings.islandAppearance.idleContent {
                case .empty: Color.clear
                case .logo:
                    if leading { IslandLogo().frame(width: 23, height: 23) }
                    else { Image(systemName: "chevron.down").font(.caption) }
                case .clock:
                    TimelineView(.everyMinute) { context in
                        Group {
                            if module != nil { Text(context.date, style: .time) }
                            else { Text(context.date, format: leading ? .dateTime.hour(.twoDigits(amPM: .omitted)) : .dateTime.minute(.twoDigits)) }
                        }
                        .monospacedDigit().font(.headline).lineLimit(1).minimumScaleFactor(0.75)
                    }
                }
            }
        }
    }
}
