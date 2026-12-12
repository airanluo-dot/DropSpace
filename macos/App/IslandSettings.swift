import AppKit
import CoreGraphics
import SwiftUI
import UniformTypeIdentifiers
import DropSpaceCore
import DropSpacePlatform

struct IslandSettings: View {
    let model: WorkspaceModel
    var body: some View {
        appearance
        SettingsGroup(model.ui("Mac.Island.Avoidance")) {
            SettingsRow(title: model.ui("Mac.Island.Layout")) {
                Picker(model.ui("Mac.Island.Layout"), selection: model.preference(\.islandAppearance.cameraLayout)) {
                    Text(model.ui("Mac.Island.SideBySide")).tag(IslandCameraLayout.sideBySide)
                    Text(model.ui("Mac.Island.Layered")).tag(IslandCameraLayout.layered)
                }.pickerStyle(.segmented).fixedSize()
                    .accessibilityIdentifier("island-camera-layout")
            }
            Text(model.ui(model.settings.islandAppearance.cameraLayout == .layered
                          ? "Mac.Island.LayeredHelp" : "Mac.Island.SideBySideHelp"))
                .font(.callout).foregroundStyle(.secondary)
            Text(model.ui("Mac.Island.AvoidanceHelp")).font(.callout).foregroundStyle(.secondary)
            IslandCaptureSwitch(model: model, key: \.measureNativeIsland, title: "Mac.Island.Measure",
                                detail: "Mac.Island.MeasureHelp", missing: "Mac.Island.MeasureDenied",
                                identifier: "island-measure-system")
            SettingsValueSlider(title: model.ui("Mac.Island.ExtraSpace"), model: model,
                                key: \.islandAppearance.nativeIslandPadding, range: 0...240, step: 2) { "\(Int($0)) pt" }
        }
        behavior
        IslandPositionSettings(model: model)
        DragSettings(model: model)
    }
    private var appearance: some View {
        SettingsGroup(model.ui("IslandAppearance")) {
            SettingsRow(title: model.ui("IslandMaterialStyle")) {
                Picker(model.ui("IslandMaterialStyle"), selection: model.preference(\.islandAppearance.glassStyle)) {
                    Text(model.ui("Mac.Island.Solid")).tag(IslandGlassStyle.solid)
                    Text(model.ui("IslandMaterialAcrylic")).tag(IslandGlassStyle.acrylic)
                    Text(model.ui("IslandGlassBlackGradient")).tag(IslandGlassStyle.ink)
                    Text(model.ui("IslandGlassInkReversed")).tag(IslandGlassStyle.invertedInk)
                    Text(model.ui("Mac.Island.LiquidGlass")).tag(IslandGlassStyle.glass)
                }.frame(maxWidth: 280, alignment: .trailing)
            }
            if [.ink, .invertedInk, .glass].contains(model.settings.islandAppearance.glassStyle) {
                GlassSettings(model: model)
            }
            SettingsRow(title: model.ui("IslandContentPriority")) {
                Picker(model.ui("IslandContentPriority"), selection: model.preference(\.islandContentPriority)) {
                    Text(model.ui("IslandContentPriorityMusic")).tag("music")
                    Text(model.ui("IslandContentPriorityTemporarySpace")).tag("space")
                }.frame(width: 224, alignment: .trailing)
            }
            SettingsRow(title: model.ui("IslandIdleDisplay")) {
                Picker(model.ui("IslandIdleDisplay"), selection: model.preference(\.islandAppearance.idleContent)) {
                    Text(model.ui("WidgetNone")).tag(IslandIdleContent.empty)
                    Text(model.ui("IslandIdleLogo")).tag(IslandIdleContent.logo)
                    Text(model.ui("IslandIdleTime")).tag(IslandIdleContent.clock)
                }.frame(width: 224, alignment: .trailing)
            }
            SettingsSwitch(model: model, title: "FloatingVertical.Text", key: \.verticalIsland)
            SettingsSwitch(model: model, title: "IslandResident", key: \.islandAppearance.resident)
            SettingsSwitch(model: model, title: "IslandHideWhileMusicWindowVisible", key: \.islandAppearance.hideIslandWhenMusicWindowVisible)
        }
    }
    private var behavior: some View {
        VStack(spacing: 10) {
            SettingsSwitch(model: model, title: "IslandForceShowOverFullscreen", key: \.islandAppearance.forceShowOverFullscreen,
                           help: "IslandForceShowOverFullscreenDescription")
            SettingsValueSlider(title: model.ui("IslandHideDelay"), model: model, key: \.islandHideDelaySeconds,
                                range: 0...10, step: 1) { model.ui("IslandDelaySeconds", String(Int($0))) }
            SettingsValueSlider(title: model.ui("IslandCompactScale"), model: model, key: \.islandAppearance.compactScale,
                                range: 0.5...2, step: 0.1) { String(format: "%.1f×", $0) }
            SettingsValueSlider(title: model.ui("IslandExpandedScale"), model: model, key: \.islandAppearance.expandedScale,
                                range: 0.5...2, step: 0.1) { String(format: "%.1f×", $0) }
            SettingsSwitch(model: model, title: "IslandRightHoldMove", key: \.islandAppearance.rightClickHoldToMove)
            SettingsRow(title: model.ui("MotionTitle.Text")) {
                Picker(model.ui("MotionTitle.Text"), selection: model.preference(\.overlayMotion)) {
                    Text(model.ui("MotionSystem.Content")).tag(Motion.system)
                    Text(model.ui("MotionFull.Content")).tag(Motion.full)
                    Text(model.ui("MotionReduced.Content")).tag(Motion.reduced)
                }.frame(width: 224, alignment: .trailing)
            }
        }
    }
}

