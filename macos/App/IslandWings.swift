import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

/// Only the disjoint accessory windows and the optional row below the camera
/// receive input. The backdrop never owns clicks meant for a system surface.
@MainActor final class IslandWings {
    private let left: IslandPanel
    private let right: IslandPanel
    private let center: IslandPanel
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
        left = make("left", content: IslandWing(controller: controller, model: model, region: .left))
        right = make("right", content: IslandWing(controller: controller, model: model, region: .right))
        center = make("center", content: IslandWing(controller: controller, model: model, region: .center))
        band = make("header", content: IslandBand(controller: controller, model: model))
        band.ignoresMouseEvents = true
    }
    func owns(_ window: NSWindow?) -> Bool { window === left || window === right || window === center }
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
        if let frame = layout.center, frame.height >= 1 { place(center, in: frame, above: parent) }
        else { hide(center) }
        if !header { hide(band) }
    }
    private func hide(_ panel: IslandPanel) {
        if let parent = panel.parent { parent.removeChildWindow(panel) }
        if panel.isVisible { panel.orderOut(nil) }
    }
    func hide() {
        hide(left); hide(right); hide(center); hide(band)
    }
    func stop() {
        hide()
        for panel in [left, right, center, band] { panel.contentView = nil; panel.close() }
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
    let region: IslandCompactRegion
    private var leading: Bool { region == .left }
    private var center: Bool { region == .center }

    var body: some View {
        if center ? controller.cameraDepth != nil : (controller.wrapsCamera || controller.cameraHeader != nil) {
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
                                    let inset = center ? IslandCameraLayout.centerInset : IslandCameraLayout.sideInset
                                    IslandCompactContent(controller: controller, model: model, region: region)
                                        .frame(width: max(0, geometry.size.width / scale - inset),
                                               height: geometry.size.height / scale)
                                        .scaleEffect(scale)
                                        .frame(width: geometry.size.width, height: geometry.size.height)
                                        .offset(x: center ? 0 : (leading ? 3 : -3) * scale)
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
                        .accessibilityIdentifier(center ? "island-compact-center" : leading ? "island-compact-leading" : "island-compact-trailing")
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
        let radius = center ? 0 : (controller.cameraHeader.map { $0.body.height / 2 } ?? controller.motion.radius)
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
}
