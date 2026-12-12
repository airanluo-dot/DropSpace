import Foundation

public extension ModuleInstallation {
    /// A corrupt primary and backup do not establish a safe data format.
    /// Only explicit data removal can clear this state.
    var hasUnknownDataFormat: Bool {
        version == nil && !enabled && dataVersion == 0 && errorCode == "ModuleStateInvalid"
    }
    var pendingUninstall: Bool {
        [.cleaning, .pendingCleanup].contains(transaction) && !enabled && version != nil && candidateVersion == version
    }
}

public extension ModuleDependency {
    func supports(_ candidate: String) -> Bool {
        guard let current = ModuleContract.version(candidate), let lower = ModuleContract.version(minimumVersion),
              let upper = ModuleContract.version(maximumVersionExclusive) else { return false }
        return !current.lexicographicallyPrecedes(lower) && current.lexicographicallyPrecedes(upper)
    }
}

public extension ModuleContract {
    /// Packages have already passed inventory and digest checks. A cycle or
    /// invalid package must never release its downstream dependents at startup.
    static func recoveryFailures(installed: [String: ModuleInstallation], manifests: [String: ModuleManifest],
                                 systemVersion: OperatingSystemVersion) -> [String: String] {
        var failures: [String: String] = [:], waiting: [String: Int] = [:], users: [String: [String]] = [:]
        var ready: [String] = []
        for (id, value) in installed {
            guard let manifest = manifests[id], id == manifest.id, manifest.version == value.version,
                  !value.pendingUninstall else { failures[id] = "ModuleStateInvalid"; continue }
            do {
                try validate(manifest, installed: installed, systemVersion: systemVersion)
                guard value.dataVersion == 0 || value.dataVersion == manifest.data.version else {
                    throw DropSpaceError.invalid("ModuleDataMigrationUnsupported")
                }
            } catch { failures[id] = error.localizedDescription; continue }
            if manifest.dependencies.isEmpty { ready.append(id) }
            else { waiting[id] = manifest.dependencies.count }
            for dependency in manifest.dependencies { users[dependency.id, default: []].append(id) }
        }
        while let available = ready.popLast() {
            for id in users[available] ?? [] {
                waiting[id, default: 0] -= 1
                if waiting[id] == 0 { waiting[id] = nil; ready.append(id) }
            }
        }
        for id in waiting.keys {
            let blocked = manifests[id]?.dependencies.first { waiting[$0.id] != nil || failures[$0.id] != nil }
            failures[id] = "DependencyUnavailable:" + (blocked?.id ?? id)
        }
        return failures
    }

    /// One page save sends one complete settings dictionary. Single-field
    /// Agent edits retain other declared settings and omit retired fields.
    static func resolveSettings(_ manifest: ModuleManifest, saved: [String: String],
                                changes: [String: String]? = nil) throws -> [String: String] {
        var values: [String: String] = [:], changed = 0
        for setting in manifest.ui.settings {
            let edit = changes?[setting.id]
            let value = edit ?? saved[setting.id] ?? setting.defaultValue
            guard value.utf16.count <= 4096, setting.kind != "boolean" || ["true", "false"].contains(value) else {
                throw DropSpaceError.invalid("ModuleSettingInvalid")
            }
            if edit != nil { changed += 1 }
            values[setting.id] = value
        }
        if let changes, changed == 0 || changed != changes.count { throw DropSpaceError.invalid("ModuleSettingInvalid") }
        return values
    }
}
