import Foundation
import Darwin
import DropSpaceCore

public struct UpdateInstallPlan: Codable, Sendable {
    public let id: UUID
    public let application: URL
    public let candidate: URL
    public let backup: URL
    public let receipt: URL
    public let parentPID: Int32
    public let manifest: MacUpdateManifest
    public let dataDirectory: URL
    public var phase: String
    public var message: String?
    public var helperPID: Int32?

    public var recoveryBundle: URL? {
        if FileManager.default.fileExists(atPath: backup.path) { return backup }
        if ["completedPendingCleanup", "recoveryRequired", "awaitingLaunch", "switching"].contains(phase),
           FileManager.default.fileExists(atPath: candidate.path) { return candidate }
        return nil
    }

    /// Before the swap or after a completed rollback, the candidate is the
    /// unused update. While the transaction is live it may be the old app.
    public var uninstalledCandidate: URL? {
        guard phase == "failed" || phase == "rolledBack",
              let values = try? candidate.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey]),
              values.isDirectory == true, values.isSymbolicLink != true else { return nil }
        return candidate
    }

    public func save(to url: URL) throws {
        try JSONEncoder().encode(self).write(to: url, options: .atomic)
    }

    /// An explicit profile also selects a separate Keychain namespace and
    /// receive folder. Preserve the original string only for isolated runs.
    public func launchEnvironments(inheriting original: [String: String]) throws -> (update: [String: String], rollback: [String: String]) {
        let profile = original["DROPSPACE_DATA_DIRECTORY"]
        let root = StoragePaths(root: profile.map { URL(fileURLWithPath: $0, isDirectory: true) }).root
        guard root.standardizedFileURL.path == dataDirectory.standardizedFileURL.path else {
            throw DropSpaceError.invalid("Update profile does not match the running app")
        }
        var rollback: [String: String] = [:]
        rollback["DROPSPACE_DATA_DIRECTORY"] = profile
        rollback["DROPSPACE_SHARE_BACKEND_URL"] = original["DROPSPACE_SHARE_BACKEND_URL"]
        if profile != nil {
            rollback["DROPSPACE_DROPLINK_LOOPBACK_VALIDATION"] = original["DROPSPACE_DROPLINK_LOOPBACK_VALIDATION"]
            rollback["DROPSPACE_VALIDATION_PASTEBOARD"] = original["DROPSPACE_VALIDATION_PASTEBOARD"]
        }
        var update = rollback
        update["DROPSPACE_UPDATE_RECEIPT"] = receipt.path
        update["DROPSPACE_UPDATE_TOKEN"] = id.uuidString
        return (update, rollback)
    }

    public func validateLocations() throws {
        let parent = application.deletingLastPathComponent()
        let expectedRoot = dataDirectory.appendingPathComponent("Updates")
        guard application.isFileURL, application.pathExtension == "app",
              parent.path == parent.resolvingSymlinksInPath().path,
              candidate.isFileURL, candidate.path == parent.appendingPathComponent(".DropSpace-candidate-\(id.uuidString).app").path,
              backup.isFileURL, backup.path == parent.appendingPathComponent(".DropSpace-backup-\(id.uuidString).app").path,
              receipt.isFileURL, receipt.path == expectedRoot.appendingPathComponent("\(id.uuidString).receipt").path,
              dataDirectory.isFileURL, parentPID > 1 else {
            throw DropSpaceError.invalid("Invalid update installation locations")
        }
    }
}