private struct IslandPositionSettings: View {
    let model: WorkspaceModel
    @State private var screens = NSScreen.screens
    @State private var selectedID = ""
    @State private var x = ""
    @State private var y = ""
    private var stable: [NSScreen] { screens.filter { UUID(uuidString: IslandController.screenKey($0)) != nil } }
    private var selected: NSScreen? { screens.first { IslandController.screenKey($0) == selectedID } }
    private var saved: MonitorPlacement? { model.settings.overlayPlacements[selectedID] }

    var body: some View {
        SettingsGroup(model.ui("IslandPlacementTitle.Text")) {
            SettingsRow(title: model.ui("MonitorTitle.Text")) {
                Picker(model.ui("MonitorTitle.Text"), selection: model.preference(\.overlayMonitor)) {
                    Text(model.ui("MonitorAutomatic.Content")).tag("automatic")
                    Text(model.ui("MonitorPrimary.Content")).tag("primary")
                    ForEach(stable, id: \.self) { screen in
                        Text(screen.localizedName).tag(IslandController.screenKey(screen))
                    }
                    if !["automatic", "primary"].contains(model.settings.overlayMonitor),
                       !stable.contains(where: { IslandController.screenKey($0) == model.settings.overlayMonitor }) {
                        Text(model.ui("StorageUnavailable")).tag(model.settings.overlayMonitor)
                    }
                }.frame(width: 224, alignment: .trailing).help(model.ui("MonitorDescription.Text"))
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 12) {
                    Picker(model.ui("IslandPlacementTitle.Text"), selection: $selectedID) {
                        ForEach(screens, id: \.self) { screen in
                            Text(screen.localizedName).tag(IslandController.screenKey(screen))
                        }
                    }
                    if let selected, UUID(uuidString: selectedID) != nil {
                        Text(model.ui(saved?.custom == true ? "IslandPlacementCustom.Content" : "IslandPlacementAutomatic.Content"))
                            .foregroundStyle(.secondary)
                        HStack(spacing: 12) {
                            coordinate("X", $x)
                            coordinate("Y", $y)
                            Button(model.ui("ApplyIslandPlacementButton.Content"), systemImage: "checkmark") { apply(to: selected) }
                                .disabled(coordinates == nil)
                            Button(model.ui("ResetIslandPlacementButton.Content"), systemImage: "arrow.counterclockwise") {
                                model.update { $0.overlayPlacements.removeValue(forKey: selectedID) }
                                reset(selected, placement: nil)
                            }
                        }
                        Button(model.ui("AdjustIslandPlacementButton.Content"), systemImage: "arrow.up.and.down.and.arrow.left.and.right") {
                            model.island?.beginPositionEdit(displayID: selectedID)
                        }
                        Text(model.ui("Mac.Island.Coordinates")).font(.caption).foregroundStyle(.secondary)
                    } else {
                        Text(model.ui("OverlayPlacementPersistenceWarning.Text")).foregroundStyle(.secondary)
                    }
                }
            }
        }
        .onAppear { load(choose: true) }
        .onChange(of: model.settings.overlayMonitor) { _, _ in load(choose: true) }
        .onChange(of: selectedID) { _, _ in load(choose: false) }
        .onChange(of: saved) { _, _ in load(choose: false) }
        .onChange(of: model.settings.islandAppearance.compactScale) { _, _ in
            if saved?.custom != true { load(choose: false) }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didChangeScreenParametersNotification)) { _ in
            screens = NSScreen.screens
            load(choose: selected == nil)
        }
    }
    private func coordinate(_ axis: String, _ value: Binding<String>) -> some View {
        HStack {
            Text(axis)
            TextField(axis, text: value)
                .textFieldStyle(.roundedBorder)
                .onExitCommand { load(choose: false) }
                .onSubmit { if let selected { apply(to: selected) } }
                .onKeyPress(.upArrow) { nudge(value, axis: axis, by: 10); return .handled }
                .onKeyPress(.downArrow) { nudge(value, axis: axis, by: -10); return .handled }
        }
    }
    private func nudge(_ value: Binding<String>, axis: String, by delta: Double) {
        guard let screen = selected else { return }
        let limit = axis == "X" ? screen.frame.width : screen.frame.height
        let current = Double(value.wrappedValue) ?? 0
        value.wrappedValue = String(Int(min(limit, max(0, current + delta)).rounded()))
    }
    private var coordinates: CGPoint? {
        guard let x = Double(x), let y = Double(y), x.isFinite, y.isFinite else { return nil }
        return CGPoint(x: x, y: y)
    }
    private func load(choose: Bool) {
        if choose, let target = model.island?.preferredDisplay ?? screens.first {
            selectedID = IslandController.screenKey(target)
        }
        if let selected { reset(selected, placement: saved) }
    }
    private func reset(_ screen: NSScreen, placement: MonitorPlacement?) {
        let custom = placement.flatMap { $0.custom ? $0 : nil }
        let housing = screen.islandHousing
        let proposed = screen.islandViewport(compactScale: model.settings.islandAppearance.compactScale).anchor(below: nil)
        let center = housing?.camera.midX ?? proposed.x
        let top = housing?.top ?? proposed.y
        x = String(Int((custom?.x ?? center - screen.frame.minX).rounded()))
        y = String(Int((custom?.y ?? screen.frame.maxY - top).rounded()))
    }
    private func apply(to screen: NSScreen) {
        guard let point = coordinates else { return }
        let placement = MonitorPlacement(custom: true, x: min(screen.frame.width, max(0, point.x)),
                                         y: min(screen.frame.height, max(0, point.y)))
        model.island?.savePosition(placement, on: screen)
    }
}

