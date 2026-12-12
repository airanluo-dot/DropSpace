import Foundation

/// Same user-editable preferences as Settings. Onboarding, authorization, service URLs,
/// installation state and the Relay directory list have their own owners.
public enum AgentSettings {
    public static let writable: Set<String> = [
        "islandActivity", "lyrics", "islandAppearance", "islandContentPriority", "systemActivities", "widgets",
        "automaticDownloadConnections", "maxDownloadConnections", "maxConcurrentDownloads",
        "downloadSpeedLimitBytesPerSecond", "defaultDownloadDirectory", "clipboardPaused", "captureImages",
        "captureFiles", "captureFolders", "startAtLogin", "retentionDays", "retentionItemCount", "maxImageBytes",
        "maxImagePixels", "maxClipboardFileBytes", "maxClipboardFileTotalBytes", "maxClipboardFileItems",
        "maxTextCharacters", "theme", "language", "lyricsTranslationTarget", "closeBehavior", "launchPage",
        "overlayMotion", "overlayMonitor", "fileDragWakeMode", "overlayPlacements", "quickActionPreferences",
        "quickPanelHotkey", "musicWindowHotkey", "keyboardShortcuts", "smartDragExcludedProcesses",
        "autoCheckForUpdates", "autoDownloadUpdates", "autoInstallUpdates", "updateChannel", "enableDeviceHandoff",
        "enableCrossDeviceClipboard", "enableNearbySharing", "enableInternetSharing", "defaultClipboardSyncMode",
        "clipboardPeerModes", "showFileRelaySettingsPage", "showDeviceSharingSettingsPage"
    ]
    public static func projection(_ settings: AppSettings) throws -> AgentJSON {
        var data = try AgentJSON.value(settings).fields().filter { writable.contains($0.key) }
        var activity = try data["islandActivity"]?.fields() ?? [:]
        activity.removeValue(forKey: "accessibilityPlayerIDs")
        activity.removeValue(forKey: "previewPlayerIDs")
        data["islandActivity"] = .object(activity)
        var appearance = try data["islandAppearance"]?.fields() ?? [:]
        appearance.removeValue(forKey: "opticalGlassEnabled")
        appearance.removeValue(forKey: "measureNativeIsland")
        data["islandAppearance"] = .object(appearance)
        var system = try data["systemActivities"]?.fields() ?? [:]
        system.removeValue(forKey: "mirrorVisibleBanners")
        data["systemActivities"] = .object(system)
        return .object(data)
    }

    public static func applying(_ patch: AgentJSON, to previous: AppSettings) throws -> AppSettings {
        let fields = try patch.fields()
        guard Set(fields.keys).isSubset(of: writable) else { throw AgentError.invalid("Unknown or read-only setting.") }
        do {
            let bytes = try JSONEncoder().encode(previous)
            let base = try AgentJSON.decode(bytes, maximumBytes: AgentProtocol.maximumResponseBytes)
            let merged = try merge(fields, into: base, path: "")
            var value = try JSONDecoder().decode(AppSettings.self, from: merged.encoded(maximumBytes: AgentProtocol.maximumResponseBytes))
            if fields["lyricsTranslationTarget"] != nil { value.lyricsTranslationTargetExplicit = true }
            // Match the two switches in DeviceSettingsView while rejecting an
            // explicitly contradictory request before changing either service.
            if fields["enableCrossDeviceClipboard"] == .bool(true) {
                guard fields["enableDeviceHandoff"] != .bool(false) else {
                    throw AgentError.invalid("Cross-device clipboard requires device handoff.")
                }
                value.enableDeviceHandoff = true
            } else if fields["enableDeviceHandoff"] == .bool(false) {
                value.enableCrossDeviceClipboard = false
            }
            guard ["space", "clipboard", "pinned", "music", "recent"].contains(value.launchPage),
                  !value.overlayMonitor.isEmpty, value.overlayMonitor.count <= 256 else {
                throw AgentError.invalid("Invalid launch page or display.")
            }
            return try value.validated(replacing: previous)
        } catch let error as AgentError { throw error }
        catch { throw AgentError.invalid("Invalid preference value.") }
    }

    private static func merge(_ fields: [String: AgentJSON], into base: AgentJSON, path: String) throws -> AgentJSON {
        var result = try base.fields()
        if path == "clipboardPeerModes" {
            // An identifier names the same device regardless of letter case.
            // An old alias must not keep automatic syncing enabled after a patch.
            var changes: [UUID: AgentJSON] = [:]
            for (name, value) in fields {
                guard let peer = UUID(uuidString: name), changes[peer] == nil else {
                    throw AgentError.invalid("Invalid or duplicate clipboard peer.")
                }
                changes[peer] = value
            }
            for name in result.keys {
                if let peer = UUID(uuidString: name), changes[peer] != nil { result.removeValue(forKey: name) }
            }
            for (peer, value) in changes { result[peer.uuidString] = value }
            return .object(result)
        }
        for (name, value) in fields {
            let property = path.isEmpty ? name : path + "." + name
            guard property != "islandActivity.accessibilityPlayerIDs", property != "islandActivity.previewPlayerIDs",
                  property != "islandAppearance.opticalGlassEnabled", property != "islandAppearance.measureNativeIsland",
                  property != "systemActivities.mirrorVisibleBanners" else {
                throw AgentError.invalid("System access must be chosen locally.")
            }
            switch path {
            case "keyboardShortcuts":
                result[name] = value
            case "overlayPlacements":
                let placement = try result[name] ?? AgentJSON.value(MonitorPlacement())
                result[name] = try merge(value.fields(), into: placement, path: property)
            default:
                guard result[name] != nil || property == "lyrics.backupProvider" else {
                    throw AgentError.invalid("Unknown nested preference.")
                }
                if case .object = value, let original = result[name] {
                    result[name] = try merge(value.fields(), into: original, path: property)
                } else if property == "widgets.layout.expanded", case .array(let entries) = value {
                    guard entries.count <= 32 else { throw AgentError.invalid("Invalid layout.") }
                    for entry in entries {
                        guard Set(try entry.fields().keys) == ["id", "row", "column", "size"],
                              let size = entry["size"], Set(try size.fields().keys) == ["columns", "rows"] else {
                            throw AgentError.invalid("Unknown widget property.")
                        }
                    }
                    result[name] = value
                } else { result[name] = value }
            }
        }
        return .object(result)
    }
}
