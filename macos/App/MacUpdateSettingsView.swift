import AppKit
import SwiftUI
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

struct MacUpdateSettingsView: View {
    let model: WorkspaceModel
    private var ui: Localizer { model.ui }

    var body: some View {
        SettingsGroup(ui("UpdatesSection.Text")) {
            SettingsCard {
                VStack(alignment: .leading, spacing: 10) {
                    Text(ui("CurrentVersion", Baseline.version)).font(.headline)
                    Text(ui("LastUpdateCheck", lastCheck)).foregroundStyle(.secondary)
                    if let updates = model.updates { status(updates) }
                    else { Text(ui("UpdateServiceUnavailable")).foregroundStyle(.secondary) }
                }
            }
            preference("AutoCheckUpdatesTitle.Text", \.autoCheckForUpdates, "AutoCheckUpdatesDescription.Text")
            preference("AutoDownloadUpdatesTitle.Text", \.autoDownloadUpdates)
            preference("AutoInstallUpdatesTitle.Text", \.autoInstallUpdates, "Mac.InstallRestart")
            SettingsCard {
                VStack(alignment: .leading, spacing: 6) {
                    Picker(ui("UpdateChannelTitle.Text"), selection: binding(\.updateChannel)) {
                        Text(ui("UpdateChannelStable.Content")).tag(UpdateChannel.stable)
                        Text(ui("UpdateChannelBeta.Content")).tag(UpdateChannel.beta)
                    }.pickerStyle(.segmented).fixedSize().accessibilityIdentifier("UpdateChannel")
                    Text(ui("UpdateChannelDescription.Text")).font(.callout).foregroundStyle(.secondary)
                }
            }
            SettingsCard {
                VStack(alignment: .leading, spacing: 6) {
                    Link("DropSpace · macOS (DMG)", destination: model.updates?.release?.installer.url ?? MacUpdateOrigin.downloads)
                    Text(ui("Mac.UpdateSecurity")).font(.callout).foregroundStyle(.secondary).textSelection(.enabled)
                }
            }
            if let history = model.updates?.history, !history.isEmpty {
                DisclosureGroup(ui("Mac.UpdateHistory")) {
                    ForEach(history, id: \.id) { entry in historyRow(entry) }
                }
            }
        }
    }

