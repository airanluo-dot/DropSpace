import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

@MainActor @Observable final class WidgetRuntime {
    let metrics = SystemMetrics()
    var onTimerCompleted: ((String) -> Void)?
    private(set) var stopwatchStarted: ContinuousClock.Instant?
    private var elapsed = Duration.zero
    private var focus = WidgetCountdown(seconds: 25 * 60)
    private var countdown = WidgetCountdown(seconds: 5 * 60)
    @ObservationIgnored private var alarms = [WidgetID: Task<Void, Never>]()

    func setVisible(_ visible: Bool) {
        if visible { metrics.start() } else { metrics.stop() }
    }
    var stopwatchSeconds: Int {
        let current = stopwatchStarted.map { $0.duration(to: .now) } ?? .zero
        return Int((elapsed + current).components.seconds)
    }
    func toggleStopwatch() {
        if let start = stopwatchStarted { elapsed += start.duration(to: .now); stopwatchStarted = nil }
        else { stopwatchStarted = .now }
    }
    func resetStopwatch() { stopwatchStarted = nil; elapsed = .zero }
    func timer(_ id: WidgetID) -> WidgetCountdown { id == .focusTimer ? focus : countdown }
    func editTimer(_ id: WidgetID, _ change: (inout WidgetCountdown) -> Void) {
        alarms.removeValue(forKey: id)?.cancel()
        if id == .focusTimer { change(&focus) } else { change(&countdown) }
        guard let deadline = timer(id).deadline else { return }
        alarms[id] = Task { [weak self] in
            do { try await Task.sleep(until: deadline, clock: .continuous) } catch { return }
            guard let self, !Task.isCancelled, timer(id).deadline == deadline else { return }
            alarms.removeValue(forKey: id)
            if id == .focusTimer { focus.complete() } else { countdown.complete() }
            onTimerCompleted?(id.titleKey)
        }
    }
    func stopTimers() {
        for alarm in alarms.values { alarm.cancel() }
        alarms.removeAll()
    }
    static func openCalculator() async throws {
        let url = URL(fileURLWithPath: "/System/Applications/Calculator.app")
        _ = try await NSWorkspace.shared.openApplication(at: url, configuration: .init())
    }
}

extension WidgetID {
    var symbol: String {
        switch self {
        case .clock: "clock"
        case .calendar: "calendar"
        case .resourceUsage: "cpu"
        case .settings: "gearshape"
        case .battery: "battery.75percent"
        case .uptime: "power"
        case .stopwatch: "stopwatch"
        case .clipboardPause: "doc.on.clipboard"
        case .utcClock: "globe"
        case .focusTimer: "moon"
        case .countdown: "timer"
        case .diskSpace: "internaldrive"
        case .networkStatus: "network"
        case .calculator: "plus.forwardslash.minus"
        case .pinnedItems: "pin"
        case .weekProgress: "calendar.day.timeline.left"
        case .musicWindow: "music.note"
        }
    }
}