private struct DragSettings: View {
    let model: WorkspaceModel
    @State private var copied = false
    var body: some View {
        SettingsGroup(model.ui("FileDragWakeModeTitle.Text")) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 8) {
                    Picker(model.ui("FileDragWakeModeTitle.Text"), selection: model.preference(\.fileDragWakeMode)) {
                        Text(model.ui("FileDragWakeModeSmart.Content")).tag(DragWakeMode.smart)
                        Text(model.ui("FileDragWakeModeClassic.Content")).tag(DragWakeMode.classicTopEdge)
                        Text(model.ui("FileDragWakeModeDisabled.Content")).tag(DragWakeMode.disabled)
                    }
                    Text(model.ui("Mac.Drag.ModeHelp")).font(.callout).foregroundStyle(.secondary)
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 8) {
                    Text(model.ui("SmartDragExclusionsTitle.Text"))
                    HStack {
                        SettingTextField(title: model.ui("SmartDragExclusionsTitle.Text"), model: model, key: \.excludedNames)
                            .textFieldStyle(.roundedBorder)
                        let addTitle = model.ui("AddButton.Content") + " · " + model.ui("SmartDragExclusionsTitle.Text")
                        Button(addTitle, systemImage: "plus", action: addApp)
                            .labelStyle(.iconOnly).accessibilityLabel(addTitle).help(addTitle)
                    }
                    Text(model.ui("Mac.Drag.Exclusions")).font(.callout).foregroundStyle(.secondary)
                }
            }
            Button(model.ui("CopyDragCompatibilityReportButton.Content"), systemImage: "doc.on.doc") {
                guard let report = model.island?.drag.compatibilityReport, let clipboard = model.clipboard else { return }
                do { try clipboard.copySensitive(report); copied = true }
                catch { model.error = error.localizedDescription }
            }
            if copied { Text(model.ui("DragCompatibilityReportCopied")).foregroundStyle(.secondary) }
        }
    }
    private func addApp() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.applicationBundle]
        panel.canChooseDirectories = false
        panel.directoryURL = URL(fileURLWithPath: "/Applications")
        panel.begin { result in
            guard result == .OK, let url = panel.url else { return }
            let id = Bundle(url: url)?.bundleIdentifier ?? url.deletingPathExtension().lastPathComponent
            model.update { $0.excludedNames = $0.excludedNames + ", " + id }
        }
    }
}

