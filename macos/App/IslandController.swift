import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

extension WorkspaceModel {
    var idleModuleLabel: String? {
        guard settings.islandAppearance.resident, let module = modules?.contributions.first,
              let manifest = module.manifest, let content = module.island else { return nil }
        return ModuleContract.text(manifest, content.compact, language: ui.language)
    }

    func islandActivityTitle(_ activity: NativeActivity) -> String {
        activity.volume.map { ui($0.muted ? "ActivityMuted" : "ActivityVolume") } ?? activity.title
    }
    func islandClock(at date: Date) -> String {
        date.formatted(Date.FormatStyle(date: .omitted, time: .shortened).locale(Locale(identifier: ui.language)))
    }
    func islandAccessibleValue(_ content: IslandContent) -> String {
        switch content {
        case .music:
            let media = self.media.snapshot
            let song = [media.displayTitle, media.artist].filter { !$0.isEmpty }.joined(separator: " · ")
            if media.isBroadcastOnly { return song + "\n" + ui("Mac.PlayerReadOnly") }
            guard settings.lyrics.enabled, settings.islandActivity.showLyricsInCompact,
                  let document = lyrics?.document, document.match?.trackIdentity == media.trackID else { return song }
            let display = LyricsDisplay.presentation(document, position: media.interpolatedPosition(), delay: settings.lyrics.delayMilliseconds)
            if display.interlude { return song + "\n" + ui("Mac.Interlude") }
            guard let index = display.lineIndex else { return song }
            let line = document.lines[index]
            let secondary = LyricsDisplay.secondary(line, target: settings.lyricsTranslationTarget.rawValue,
                enabled: settings.lyrics.secondaryLyrics, showAI: settings.lyrics.showAiLyricsLabel)
            return [song, line.text, secondary ?? ""].filter { !$0.isEmpty }.joined(separator: "\n")
        case .notification, .volume:
            return activities.current.map { self.islandActivityTitle($0) + "\n" + $0.body } ?? ""
        case .none:
            let time = settings.islandAppearance.idleContent == .clock
                ? islandClock(at: .now) : nil
            return [time, idleModuleLabel].compactMap { $0 }.joined(separator: " · ")
        case .files:
            return islandSpaceCount == 1 ? islandSpace.first?.title ?? "" :
                islandSpaceCount > 1 ? ui("OverlayItemCount", String(islandSpaceCount)) : ""
        }
    }
}

/// One set of A/B/C views for floating, vertical and both camera layouts.
struct IslandCompactContent: View {
    let controller: IslandController
    let model: WorkspaceModel
    let region: IslandCompactRegion
    private var vertical: Bool { region == .column }
    private var activity: IslandActivitySettings { model.settings.islandActivity }
    private var files: Bool {
        controller.snapshot.variant == .singleFile || controller.snapshot.variant == .multipleFiles
    }

    var body: some View {
        if vertical {
            VStack(spacing: 10) { pieces }.padding(.vertical, 14)
        } else if region == .row {
            HStack(spacing: 12) { pieces }
                .padding(.horizontal, files || controller.snapshot.variant == .activity ? 18 : 14)
        } else {
            HStack(spacing: 8) { pieces }
        }
    }

    @ViewBuilder private var pieces: some View {
        let slots = controller.cameraLayout.slots(in: region)
        if slots.contains(.leading) { leading }
        if slots.contains(.primary) { primary }
        if slots.contains(.trailing) { trailing }
    }

    @ViewBuilder private var leading: some View {
        switch controller.snapshot.content {
        case .music:
            if activity.showArtwork { IslandArtwork(model: model, side: 24, radius: 6) }
        case .notification, .volume:
            if let event = model.activities.current {
                Image(systemName: event.volume == nil ? "bell.fill" : event.volume?.muted == true ? "speaker.slash.fill" : "speaker.wave.2.fill")
                    .font(.system(size: 24))
            }
        default:
            if files {
                if let item = model.islandSpace.first { ItemThumbnail(item: item, model: model, side: 30) }
                else { IslandLogo().frame(width: 24, height: 24) }
            }
        }
    }