public actor MacUpdateStore {
    public let directory: URL
    private let downloader: HTTPDownloader
    private let dataDirectory: URL
    public init(dataDirectory: URL, budget: DownloadBudget) {
        self.dataDirectory = dataDirectory
        directory = dataDirectory.appendingPathComponent("Updates")
        downloader = HTTPDownloader(budget: budget, userAgent: "DropSpace/" + Baseline.version + " macOS")
    }

    public func check(channel: UpdateChannel) async throws -> MacUpdateManifest? {
        try createDirectory()
        let url = MacUpdateOrigin.feed(channel)
        let os = ProcessInfo.processInfo.operatingSystemVersion
        do {
            let feed = try JSONDecoder().decode(MacUpdateFeed.self, from: await metadata(url))
            try feed.validate(channel: channel)
            try feed.release?.validate(channel: channel, os: os)
            return feed.release
        } catch {
            try Task.checkCancellation()
            let releases = try await metadata(MacUpdateOrigin.releases, maximum: 8 * 1024 * 1024)
            guard let release = try MacPublishedRelease.latest(releases, channel: channel) else { return nil }
            let bytes = try await metadata(release.manifestURL, asset: true)
            let manifest = try JSONDecoder().decode(MacUpdateManifest.self, from: bytes)
            try manifest.validate(channel: channel, os: os)
            try release.verify(manifest, byteCount: bytes.count, digest: Digests.sha256(bytes))
            return manifest
        }
    }

    private func metadata(_ url: URL, maximum: Int64 = 131072, asset: Bool = false) async throws -> Data {
        let file = directory.appendingPathComponent("feed-\(UUID().uuidString).json")
        defer { try? DownloadStaging.clean(file) }
        try await withThrowingTaskGroup(of: Void.self) { group in
            group.addTask { [downloader] in
                try await downloader.download(source: url, staging: file, maximumBytes: maximum,
                    trusted: { asset ? MacUpdateOrigin.allowsAssetRedirect($0, original: url) : $0 == url })
            }
            group.addTask { try await Task.sleep(for: .seconds(15)); throw URLError(.timedOut) }
            defer { group.cancelAll() }
            _ = try await group.next()
        }
        try Task.checkCancellation()
        return try DownloadFiles.readFile(file, maximum: Int(maximum) + 1) ?? Data()
    }

    /// Recovery never makes a network request. The hash check runs away from
    /// the main actor while the user can open and use the workspace.
    public func recover(channel: UpdateChannel) async throws -> (MacUpdateManifest, URL)? {
        guard FileManager.default.fileExists(atPath: directory.path) else { return nil }
        let current = try MacVersion("macos-" + Baseline.version)
        let candidates = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .compactMap { url -> (MacVersion, URL)? in
                guard url.lastPathComponent.hasSuffix(".ready.json"),
                      let version = try? MacVersion(String(url.lastPathComponent.dropLast(".ready.json".count))),
                      version > current, channel == .beta || version.beta == nil else { return nil }
                return (version, url)
            }.sorted { $0.0 > $1.0 }
        for (version, file) in candidates.prefix(20) {
            try Task.checkCancellation()
            guard let bytes = try? DownloadFiles.readFile(file, maximum: 131073),
                  let release = try? JSONDecoder().decode(MacUpdateManifest.self, from: bytes),
                  (try? MacVersion(release.tag)) == version,
                  (try? release.validate(channel: channel, os: ProcessInfo.processInfo.operatingSystemVersion)) != nil else { continue }
            let archive = directory.appendingPathComponent(release.tag + ".zip")
            if (try? await Self.matches(archive, asset: release.archive)) == true { return (release, archive) }
        }
        try Task.checkCancellation()
        if !candidates.isEmpty { throw DropSpaceError.invalid("UpdateLastDownloadIncomplete") }
        return nil
    }

    private static func matches(_ url: URL, asset: MacUpdateManifest.Asset) async throws -> Bool {
        let files = try DownloadFiles(staging: url)
        guard try files.size(files.staging) == asset.size else { return false }
        let task = Task.detached(priority: .utility) { try Digests.sha256(file: files.staging) == asset.sha256 }
        return try await withTaskCancellationHandler { try await task.value } onCancel: { task.cancel() }
    }

    /// Packaging and live installation inspect the same private ZIP copy.
    /// The caller owns a new, empty, mode-0700 directory and its cleanup.
    private static func extract(_ archive: URL, manifest: MacUpdateManifest, into directory: URL) async throws -> URL {
        let input = try DownloadFiles(staging: archive)
        guard try input.size(input.staging) == manifest.archive.size else {
            throw DropSpaceError.invalid("Update archive is missing or incomplete")
        }
        let frozen = directory.appendingPathComponent("release.zip")
        try FileManager.default.copyItem(at: input.staging, to: frozen)
        guard try await matches(frozen, asset: manifest.archive) else {
            throw DropSpaceError.invalid("Update archive size or SHA-256 differs from the manifest")
        }
        try Task.checkCancellation()
        try UpdateArchive.inspect(frozen)
        try await ProcessRunner.run(executable: URL(fileURLWithPath: "/usr/bin/ditto"),
                                    arguments: ["-x", "-k", frozen.path, directory.path], timeout: 120)
        let extracted = directory.appendingPathComponent("DropSpace.app")
        try AppBundleIntegrity.verify(extracted, manifest: manifest)
        return extracted
    }

    /// A local, read-only check of the deliverables. No installation plan,
    /// app launch, network request, disk-image mount or application-data access.
    public static func verifyRelease(application: URL, manifestURL: URL) async throws {
        let files = try DownloadFiles(staging: manifestURL)
        guard let data = try files.read(files.staging, maximum: 131073) else {
            throw DropSpaceError.invalid("Missing macOS release manifest")
        }
        let manifest = try JSONDecoder().decode(MacUpdateManifest.self, from: data)
        try manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)
        guard manifest.tag == "macos-" + Baseline.version, manifest.windowsBaseline == Baseline.windowsVersion else {
            throw DropSpaceError.invalid("Release identity differs from the verification helper")
        }
        try AppBundleIntegrity.verify(application, manifest: manifest, installed: true)
        let root = files.staging.deletingLastPathComponent()
        let installer = root.appendingPathComponent(manifest.installer.name)
        guard try await matches(installer, asset: manifest.installer) else {
            throw DropSpaceError.invalid("DMG size or SHA-256 differs from the manifest")
        }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("DropSpace-verify-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: folder) }
        let extracted = try await extract(root.appendingPathComponent(manifest.archive.name), manifest: manifest, into: folder)
        let executable = "Contents/MacOS/DropSpace"
        guard try Digests.sha256(file: application.appendingPathComponent(executable)) ==
                  Digests.sha256(file: extracted.appendingPathComponent(executable)) else {
            throw DropSpaceError.invalid("The ZIP does not contain the supplied signed application")
        }
    }

    public func download(_ manifest: MacUpdateManifest,
                         metrics: @escaping @Sendable (DownloadMetrics) async -> Void = { _ in },
                         progress: @escaping @Sendable (Int64, Int64?) async -> Void) async throws -> URL {
        try manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)
        try createDirectory()
        let archive = directory.appendingPathComponent(manifest.tag + ".zip")
        try await downloader.download(source: manifest.archive.url, staging: archive,
                                      expectedBytes: manifest.archive.size, sha256: manifest.archive.sha256,
                                      maximumBytes: 2 * 1024 * 1024 * 1024,
                                      trusted: { MacUpdateOrigin.allowsAssetRedirect($0, original: manifest.archive.url) },
                                      metrics: metrics, progress: progress)
        let files = try DownloadFiles(staging: archive)
        try files.write(manifest, to: files.staging.deletingLastPathComponent().appendingPathComponent(manifest.tag + ".ready.json"))
        try? DownloadStaging.cleanSidecars(archive)
        return archive
    }

    public func prepare(archive: URL, manifest: MacUpdateManifest, application: URL) async throws -> (UpdateInstallPlan, URL) {
        try createDirectory()
        try manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)
        guard try MacVersion(manifest.tag) > MacVersion("macos-" + Baseline.version),
              archive.path == directory.appendingPathComponent(manifest.tag + ".zip").path else {
            throw DropSpaceError.invalid("Update version or staging path is no longer valid")
        }
        try AppBundleIntegrity.verify(application, installed: true)
        let parent = application.deletingLastPathComponent()
        guard parent.path == parent.resolvingSymlinksInPath().path,
              try parent.resourceValues(forKeys: [.volumeIsReadOnlyKey]).volumeIsReadOnly != true,
              FileManager.default.isWritableFile(atPath: parent.path),
              FileManager.default.isWritableFile(atPath: application.path) else {
            throw DropSpaceError.unavailable("This installation cannot be replaced. Download the DMG and copy DropSpace to a writable Applications folder, then reopen it there.")
        }
        let id = UUID()
        let extraction = directory.appendingPathComponent("extract-\(id.uuidString)")
        let candidate = parent.appendingPathComponent(".DropSpace-candidate-\(id.uuidString).app")
        var preserveCandidate = false
        defer {
            try? FileManager.default.removeItem(at: extraction)
            if !preserveCandidate { try? FileManager.default.removeItem(at: candidate) }
        }
        // Verify and extract the same private copy. A file opened in Finder
        // may be moved or replaced while the user prepares an installation.
        try Task.checkCancellation()
        try FileManager.default.createDirectory(at: extraction, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        let extracted = try await Self.extract(archive, manifest: manifest, into: extraction)
        try Task.checkCancellation()
        try FileManager.default.copyItem(at: extracted, to: candidate)
        try AppBundleIntegrity.verify(candidate, manifest: manifest)
        let plan = UpdateInstallPlan(id: id, application: application, candidate: candidate,
                                     backup: parent.appendingPathComponent(".DropSpace-backup-\(id.uuidString).app"),
                                     receipt: directory.appendingPathComponent("\(id.uuidString).receipt"),
                                     parentPID: getpid(), manifest: manifest, dataDirectory: dataDirectory,
                                     phase: "prepared")
        try plan.validateLocations()
        let planURL = directory.appendingPathComponent("\(id.uuidString).plan.json")
        try plan.save(to: planURL)
        preserveCandidate = true
        return (plan, planURL)
    }

    public func history(application: URL = Bundle.main.bundleURL) throws -> [UpdateInstallPlan] {
        guard FileManager.default.fileExists(atPath: directory.path) else { return [] }
        let files = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.contentModificationDateKey])
            .filter { $0.lastPathComponent.hasSuffix(".plan.json") }
            .map { (url: $0, date: (try? $0.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast) }
            .sorted { $0.date > $1.date }
        return files.prefix(100).compactMap { file in
            let url = file.url
            guard let data = try? DownloadFiles.readFile(url, maximum: 131073),
                  var plan = try? JSONDecoder().decode(UpdateInstallPlan.self, from: data),
                  (try? plan.validateLocations()) != nil, plan.dataDirectory.path == dataDirectory.path,
                  url.lastPathComponent == plan.id.uuidString + ".plan.json",
                  (try? plan.manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)) != nil else { return nil }
            let pending = ["prepared", "waitingForExit", "switching", "awaitingLaunch", "completedPendingCleanup", "recoveryRequired"]
            guard pending.contains(plan.phase), application.path == plan.application.path else { return plan }
            let confirmed = (try? DownloadFiles.readFile(plan.receipt, maximum: 64)) == Data(plan.id.uuidString.utf8)
            let current = plan.manifest.tag == "macos-" + Baseline.version &&
                (try? AppBundleIntegrity.verify(application, manifest: plan.manifest)) != nil
            if let pid = plan.helperPID, pid > 1, kill(pid, 0) == 0 || errno == EPERM {
                // The helper alone writes the live transaction. This is only
                // the startup projection after the application acknowledged.
                if confirmed && current { plan.phase = "completedPendingCleanup" }
                return plan
            }
            if current {
                // A fresh launch can be the first chance to finish a swap if
                // the helper exited after replacement but before moving backup.
                if !FileManager.default.fileExists(atPath: plan.backup.path),
                   (try? AppBundleIntegrity.verify(plan.candidate)) != nil {
                    _ = renamex_np(plan.candidate.path, plan.backup.path, UInt32(RENAME_EXCL))
                }
                plan.phase = FileManager.default.fileExists(atPath: plan.backup.path) ? "completed" : "completedPendingCleanup"
                plan.message = nil
            } else if ["prepared", "waitingForExit", "switching"].contains(plan.phase) &&
                        (try? AppBundleIntegrity.verify(plan.candidate, manifest: plan.manifest)) != nil {
                plan.phase = "failed"
            } else if plan.phase != "completedPendingCleanup" { plan.phase = "recoveryRequired" }
            try? plan.save(to: url)
            return plan
        }
    }

    private func createDirectory() throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    }
}