private extension AppSettings {
    var islandHideDelaySeconds: Double {
        get { Double(islandAppearance.hideDelayMilliseconds) / 1000 }
        set { islandAppearance.hideDelayMilliseconds = Int(newValue.rounded()) * 1000 }
    }
    var verticalIsland: Bool {
        get { islandAppearance.orientation == .vertical }
        set { islandAppearance.orientation = newValue ? .vertical : .horizontal }
    }
    var excludedNames: String {
        get { smartDragExcludedProcesses.joined(separator: ", ") }
        set {
            var seen = Set<String>()
            smartDragExcludedProcesses = newValue.components(separatedBy: CharacterSet(charactersIn: ",，\n"))
                .map { $0.trimmingCharacters(in: .whitespaces) }
                .filter { !$0.isEmpty && seen.insert($0.lowercased()).inserted }
        }
    }
}

/// Only a direct click on this control can request Screen Recording access.
/// Loading a profile or changing the style never prompts for authorization.
private struct IslandCaptureSwitch: View {
    let model: WorkspaceModel
    let key: WritableKeyPath<IslandAppearanceSettings, Bool>
    let title: String
    let detail: String
    let missing: String
    let identifier: String
    @State private var denied = false
    private var isEnabled: Bool { model.settings.islandAppearance[keyPath: key] }
    var body: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 8) {
                Toggle(isOn: controlBinding(get: { isEnabled }, set: enable)) {
                    SettingsSwitchLabel(model: model, title: title, help: detail)
                }.toggleStyle(.switch).accessibilityIdentifier(identifier)
                if denied {
                    Text(model.ui(missing)).foregroundStyle(.secondary)
                    if let settings = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture") {
                        Link(model.ui("Mac.SystemSettings"), destination: settings)
                    }
                }
            }
        }
        .onAppear { denied = isEnabled && !CGPreflightScreenCaptureAccess() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            if isEnabled || denied { denied = !CGPreflightScreenCaptureAccess() }
        }
    }
    private func enable(_ enabled: Bool) {
        if enabled && !(CGPreflightScreenCaptureAccess() || CGRequestScreenCaptureAccess()) {
            denied = true
            return
        }
        denied = false
        model.update { $0.islandAppearance[keyPath: key] = enabled }
    }
}

private struct GlassSettings: View {
    let model: WorkspaceModel
    var body: some View {
        IslandCaptureSwitch(model: model, key: \.opticalGlassEnabled, title: "Mac.Glass.Optical",
                            detail: "Mac.Glass.CaptureHelp", missing: "Mac.Glass.AccessMissing",
                            identifier: "island-optical-glass")
        if model.settings.islandAppearance.opticalGlassEnabled {
            SettingsValueSlider(title: model.ui("IslandGlassBlur"), model: model, key: \.islandAppearance.liquidGlassBlur,
                                range: 0...30, step: 1) { String(Int($0)) }
            percent("IslandGlassRefraction", \.islandAppearance.liquidGlassRefraction, 0...400, 10)
            SettingsValueSlider(title: model.ui("IslandGlassRefractionWidth"), model: model,
                                read: { $0.islandAppearance.liquidGlassRefractionWidth / 2 },
                                write: { $0.islandAppearance.liquidGlassRefractionWidth = $1 * 2 },
                                range: 25...150, step: 5) { "\(Int($0))%" }
            SettingsValueSlider(title: model.ui("IslandGlassDispersion"), model: model, key: \.islandAppearance.liquidGlassDispersion,
                                range: 0...100, step: 5) { String(Int($0)) }
            percent("IslandGlassDarkOverlay", \.islandAppearance.liquidGlassDarkOverlay, 0...200, 10)
            SettingsRow(title: model.ui("IslandGlassRefreshRate")) {
                Picker(model.ui("IslandGlassRefreshRate"), selection: model.preference(\.islandAppearance.liquidGlassRefreshRate)) {
                    Text(model.ui("IslandGlassRefreshStandard")).tag(IslandGlassRefreshRate.standard)
                    Text(model.ui("IslandGlassRefreshHigh")).tag(IslandGlassRefreshRate.high)
                    Text(model.ui("IslandGlassRefreshVeryHigh")).tag(IslandGlassRefreshRate.veryHigh)
                    Text(model.ui("IslandGlassRefreshUltra")).tag(IslandGlassRefreshRate.ultra)
                }.frame(maxWidth: 280, alignment: .trailing)
            }
        } else {
            SettingsValueSlider(title: model.ui("Mac.Island.Tint"), model: model, key: \.islandAppearance.glassTint,
                                range: 0...1, step: 0.05) { "\(Int(($0 * 100).rounded()))%" }
        }
    }

    private func percent(_ title: String, _ key: WritableKeyPath<AppSettings, Double>, _ range: ClosedRange<Double>,
                         _ step: Double) -> some View {
        SettingsValueSlider(title: model.ui(title), model: model, key: key, range: range, step: step) { "\(Int($0))%" }
    }
}
