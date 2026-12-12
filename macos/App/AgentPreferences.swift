import Foundation
import UserNotifications
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

extension AgentCommandHandler {
    func settings(_ command: String, _ args: AgentArguments) async throws -> AgentJSON {
        switch command {
        case "settings.open":
            let page = try args.string("page", max: 40)
            guard page != "Agents", SettingsView.allPages.contains(page) else { throw AgentError.invalid("Unknown or local-only page.") }
            model.settingsSection = page
            model.openSettings?()
            return .done
        case "settings.get":
            return .object(["settings": try AgentSettings.projection(model.settings),
                            "writableFields": .array(AgentSettings.writable.sorted().map(AgentJSON.string))])
        case "settings.patch":
            guard let patch = args["patch"] else { throw AgentError.invalid("Missing patch.") }
            return try await patchSettings(patch)
        case "storage.status":
            let root = model.paths.root
            let bytes = try await SettingsStorage.shared.size(of: root)
            let summary = model.ui("StorageSummary", ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file))
            return .object(["storagePath": .string(root.path), "storageSummary": .string(summary), "bytes": .int(bytes)])
        case "widgets.calculator":
            try await WidgetRuntime.openCalculator()
            return .object(["opened": .bool(true)])
        case "widgets.state", "widgets.timer", "widgets.stopwatch":
            guard let runtime = model.island?.runtime else { throw AgentError.unavailable("Widgets unavailable.") }
            return try widgetState(runtime, command, args)
        default: throw AgentError.unknown
        }
    }

    private func patchSettings(_ patch: AgentJSON) async throws -> AgentJSON {
        let previous = model.settings
        var next = try AgentSettings.applying(patch, to: previous)
        if next.lyrics.aiTranslationEnabled && (!previous.lyrics.aiTranslationEnabled || previous.lyrics.aiModelID != next.lyrics.aiModelID) {
            let id = next.lyrics.aiModelID
            let available = try await model.aiModels?.store.inspect(id)
            try Task.checkCancellation()
            guard available?.installed == true, available?.enabled == true, available?.pendingCleanup == false else {
                model.openComponentSettings()
                return .object(["status": .string("pending_confirmation"), "page": .string("DLC"),
                                "operation": .string("install_ai_lyrics_model"),
                                "nextStep": .object(["command": .string("dlc.download"), "id": .string(id)])])
            }
            next.lyrics.enabled = true
            next.lyrics.secondaryLyrics = true
        }
        let switchesOnline = next.lyrics.enabled && !next.lyrics.localOnly && (!previous.lyrics.enabled || previous.lyrics.localOnly)
        if switchesOnline {
            guard try await confirm("settings.online_lyrics", model.ui("LyricsOnlinePrivacyHelp")) else { return .cancelled }
        }
        if next.systemActivities.showApplicationNotifications && !previous.systemActivities.showApplicationNotifications {
            model.openMainWindow?()
            guard try await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) else {
                return .object(["status": .string("permission_denied"), "operation": .string("enable_application_notifications")])
            }
        }
        guard previous == model.settings else {
            throw AgentError("settings_changed", "Settings changed during confirmation. Read current preferences and retry.")
        }
        try await setSettings { $0 = next }
        return .object(["status": .string("completed"), "settings": try AgentSettings.projection(model.settings)])
    }

    private func widgetState(_ runtime: WidgetRuntime, _ command: String, _ args: AgentArguments) throws -> AgentJSON {
        if command == "widgets.timer" {
            let id: WidgetID
            switch try args.string("timer", max: 32).lowercased() {
            case "focustimer": id = .focusTimer
            case "countdown": id = .countdown
            default: throw AgentError.invalid("Unknown timer.")
            }
            switch try args.string("operation", max: 32) {
            case "toggle": runtime.editTimer(id) { $0.toggle() }
            case "reset": runtime.editTimer(id) { $0.reset() }
            case "duration":
                let minutes = try args.int("minutes", default: 5, range: 1...1440)
                runtime.editTimer(id) { $0 = WidgetCountdown(seconds: minutes * 60) }
            default: throw AgentError.invalid("Unknown operation.")
            }
        } else if command == "widgets.stopwatch" {
            switch try args.string("operation", max: 32) {
            case "toggle": runtime.toggleStopwatch()
            case "reset": runtime.resetStopwatch()
            default: throw AgentError.invalid("Unknown operation.")
            }
        }
        func state(_ timer: WidgetCountdown) -> AgentJSON {
            .object(["durationSeconds": .int(timer.duration), "remainingSeconds": .int(timer.remainingSeconds()),
                     "running": .bool(timer.deadline != nil)])
        }
        let elapsed = runtime.stopwatchSeconds
        var values: [String: AgentJSON] = [
            "stopwatchText": .string(String(format: "%02d:%02d:%02d", elapsed / 3600, elapsed / 60 % 60, elapsed % 60)),
            "stopwatchRunning": .bool(runtime.stopwatchStarted != nil),
            "focusTimer": state(runtime.timer(.focusTimer)), "countdown": state(runtime.timer(.countdown))
        ]
        if command == "widgets.state" {
            let metrics = runtime.metrics
            values["enabled"] = .bool(model.settings.widgets.enabled)
            values["layout"] = try .value(model.settings.widgets.layout)
            values["snapshot"] = .object([
                "cpuPercent": metrics.cpuPercent.map(AgentJSON.double) ?? .null,
                "memoryUsed": .int(metrics.memoryUsed), "memoryTotal": .int(metrics.memoryTotal),
                "batteryPercent": metrics.batteryPercent.map { .int($0) } ?? .null,
                "charging": .bool(metrics.charging), "onExternalPower": .bool(metrics.onExternalPower),
                "diskAvailable": metrics.diskAvailable.map { .int($0) } ?? .null, "uptimeSeconds": .double(metrics.uptime),
                "online": .bool(metrics.online), "interface": .string(metrics.interface)
            ])
        }
        return .object(values)
    }
}