    @ViewBuilder private var primary: some View {
        switch controller.snapshot.content {
        case .music:
            CompactLyricsView(model: model, vertical: vertical)
        case .notification, .volume:
            if let event = model.activities.current {
                let title = model.islandActivityTitle(event)
                if vertical {
                    IslandColumnLabel(text: [title, event.body].filter { !$0.isEmpty }.joined(separator: " · "))
                    if let volume = event.volume { ProgressView(value: Double(volume.percent), total: 100).padding(.horizontal, 10) }
                } else {
                    VStack(alignment: region == .center ? .center : .leading, spacing: 3) {
                        Text(title).fontWeight(.semibold).lineLimit(1)
                        Text(event.body).lineLimit(1).foregroundStyle(.secondary)
                        if let volume = event.volume { ProgressView(value: Double(volume.percent), total: 100) }
                    }
                }
            }
        default:
            if files {
                let text = model.islandAccessibleValue(.files)
                if vertical { IslandColumnLabel(text: text) }
                else {
                    Text(text).fontWeight(.semibold).lineLimit(1).truncationMode(.middle)
                        .frame(maxWidth: .infinity).help(text)
                }
            } else if let module = model.idleModuleLabel {
                if vertical {
                    idle
                    IslandColumnLabel(text: module)
                } else {
                    HStack(spacing: 8) {
                        idle.fixedSize().layoutPriority(1)
                        Text(module).lineLimit(1).help(module)
                    }
                }
            } else { idle }
        }
    }