struct WidgetGrid: View {
    let model: WorkspaceModel
    let runtime: WidgetRuntime
    var body: some View {
        let layout = model.settings.widgets.layout
        TimelineView(.periodic(from: .now, by: 1)) { context in
            Group {
                if layout.expanded.isEmpty {
                    Button(model.ui("WidgetsEmpty.Text"), systemImage: "plus.square.dashed") { model.settingsSection = "Widgets"; model.openSettings?() }
                        .buttonStyle(.borderless)
                } else {
                    grid(layout.expanded, date: context.date)
                        // Leave room for the optional module strip plus a small
                        // visual gap, including on a fully occupied fourth row.
                        .padding(.bottom, model.modules?.contributions.isEmpty == false ? 12 : 0)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .overlay(alignment: .top) {
                // Compact slots belong to the explicitly opened widget surface.
                // Keep the upper-right search and collapse buttons clear.
                HStack(spacing: 0) {
                    ForEach(layout.compact.indices, id: \.self) { index in
                        compact(layout.compact[index], date: context.date)
                            .frame(maxWidth: .infinity, alignment: index == 0 ? .leading : index == 1 ? .center : .trailing)
                            .accessibilityIdentifier("island-compact-\(index)")
                    }
                }
                .padding(.trailing, 52).frame(height: 20)
                .font(.caption).monospacedDigit().lineLimit(1).minimumScaleFactor(0.75)
                .offset(y: -27).allowsHitTesting(false)
            }
        }
    }
    private func grid(_ placements: [WidgetPlacement], date: Date) -> some View {
        GeometryReader { geometry in
            let stepX = max(8, (geometry.size.width + 8) / 8)
            let stepY = max(8, (geometry.size.height + 8) / 4)
            ZStack(alignment: .topLeading) {
                ForEach(placements) { item in
                    WidgetTile(item: item, model: model, runtime: runtime, date: date)
                        .frame(width: CGFloat(item.size.columns) * stepX - 8, height: CGFloat(item.size.rows) * stepY - 8)
                        .background(.quaternary.opacity(0.75), in: RoundedRectangle(cornerRadius: 14))
                        .offset(x: CGFloat(item.column) * stepX, y: CGFloat(item.row) * stepY)
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        }
    }
    @ViewBuilder private func compact(_ item: WidgetID?, date: Date) -> some View {
        switch item {
        case .clock:
            Text(date, style: .time)
        case .resourceUsage:
            let cpu = runtime.metrics.cpuPercent.map { "\(Int($0.rounded()))%" } ?? "—"
            let ram = runtime.metrics.memoryPercent.map { "\(Int($0.rounded()))%" } ?? "—"
            Text("CPU \(cpu) · RAM \(ram)")
        default:
            Color.clear.accessibilityHidden(true)
        }
    }
}

private struct WidgetTile: View {
    let item: WidgetPlacement
    let model: WorkspaceModel
    let runtime: WidgetRuntime
    let date: Date
    @State private var launch: Task<Void, Never>?
    @State private var failed = false
    @State private var customDuration = false
    @State private var seconds = ""
    @Environment(\.locale) private var locale
    private var id: WidgetID { item.id }
    private var name: String { model.ui(id.titleKey) }
    private var metrics: SystemMetrics { runtime.metrics }
    private var tall: Bool { item.size.rows > 1 }
    private var single: Bool { item.size.columns == 1 }

    var body: some View {
        content.padding(4).font(.callout).minimumScaleFactor(0.7).buttonStyle(.plain)
            .help(actionLabel)
            .accessibilityIdentifier("island-widget-" + id.rawValue)
            .onDisappear { launch?.cancel(); launch = nil; failed = false }
    }
    @ViewBuilder private var content: some View {
        switch id {
        case .settings, .pinnedItems, .calculator, .musicWindow, .clipboardPause:
            actionTile
        case .focusTimer, .countdown: timerControls
        case .stopwatch: stopwatch
        case .clock, .utcClock, .calendar: calendarTile
        default: metricTile
        }
    }

    private var actionLabel: String {
        if failed { return model.ui(id == .clipboardPause ? "NativeSettingsSaveFailed" : "WidgetLaunchFailed") }
        if id == .clipboardPause { return model.ui(model.settings.clipboardPaused ? "ClipboardIslandResume" : "ClipboardIslandPause") }
        return name
    }
    private var actionTile: some View {
        Button(action: activate) {
            VStack(spacing: 4) {
                if id != .settings && !failed {
                    Text(actionLabel).font(.caption2).multilineTextAlignment(.center).lineLimit(2)
                }
                if failed { Text(actionLabel).font(.caption) }
                else {
                    Image(systemName: id.symbol)
                        .font(.system(size: 18, weight: .medium))
                        .overlay(alignment: .bottomTrailing) {
                            if id == .clipboardPause {
                                Image(systemName: model.settings.clipboardPaused ? "play.circle.fill" : "pause.circle.fill")
                                    .font(.system(size: 12)).symbolRenderingMode(.palette)
                                    .foregroundStyle(.background, .primary).offset(x: 5, y: 3)
                            }
                        }
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity).contentShape(Rectangle())
        }
        .disabled(launch != nil).accessibilityLabel(actionLabel).help(actionLabel)
    }
    private func activate() {
        guard launch == nil else { return }
        failed = false
        switch id {
        case .calculator:
            launch = Task {
                defer { if !Task.isCancelled { launch = nil } }
                do { try await WidgetRuntime.openCalculator() }
                catch { if !Task.isCancelled { failed = true } }
            }
        case .settings: model.openSettings?()
        case .musicWindow: model.musicWindow.show(model)
        case .pinnedItems:
            model.search = ""
            model.clearFilters()
            model.section = "pinned"
            model.resetQuery()
            model.openMainWindow?()
        case .clipboardPause:
            launch = Task {
                do { try await model.updateChecked { $0.clipboardPaused.toggle() } }
                catch { if !Task.isCancelled { failed = true } }
                if !Task.isCancelled { launch = nil }
            }
        default: break
        }
    }

    @ViewBuilder private var calendarTile: some View {
        VStack(spacing: 3) {
            if id == .calendar {
                if tall { Text(date, format: .dateTime.weekday(.wide)).font(.caption).foregroundStyle(.secondary) }
                Text(date, format: .dateTime.day()).font(tall ? .largeTitle : .title3).fontWeight(.semibold)
                if tall { Text(date, format: .dateTime.month(.wide)) }
            } else {
                if !single { caption }
                if id == .utcClock {
                    Text(date.formatted(Date.FormatStyle(date: .omitted, time: .shortened, locale: locale,
                                                        timeZone: TimeZone(secondsFromGMT: 0)!)) + " UTC")
                } else {
                    Text(date, style: .time).font(tall ? .title : .body).fontWeight(.medium)
                    if tall { Text(date, format: .dateTime.month().day().weekday()).font(.caption) }
                }
            }
        }.lineLimit(1).monospacedDigit().accessibilityElement(children: .combine)
    }
    private var caption: some View {
        Label(name, systemImage: id.symbol).font(.caption2).foregroundStyle(.secondary).lineLimit(1)
    }
    private var metricTile: some View {
        VStack(spacing: 3) {
            if id == .battery && !single { Text(name).font(.caption2).foregroundStyle(.secondary) }
            else if !single && (tall || id != .resourceUsage) { caption }
            switch id {
            case .resourceUsage:
                pct("CPU", value: metrics.cpuPercent)
                pct("RAM", value: metrics.memoryPercent)
            case .battery:
                HStack(spacing: 3) {
                    Image(systemName: metrics.charging ? "battery.100percent.bolt" : batteryIcon)
                    Text(metrics.batteryPercent.map { "\($0)%" } ?? (metrics.onExternalPower ? "AC" : "—"))
                }
            case .uptime: Text(digits(Int(metrics.uptime)))
            case .diskSpace:
                Text(metrics.diskAvailable.map { ByteCountFormatter.string(fromByteCount: $0, countStyle: .file) } ?? "—")
            case .networkStatus:
                Text(metrics.online ? model.ui("WidgetNetworkConnected") : model.ui("WidgetNetworkDisconnected"))
            case .weekProgress:
                let calendar = Calendar(identifier: .iso8601)
                let week = calendar.component(.weekOfYear, from: date)
                let weekday = (calendar.component(.weekday, from: date) + 5) % 7
                let time = calendar.dateComponents([.hour, .minute, .second], from: date)
                let daySeconds = (time.hour ?? 0) * 3600 + (time.minute ?? 0) * 60 + (time.second ?? 0)
                let percent = Int((Double(weekday) + Double(daySeconds) / 86_400) * 100 / 7)
                Text("\(week) · \(percent)%")
                ProgressView(value: Double(percent), total: 100).controlSize(.mini)
            default: EmptyView()
            }
        }.monospacedDigit().lineLimit(1).accessibilityElement(children: .combine)
    }
    private var batteryIcon: String {
        let fraction = ((metrics.batteryPercent ?? 100) + 12) / 25
        return "battery.\(fraction * 25)percent"
    }
    private func pct(_ label: String, value: Double?) -> some View {
        HStack {
            Text(label)
            Spacer(minLength: 4)
            Text(value.map { "\(Int($0.rounded()))%" } ?? "—")
        }.padding(.horizontal, 6)
    }
    private var stopwatch: some View {
        VStack(spacing: 6) {
            if tall { caption }
            HStack(spacing: 6) {
                Text(digits(runtime.stopwatchSeconds)).monospacedDigit().lineLimit(1)
                timerAction(runtime.stopwatchStarted != nil, action: runtime.toggleStopwatch)
                Button(action: runtime.resetStopwatch) {
                    Label(model.ui("StopwatchReset.Text"), systemImage: "arrow.counterclockwise")
                        .labelStyle(.iconOnly).frame(width: 24, height: 24).contentShape(Rectangle())
                }.help(model.ui("StopwatchReset.Text"))
            }
        }.contextMenu {
            Button(model.ui("StopwatchReset.Text"), systemImage: "arrow.counterclockwise", action: runtime.resetStopwatch)
        }
    }
    private var timerControls: some View {
        let timer = runtime.timer(id)
        let text = digits(timer.remainingSeconds(), totalMinutes: true)
        return VStack(spacing: 2) {
            caption
            HStack(spacing: 6) {
                Menu { durationMenu } label: {
                    Text(text).monospacedDigit().lineLimit(1).frame(maxWidth: .infinity)
                }.menuStyle(.borderlessButton)
                    .help(model.ui("WidgetTimerDurationHelp"))
                    .accessibilityLabel(name + " · " + model.ui("WidgetTimerDuration")).accessibilityValue(text)
                timerAction(timer.deadline != nil) { runtime.editTimer(id) { $0.toggle() } }
            }
        }
        .contextMenu { durationMenu }
        .popover(isPresented: $customDuration) {
            VStack(alignment: .leading, spacing: 8) {
                Text(model.ui("Mac.Widget.Seconds"))
                HStack {
                    TextField(model.ui("Mac.Widget.Seconds"), text: $seconds)
                        .textFieldStyle(.roundedBorder).frame(width: 100)
                        .onExitCommand { customDuration = false }
                    Button(model.ui("HotkeySave"), systemImage: "checkmark") {
                        guard let duration = customSeconds else { return }
                        runtime.editTimer(id) { $0 = .init(seconds: duration) }
                        customDuration = false
                    }.disabled(customSeconds == nil).keyboardShortcut(.defaultAction)
                }
                if customSeconds == nil {
                    Label("1…86400", systemImage: "exclamationmark.triangle").foregroundStyle(.red)
                }
            }.padding()
        }
    }
    private var customSeconds: Int? {
        guard let duration = Int(seconds.trimmingCharacters(in: .whitespaces)), (1...86_400).contains(duration) else { return nil }
        return duration
    }
    @ViewBuilder private var durationMenu: some View {
        ForEach(WidgetCountdown.minutePresets, id: \.self) { minutes in
            Button {
                runtime.editTimer(id) { $0 = .init(seconds: minutes * 60) }
            } label: {
                let text = model.ui("WidgetTimerMinutesFormat", String(minutes))
                if runtime.timer(id).duration == minutes * 60 { Label(text, systemImage: "checkmark") }
                else { Text(text) }
            }
        }
        Button(model.ui("Mac.Widget.Custom"), systemImage: "timer") { seconds = String(runtime.timer(id).duration); customDuration = true }
        Divider()
        Button(model.ui("WidgetTimerReset.Text"), systemImage: "arrow.counterclockwise") { runtime.editTimer(id) { $0.reset() } }
    }
    private func timerAction(_ running: Bool, action: @escaping () -> Void) -> some View {
        let label = model.ui(running ? "StopwatchPause" : "StopwatchStart")
        return Button(action: action) {
            Label(label, systemImage: running ? "pause.fill" : "play.fill")
                .labelStyle(.iconOnly).frame(width: 24, height: 24).contentShape(Rectangle())
        }.accessibilityLabel(name + " · " + label).help(label)
    }
    private func digits(_ seconds: Int, totalMinutes: Bool = false) -> String {
        if !totalMinutes && seconds >= 3600 { return String(format: "%d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60) }
        return String(format: "%02d:%02d", seconds / 60, seconds % 60)
    }
}
