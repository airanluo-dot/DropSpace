import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct FileRelaySettingsView: View {
    let model: WorkspaceModel
    @State private var issue: String?
    @State private var choosing = false
    private var folders: [RelayDirectory] { model.settings.recentFiles.directories }

    var body: some View {
        SettingsGroup(model.ui("RelayTitle")) {
            Text(model.ui("RelayDescription")).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            ForEach(folders) { directory in
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(directory.path).lineLimit(2).truncationMode(.middle).textSelection(.enabled)
                        if directory.isPaused {
                            Label(model.ui("RelayPaused"), systemImage: "pause.circle").foregroundStyle(.secondary)
                        } else if let key = model.recentFiles?.issues[directory.path] {
                            Label(model.ui("RelayUnavailable", model.ui(key)), systemImage: "exclamationmark.triangle").foregroundStyle(.orange)
                        } else {
                            Label(model.ui("RelayWatching"), systemImage: "checkmark.circle").foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    let toggleTitle = model.ui(directory.isPaused ? "RelayResume" : "RelayPause")
                    Button(toggleTitle, systemImage: directory.isPaused ? "play" : "pause") {
                        change(directory, paused: !directory.isPaused)
                    }
                    .accessibilityLabel(toggleTitle + " · " + directory.path)
                    Button(role: .destructive) { change(directory, paused: nil) } label: {
                        Label(model.ui("RelayRemoveDirectory"), systemImage: "minus.circle").labelStyle(.iconOnly)
                    }
                    .help(model.ui("RelayRemoveDirectory"))
                    .accessibilityLabel(model.ui("RelayRemoveDirectory") + " · " + directory.path)
                }.disabled(model.savingSettings)
            }
            HStack {
                if folders.isEmpty { Label(model.ui("RelayOff"), systemImage: "folder") }
                if model.settings.recentFiles.hasEnabledFolders || !model.islandRecent.isEmpty {
                    Button(model.ui("ItemSourceRecent"), systemImage: "clock") { model.navigate(to: "recent") }
                }
                Spacer()
                Button(model.ui("RelayChooseDirectory"), systemImage: "folder.badge.plus", action: choose)
                    .disabled(choosing || model.savingSettings || folders.count >= RecentFileSettings.directoryLimit)
                    .accessibilityIdentifier("relay-choose-folder")
            }.padding(.vertical, 6)
            if let issue { Text(issue).foregroundStyle(.red).textSelection(.enabled) }
        }
        SettingsGroup(model.ui("RetentionSection.Text")) {
            Text(model.ui("Mac.Workspace.RelayRetention")).font(.callout).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            retention("RetentionDaysLabel.Text", \.retentionDays, 1...365)
            retention("RetentionCountLabel.Text", \.countLimit, 10...5000)
        }
    }

    private func retention(_ key: String, _ path: WritableKeyPath<RecentFileSettings, Int>,
                           _ range: ClosedRange<Int>) -> some View {
        let parent: WritableKeyPath<AppSettings, RecentFileSettings> = \.recentFiles
        return SettingsRow(title: model.ui(key)) {
            SettingsNumber(title: model.ui(key), model: model, key: parent.appending(path: path), range: range)
        }
    }

    private func change(_ folder: RelayDirectory, paused: Bool?) {
        issue = nil
        model.update { settings in
            guard let index = settings.recentFiles.directories.firstIndex(of: folder) else { return }
            if let paused { settings.recentFiles.directories[index].isPaused = paused }
            else { settings.recentFiles.directories.remove(at: index) }
        }
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.prompt = model.ui("RelayChooseDirectory")
        choosing = true
        issue = nil
        Task {
            defer { choosing = false }
            guard await panel.begin() == .OK, let selected = panel.url, let relay = model.recentFiles else { return }
            let path = selected.standardizedFileURL.resolvingSymlinksInPath().path
            if let key = await relay.validateDirectory(path) {
                issue = model.ui("RelayError", model.ui(key))
                return
            }
            do {
                try await model.updateChecked { settings in
                    if let index = settings.recentFiles.directories.firstIndex(where: { $0.path == path }) {
                        settings.recentFiles.directories[index].isPaused = false
                    } else {
                        settings.recentFiles.directories.append(.init(path: path))
                    }
                }
            } catch { issue = model.ui("RelayError", error.localizedDescription) }
        }
    }
}