    @ViewBuilder private var trailing: some View {
        if controller.snapshot.content == .music && activity.showSpectrum {
            let attached = region == .left || region == .right
            SpectrumView(model: model, active: controller.snapshot.state == .compact, height: 22,
                         width: vertical ? 30 : region == .left ? 32 : 39, showPlaceholder: attached)
        } else if files {
            Image(systemName: "chevron.down").font(.system(size: 16)).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private var idle: some View {
        switch model.settings.islandAppearance.idleContent {
        case .empty: EmptyView()
        case .logo: IslandLogo().frame(width: 24, height: 24)
        case .clock:
            TimelineView(.everyMinute) { context in
                Group {
                    if vertical {
                        VStack(spacing: 2) {
                            Text(context.date, format: .dateTime.hour(.twoDigits(amPM: .omitted)))
                            Text(context.date, format: .dateTime.minute(.twoDigits))
                        }
                    } else { Text(model.islandClock(at: context.date)) }
                }
                .font(.headline).monospacedDigit().lineLimit(1).minimumScaleFactor(0.75)
            }
        }
    }
}

struct IslandView: View {
    let controller: IslandController
    let model: WorkspaceModel
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver
    @Environment(\.colorSchemeContrast) private var contrast
    private var appearance: IslandAppearanceSettings { model.settings.islandAppearance }
    private var compactHeight: CGFloat {
        let target = controller.compactGeometry.height
        guard controller.isVertical, controller.snapshot.state == .compact else { return target }
        return min(target, controller.motion.height / controller.compactScale)
    }
    private var material: some View {
        IslandMaterial(appearance: appearance, radius: controller.motion.radius,
                       opaque: reduceTransparency || contrast == .increased, visible: controller.isPresented,
                       expanded: controller.motion.expanded, cameraGap: controller.cameraGap, cameraDepth: controller.cameraDepth)
    }
    var body: some View {
        if controller.editingPosition {
            placementEditor
        } else if controller.wrapsCamera {
            // Sibling panels handle all input. The system owns the central gap.
            material.allowsHitTesting(false).accessibilityHidden(true)
        } else {
            surface
        }
    }
    private var placementEditor: some View {
        VStack(spacing: 12) {
            Label(model.ui("OverlayPlacementEditHint.Text"), systemImage: "arrow.up.and.down.and.arrow.left.and.right")
                .font(.callout).lineLimit(2).multilineTextAlignment(.center)
            HStack(spacing: 12) {
                Button(model.ui("CommonCancel"), action: controller.cancelPosition).keyboardShortcut(.cancelAction)
                Button(model.ui("ApplyIslandPlacementButton.Content"), systemImage: "checkmark") { controller.savePosition() }
                    .keyboardShortcut(.defaultAction).buttonStyle(.borderedProminent)
            }
        }.padding(.horizontal, 18)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background { material }
            .background {
                Color.clear.contentShape(Rectangle()).gesture(WindowDragGesture())
            }
            .accessibilityIdentifier("island-placement-editor")
    }
    private var surface: some View {
        DropContainer(onFiles: model.intake, onText: model.addText, onImage: model.addImage, onPromised: model.intakePromised, onFailure: { model.error = $0 },
                      onDragPresence: controller.dragPresence, onDropAccepted: controller.dropAccepted) {
            ZStack {
                if controller.motion.compact > 0.001 {
                    Button(action: controller.open) {
                        compact.frame(maxWidth: .infinity, maxHeight: .infinity).contentShape(Rectangle())
                    }
                        .buttonStyle(.plain)
                        .frame(width: controller.compactGeometry.width, height: compactHeight)
                        .scaleEffect(controller.compactScale).opacity(controller.motion.compact)
                        .allowsHitTesting(controller.snapshot.state == .compact)
                        .accessibilityLabel(model.ui("OverlayTitle")).accessibilityValue(model.islandAccessibleValue(controller.snapshot.content))
                        .accessibilityIdentifier("island-compact")
                }
                if controller.motion.drag > 0.001 {
                    VStack(spacing: 4) {
                        Text(model.ui(controller.snapshot.state == .dragReady ? "OverlayDropTitle" : model.settings.fileDragWakeMode == .classicTopEdge ? "OverlayClassicDragTitle" : "OverlaySmartDragTitle")).font(.system(size: 17, weight: .semibold))
                        Text(model.ui(controller.snapshot.state == .dragReady ? "OverlayDropSubtitle" : "OverlayDragSubtitle")).font(.system(size: 12)).foregroundStyle(.secondary)
                    }.opacity(controller.motion.drag).allowsHitTesting(false)
                }
                if controller.motion.expanded > 0.001 {
                    expanded.frame(width: controller.expandedGeometry.width, height: controller.expandedGeometry.height).scaleEffect(controller.expandedScale).opacity(controller.motion.expanded).allowsHitTesting(controller.expanded)
                }
                if controller.experience.expandedDropActive {
                    VStack(spacing: 5) {
                        Image(systemName: "tray.and.arrow.down").font(.system(size: 24))
                        Text(model.ui("OverlayDropTargetTitle.Text")).font(.system(size: 17, weight: .semibold))
                        Text(model.ui("OverlayDropTargetSubtitle.Text")).font(.system(size: 12))
                    }.frame(maxWidth: .infinity, maxHeight: .infinity).background(.black.opacity(0.88))
                        .clipShape(RoundedRectangle(cornerRadius: 22)).overlay(RoundedRectangle(cornerRadius: 22).stroke(.tint, lineWidth: 2))
                        .padding(8).allowsHitTesting(false)
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
                .background { material }
                .clipShape(RoundedRectangle(cornerRadius: controller.motion.radius))
                .overlay {
                    if controller.directDropActive {
                        RoundedRectangle(cornerRadius: controller.motion.radius)
                            .strokeBorder(.tint, lineWidth: 3).allowsHitTesting(false)
                    } else if contrast == .increased {
                        RoundedRectangle(cornerRadius: controller.motion.radius).stroke(.primary, lineWidth: 1)
                    }
                }
        }.accessibilityIdentifier("island-surface").environment(\.locale, Locale(identifier: model.ui.language))
    }
    private var compact: some View {
        IslandCompactContent(controller: controller, model: model, region: controller.isVertical ? .column : .row)
    }
    @ViewBuilder private var expanded: some View {
        switch controller.detail {
        case .retrieval: IslandRetrievalView(model: model, state: controller.retrieval)
        case .history: IslandReleaseHistory(model: model, controller: controller)
        case nil: pages
        }
    }
    private var pages: some View {
        ZStack {
            ForEach(IslandPage.allCases, id: \.rawValue) { page in
                if controller.pages[page.rawValue] > 0.001 {
                    pageView(page).opacity(controller.pages[page.rawValue]).allowsHitTesting(controller.page == page).accessibilityHidden(controller.page != page)
                }
            }
            if controller.page != .widgets { rail(previous: true).frame(maxWidth: .infinity, alignment: .leading) }
            if controller.page != .clipboard { rail(previous: false).frame(maxWidth: .infinity, alignment: .trailing) }
            // Camera-side panels never steal keyboard focus from the main
            // panel. Keep the commands in its tab order when needed.
            if controller.cameraHeader == nil || NSApp.isFullKeyboardAccessEnabled || voiceOver { pageActions }
        }
    }
    private var pageActions: some View {
        HStack(spacing: 3) {
            IslandPageButton(controller: controller, model: model, leading: true).frame(width: 30, height: 30)
            IslandPageButton(controller: controller, model: model, leading: false).frame(width: 30, height: 30)
        }
        .buttonStyle(.plain)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing).padding(.top, 6).padding(.trailing, 20)
    }
    @ViewBuilder private func pageView(_ page: IslandPage) -> some View {
        switch page {
        case .files: IslandItems(model: model, clipboard: false)
        case .clipboard: IslandItems(model: model, clipboard: true).padding(.horizontal, 18)
        case .music: IslandMusicView(model: model, active: controller.snapshot.state == .expanded && controller.page == .music).padding(.horizontal, 18)
        case .widgets:
            Group { if model.settings.widgets.enabled { WidgetGrid(model: model, runtime: controller.runtime) } else { Text(model.ui("WidgetsEmpty.Text")) } }
                .padding(.horizontal, 40).padding(.top, 38).padding(.bottom, 20)
                .overlay(alignment: .bottom) { if let modules = model.modules, !modules.contributions.isEmpty { ModuleIslandStrip(model: model, modules: modules) } }
        }
    }
    private func rail(previous: Bool) -> some View {
        let title = model.ui((previous ? "IslandPreviousPage" : "IslandNextPage") + ".[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
        return Button {
            if let page = IslandPage(rawValue: controller.page.rawValue + (previous ? -1 : 1)) { controller.choosePage(page) }
        } label: {
            Label(title, systemImage: previous ? "chevron.left" : "chevron.right")
                .labelStyle(.iconOnly).font(.body.weight(.semibold)).foregroundStyle(.secondary)
                .frame(width: 24, height: 100).contentShape(Rectangle())
        }
        .buttonStyle(.plain).help(title)
        .accessibilityIdentifier(previous ? "island-previous-page" : "island-next-page")
    }
}
struct IslandPageButton: View {
    let controller: IslandController
    let model: WorkspaceModel
    let leading: Bool

    var body: some View {
        let detail = controller.detail != nil
        let title = model.ui(leading
            ? detail ? "RetrievalBack.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"
                     : "RetrievalOpen.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"
            : "OverlayCollapseButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
        return Button {
            if !leading { controller.collapse() }
            else if detail { controller.returnFromDetail() }
            else { controller.showFromHotkey() }
        } label: {
            Label(title, systemImage: leading ? detail ? "chevron.backward" : "magnifyingglass" : "chevron.up")
                .labelStyle(.iconOnly).font(.body.weight(.medium))
                .frame(maxWidth: .infinity, maxHeight: .infinity).contentShape(Rectangle())
        }
        .accessibilityIdentifier(leading ? detail ? "island-detail-back" : "island-retrieval-open" : "island-collapse")
        .help(title)
    }
}

struct IslandLogo: View {
    private static let image: NSImage = Bundle.main.url(forResource: "DropSpaceLogo", withExtension: "png")
        .flatMap(NSImage.init(contentsOf:)) ?? NSApp.applicationIconImage
    var body: some View { Image(nsImage: Self.image).resizable().scaledToFit().accessibilityHidden(true) }
}
struct IslandArtwork: View {
    let model: WorkspaceModel
    let side: CGFloat, radius: CGFloat
    var body: some View {
        Group {
            if let image = model.media.coverImage { Image(nsImage: image).resizable().scaledToFill() }
            else { Image(systemName: "music.note").resizable().scaledToFit().padding(side / 5) }
        }.frame(width: side, height: side).background(.quaternary).clipShape(RoundedRectangle(cornerRadius: radius)).accessibilityHidden(true)
    }
}
struct IslandItems: View {
    let model: WorkspaceModel
    let clipboard: Bool
    private var items: [DropItem] { clipboard ? model.islandClipboard : model.islandSpace }
    var body: some View {
        VStack(spacing: clipboard ? 8 : 12) {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(model.ui(clipboard ? "ClipboardIslandTitle.Text" : "OverlayExpandedTitle.Text")).font(.system(size: clipboard ? 20 : 18, weight: .semibold))
                    if !clipboard { Text(model.ui("OverlayExpandedSubtitle.Text")).font(.system(size: 12)).foregroundStyle(.secondary) }
                }
                Spacer()
                if clipboard {
                    Button(model.ui(model.settings.clipboardPaused ? "ClipboardIslandResume" : "ClipboardIslandPause"),
                           systemImage: model.settings.clipboardPaused ? "play" : "pause") {
                        model.update { $0.clipboardPaused.toggle() }
                    }
                }
                Color.clear.frame(width: 58, height: 2)
            }
            ScrollView { LazyVStack(alignment: .leading, spacing: 4) { ForEach(items) {
                IslandItemRow(item: $0, model: model, clipboard: clipboard)
                    .nativeDragRegion($0.id, space: clipboard ? "island-clipboard-drag" : "island-space-drag")
            } } }
                .nativeDragSource(space: clipboard ? "island-clipboard-drag" : "island-space-drag", prepare: { id in
                    try await model.prepareNativeDrag(id, rows: items, useSelection: false)
                }, failure: { model.error = $0 })
                .overlay {
                    if items.isEmpty {
                        VStack(spacing: 10) {
                            Image(systemName: clipboard ? "clipboard" : "tray.and.arrow.down")
                                .font(.system(size: 30)).accessibilityHidden(true)
                            Text(model.ui(clipboard ? "ClipboardIslandEmpty.Text" : "EmptySpaceTitle"))
                                .multilineTextAlignment(.center)
                            if !clipboard {
                                Text(model.ui("OverlayDragSubtitle")).font(.caption).multilineTextAlignment(.center)
                            }
                        }.foregroundStyle(.secondary).padding(.horizontal, 24)
                    }
                }
            HStack(spacing: 8) {
                if !clipboard { Text(model.ui("OverlayRemoveHint.Text")).font(.system(size: 11)).foregroundStyle(.tertiary) }
                Spacer(minLength: 0)
                Button(model.ui(clipboard ? "ClipboardIslandOpenMain.Content" : "OverlayOpenMainButton.Content"), systemImage: "macwindow") {
                    model.island?.collapse()
                    model.navigate(to: clipboard ? "clipboard" : "space")
                }
            }
        }.padding(.horizontal, clipboard ? 24 : 18).padding(.top, clipboard ? 18 : 14).padding(.bottom, clipboard ? 18 : 16)
    }
}
struct IslandItemRow: View {
    let item: DropItem; let model: WorkspaceModel; let clipboard: Bool
    var body: some View {
        HStack(spacing: clipboard ? 8 : 10) {
            ItemThumbnail(item: item, model: model, side: clipboard ? 30 : 36)
            VStack(alignment: .leading, spacing: 2) {
                Text(item.title).fontWeight(.medium).lineLimit(1).truncationMode(.middle)
                let preview = item.cardSubtitle()
                if !preview.isEmpty {
                    Text(preview).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                }
                if let status = item.statusResource {
                    Text(model.ui(status)).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
                if !clipboard { IslandQuickActions(item: item, model: model) }
            }.frame(maxWidth: .infinity, alignment: .leading)
            if clipboard { Button(model.ui("ClipboardIslandCopy.Content"), systemImage: "doc.on.doc") { model.copy([item]) }.disabled(!item.canCopy) }
            else if item.canLocate {
                Button(model.ui("LocateItemButton.Content"), systemImage: "folder.badge.questionmark") { model.replaceReference(item) }
                    .labelStyle(.iconOnly).help(model.ui("LocateItemButton.Content"))
            } else if item.canOpen {
                let title = model.ui("OverlayOpenItemButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
                Button(title, systemImage: QuickAction.open.symbol) { model.open(item) }.labelStyle(.iconOnly).help(title)
            } else {
                Button(model.ui("RetrievalPreview.Content"), systemImage: "eye") { model.island?.preview(item) }
                    .labelStyle(.iconOnly).disabled(item.status != .available).help(model.ui("RetrievalPreview.Content"))
            }
            let pin = model.ui(item.isPinned ? "ItemUnpin" : "ItemPin")
            Button(pin, systemImage: item.isPinned ? "pin.fill" : "pin") { model.pin([item], !item.isPinned) }
                .labelStyle(.iconOnly).help(pin)
            let remove = model.ui("OverlayRemoveItemButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
            Button(remove, systemImage: "xmark") { model.remove([item]) }.labelStyle(.iconOnly).help(remove)
        }.buttonStyle(.borderless).padding(.horizontal, clipboard ? 0 : 8).padding(.vertical, 5).frame(minHeight: clipboard ? 44 : 48)
            .contentShape(Rectangle())
            .contextMenu { WorkspaceItemMenu(item: item, model: model, useSelection: false) }
    }
}
struct IslandQuickActions: View {
    let item: DropItem; let model: WorkspaceModel
    var body: some View {
        let partition = QuickActionRules.partition(available: QuickActionRules.localCapabilities([item]), items: [item], preferences: model.settings.quickActionPreferences)
        let actions = HStack(spacing: 8) {
            ForEach(partition.primary, id: \.self) { action in
                Button(model.ui(action.labelResource), systemImage: action.symbol) { model.perform(action, [item]) }
                    .help(model.ui(action.labelResource))
            }
        }.font(.caption).controlSize(.small)
        ViewThatFits(in: .horizontal) {
            actions.labelStyle(.titleAndIcon).fixedSize()
            actions.labelStyle(.iconOnly)
        }
    }
}

struct IslandMaterial: View {
    let appearance: IslandAppearanceSettings
    let radius: CGFloat
    let opaque: Bool
    let visible: Bool
    let expanded: CGFloat
    let cameraGap: CGFloat
    var cameraDepth: CGFloat? = nil

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: radius, style: .continuous)
        if opaque || appearance.glassStyle == .solid {
            shape.fill(.black)
        } else {
            ZStack {
                if appearance.glassStyle == .acrylic {
                    shape.fill(.regularMaterial)
                } else {
                    glass(in: shape)
                }
                // The glass extends to the outer ends of the capsule. Fade
                // only the camera join to black, leaving both wings translucent.
                if cameraGap > 0 {
                    let softness = min(24, cameraGap / 4)
                    let width = cameraGap + 2 * softness
                    LinearGradient(stops: [
                        .init(color: .clear, location: 0),
                        .init(color: .black, location: softness / width),
                        .init(color: .black, location: 1 - softness / width),
                        .init(color: .clear, location: 1)
                    ], startPoint: .leading, endPoint: .trailing)
                    .frame(width: width)
                    .mask {
                        if let cameraDepth {
                            VStack(spacing: 0) {
                                Color.black.frame(height: cameraDepth)
                                LinearGradient(colors: [.black, .clear], startPoint: .top, endPoint: .bottom)
                                    .frame(height: min(softness, 10))
                                Spacer(minLength: 0)
                            }.frame(maxHeight: .infinity, alignment: .top)
                        } else { Color.black }
                    }
                }
            }.clipShape(shape)
        }
    }

    private func glass(in shape: RoundedRectangle) -> some View {
        let clear = appearance.glassStyle == .glass
        let reversed = appearance.glassStyle == .invertedInk
        let lens: Glass = clear ? .clear : .regular
        return Color.clear
            .glassEffect(lens.tint(.black.opacity(appearance.glassTint)), in: shape)
            .overlay {
                if clear {
                    shape.fill(.black.opacity(0.36))
                } else {
                    shape.fill(LinearGradient(colors: [.black.opacity(0.38), .black.opacity(0.07), .white.opacity(0.08)],
                                              startPoint: reversed ? .bottomTrailing : .topLeading,
                                              endPoint: reversed ? .topLeading : .bottomTrailing))
                }
            }
            .overlay {
                if visible && appearance.opticalGlassEnabled {
                    OpticalGlass(appearance: appearance, radius: radius, visible: visible,
                                 expandedProgress: expanded, cameraGap: cameraGap).allowsHitTesting(false).accessibilityHidden(true)
                }
            }
            .overlay { shape.strokeBorder(.white.opacity(0.13), lineWidth: 0.7) }
    }
}