    private var lastCheck: String {
        guard let date = model.settings.lastUpdateCheck else { return ui("UpdateNotChecked") }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: ui.language)
        formatter.dateFormat = ui("LastUpdateCheckDateFormat")
        return formatter.string(from: date)
    }

    @ViewBuilder private func status(_ updates: NativeUpdateService) -> some View {
        HStack(alignment: .center, spacing: 8) {
            if updates.isBusy && updates.phase != .downloading { ProgressView().controlSize(.small) }
            Text(statusTitle(updates)).textSelection(.enabled)
        }
        if updates.phase == .downloading {
            NativeDownloadProgress(metrics: updates.metrics, total: updates.total, ui: ui)
        }
        if let key = updates.messageKey, ui(key) != statusTitle(updates) {
            Text(ui(key)).font(.callout).foregroundStyle(.secondary).textSelection(.enabled)
        }
        if let release = updates.release {
            if updates.phase != .available {
                Text(ui("CurrentVersion", String(release.tag.dropFirst("macos-".count)))).font(.headline)
            }
            if !release.releaseNotes.isEmpty {
                DisclosureGroup(ui("ViewReleaseNotesButton.Content")) {
                    Text(verbatim: release.releaseNotes).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading).padding(.top, 6)
                }
            }
            Link(destination: release.releaseURL) {
                Label("GitHub · \(release.tag)", systemImage: "arrow.up.right.square")
            }
        }
        ViewThatFits(in: .horizontal) {
            HStack(spacing: 8) { actions(updates) }
            VStack(alignment: .leading, spacing: 8) { actions(updates) }
        }
    }

    private func statusTitle(_ updates: NativeUpdateService) -> String {
        switch updates.phase {
        case .idle: ui(updates.messageKey ?? "UpdateNotChecked")
        case .recovering, .preparing: ui("DownloadStageVerifying")
        case .checking: ui("UpdateChecking")
        case .available: ui("UpdateFound", String(updates.release?.tag.dropFirst("macos-".count) ?? ""))
        case .downloading: ui("UpdateDownloading")
        case .ready: ui("UpdateDownloadedReadyToInstall")
        case .installing: ui("UpdateInstalling")
        case .current: ui(updates.messageKey ?? "UpdateUpToDate")
        case .cancelled, .failed: ui(updates.messageKey ?? "UpdateServiceUnavailable")
        }
    }

    @ViewBuilder private func actions(_ updates: NativeUpdateService) -> some View {
        if updates.isBusy {
            if updates.phase != .installing { Button(ui("CommonCancel")) { updates.cancel() }.accessibilityIdentifier("CancelUpdate") }
        } else {
            Button(ui("CheckUpdatesButton.Content")) { updates.check() }.accessibilityIdentifier("CheckUpdates")
            if updates.canDownload {
                Button(ui("DownloadUpdateButton.Content")) { updates.download() }.accessibilityIdentifier("DownloadUpdate")
            }
            if updates.canInstall, let archive = updates.archive {
                Button(ui("InstallUpdateButton.Content")) { updates.install() }
                    .buttonStyle(.borderedProminent).accessibilityIdentifier("InstallUpdate")
                Button(ui("OpenUpdateLocationButton.Content")) { NSWorkspace.shared.activateFileViewerSelecting([archive]) }
                    .accessibilityIdentifier("OpenUpdateLocation")
            }
        }
    }

    private func historyRow(_ plan: UpdateInstallPlan) -> some View {
        let label = switch plan.phase {
        case "completed", "completedPendingCleanup": "Mac.UpdateCompleted"
        case "rolledBack": "Mac.UpdateRolledBack"
        case "recoveryRequired": "UpdateRecoveryFailed"
        case "cancelled": "UpdateCheckCancelled"
        default: "UpdateInstallerLaunchFailed"
        }
        return SettingsCard {
            VStack(alignment: .leading, spacing: 6) {
                Text(plan.manifest.tag).fontWeight(.medium).textSelection(.enabled)
                Text(ui(label)).foregroundStyle(.secondary)
                if let backup = plan.recoveryBundle {
                    Button(ui("Mac.UpdateBackup")) { NSWorkspace.shared.activateFileViewerSelecting([backup]) }
                }
            }
        }
    }

    private func binding<T>(_ path: WritableKeyPath<AppSettings, T>) -> Binding<T> {
        Binding(get: { model.settings[keyPath: path] }, set: { value in model.update { $0[keyPath: path] = value } })
    }

    private func preference(_ title: String, _ key: WritableKeyPath<AppSettings, Bool>, _ description: String? = nil) -> some View {
        SettingsCard {
            Toggle(isOn: binding(key)) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(ui(title))
                    if let description { Text(ui(description)).font(.callout).foregroundStyle(.secondary) }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }.toggleStyle(.switch).accessibilityIdentifier(title)
        }
    }
}

struct NativeDownloadProgress: View {
    let metrics: DownloadMetrics
    let total: Int64?
    let ui: Localizer

    var body: some View {
        let stage = metrics.stage.rawValue
        let label = ui("DownloadStage" + stage.prefix(1).uppercased() + stage.dropFirst())
        if let total, total > 0 {
            ProgressView(value: Double(min(metrics.received, total)), total: Double(total)).accessibilityLabel(label)
        } else { ProgressView().controlSize(.small).accessibilityLabel(label) }
        Text(detail(stage: label)).font(.callout).monospacedDigit().foregroundStyle(.secondary)
    }

    private func detail(stage: String) -> String {
        func bytes(_ value: Int64) -> String { ByteCountFormatter.string(fromByteCount: value, countStyle: .file) }
        var values = [stage, bytes(metrics.received) + " / " + (total.map(bytes) ?? ui("DownloadUnknownSize"))]
        if metrics.bytesPerSecond > 0 { values.append(bytes(Int64(metrics.bytesPerSecond)) + "/s") }
        if metrics.activeConnections > 0 { values.append(ui("DownloadActiveConnections", String(metrics.activeConnections))) }
        if metrics.stage == .retryWaiting { values.append(ui("DownloadRetryDetail", String(metrics.attempt))) }
        return values.joined(separator: " · ")
    }
}
