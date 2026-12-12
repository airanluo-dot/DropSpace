// Compiled only by review-swap.py against the Release objects and the helper's
// internal transaction. Neither app bundle includes this entry point.
@preconcurrency import AppKit
import Darwin
import DropSpaceCore
import DropSpaceInfrastructure

@main @MainActor struct ReviewSwap {
    static func main() {
        let controller = NSApplication.shared
        controller.setActivationPolicy(.prohibited)
        Task {
            do {
                let result = try await exercise()
                try Data(result.utf8).write(to: URL(fileURLWithPath: "result.txt"), options: .atomic)
                exit(0)
            } catch {
                print("Swap review failed", error)
                exit(1)
            }
        }
        controller.run()
    }

    static func exercise() async throws -> String {
        let args = CommandLine.arguments
        let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath, isDirectory: true)
        let profile = root.appendingPathComponent("profile", isDirectory: true)
        let environment = ProcessInfo.processInfo.environment
        guard args.count == 5, environment["RUNNER_ENVIRONMENT"] == "github-hosted",
              let temporary = environment["RUNNER_TEMP"],
              root.deletingLastPathComponent().deletingLastPathComponent().path == temporary,
              root.deletingLastPathComponent().lastPathComponent.hasPrefix("DropSpaceSwap-"),
              environment["DROPSPACE_DATA_DIRECTORY"] == profile.path,
              NSRunningApplication.runningApplications(withBundleIdentifier: Baseline.bundleID).isEmpty
        else { throw DropSpaceError.invalid("Expected a private hosted runner without another running app") }

        let file = URL(fileURLWithPath: args[1])
        var plan = try JSONDecoder().decode(UpdateInstallPlan.self, from: Data(contentsOf: file))
        try plan.validateLocations()
        try plan.manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)
        let previous = "macos-v0.1.0-beta.1"
        let rollback = args[4] == "rollback"
        guard plan.dataDirectory.path == profile.path,
              plan.application.path == root.appendingPathComponent("DropSpace.app").path,
              file == profile.appendingPathComponent("Updates/\(plan.id.uuidString).plan.json"),
              plan.phase == "prepared", plan.parentPID == getppid(),
              plan.manifest.tag == "macos-" + Baseline.version,
              plan.manifest.windowsBaseline == Baseline.windowsVersion,
              try MacVersion(previous) < MacVersion(plan.manifest.tag)
        else { throw DropSpaceError.invalid("Wrong profile, release pair or plan owner") }

        // The old, pinned release predates the canonical Windows baseline tags.
        // Check its original Info.plist, without rewriting or re-signing the app.
        let release = plan.manifest
        func verify(_ old: URL, _ new: URL) throws {
            try AppBundleIntegrity.verify(old)
            try AppBundleIntegrity.verify(new, manifest: release, installed: true)
            let data = try Data(contentsOf: old.appendingPathComponent("Contents/Info.plist"))
            let executable = "Contents/MacOS/DropSpace"
            guard let info = try PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any],
                  info["DropSpaceReleaseTag"] as? String == previous,
                  info["DropSpaceWindowsBaseline"] as? String == "v0.3.2 Beta 7",
                  info["CFBundleShortVersionString"] as? String == "0.1.0",
                  info["CFBundleVersion"] as? String == "1",
                  info["LSMinimumSystemVersion"] as? String == "26.0",
                  try Digests.sha256(file: old.appendingPathComponent(executable)) == args[2],
                  try Digests.sha256(file: new.appendingPathComponent(executable)) == args[3]
            else { throw DropSpaceError.invalid("Release bundle changed during review") }
        }
        var launch = try plan.launchEnvironments(inheriting: environment)
        let isolation = ["HOME": profile.path, "CFFIXED_USER_HOME": profile.path,
                         "TMPDIR": profile.appendingPathComponent("tmp").path + "/"]
        launch.update.merge(isolation) { _, value in value }
        launch.rollback.merge(isolation) { _, value in value }
        guard launch.update["DROPSPACE_DATA_DIRECTORY"] == profile.path,
              launch.rollback["DROPSPACE_DATA_DIRECTORY"] == profile.path,
              launch.rollback["DROPSPACE_UPDATE_TOKEN"] == nil,
              launch.rollback["DROPSPACE_UPDATE_RECEIPT"] == nil
        else { throw DropSpaceError.invalid("Unexpected launch environment") }

        try verify(plan.application, plan.candidate)
        try await UpdateSwap.waitForParent(&plan, at: file)
        try verify(plan.application, plan.candidate)
        let start = ContinuousClock.now
        let app = try await UpdateSwap.replace(&plan, at: file, environment: launch)
        guard app.bundleURL?.resolvingSymlinksInPath().path == plan.application.path,
              app.bundleIdentifier == Baseline.bundleID, app.processIdentifier > 1
        else { throw DropSpaceError.invalid("Unexpected application instance") }

        do {
            let deadline = ContinuousClock.now.advanced(by: .seconds(30))
            while !app.isFinishedLaunching || !profileReady(profile) {
                guard !app.isTerminated, ContinuousClock.now < deadline else {
                    throw DropSpaceError.unavailable("The restored application did not open its private workspace")
                }
                try await Task.sleep(for: .milliseconds(100))
            }
            let journal = try JSONDecoder().decode(UpdateInstallPlan.self, from: Data(contentsOf: file))
            guard journal.id == plan.id, journal.helperPID == getpid(), journal.phase == plan.phase else {
                throw DropSpaceError.invalid("Installation journal mismatch")
            }
            if rollback {
                guard plan.phase == "rolledBack", start.duration(to: .now) >= .seconds(45),
                      journal.message == "The updated app did not confirm successful startup",
                      !FileManager.default.fileExists(atPath: plan.receipt.path),
                      !FileManager.default.fileExists(atPath: plan.backup.path)
                else { throw DropSpaceError.invalid("Expected receipt timeout followed by automatic recovery") }
                try verify(plan.application, plan.candidate)
            } else {
                guard plan.phase == "completed", try Data(contentsOf: plan.receipt) == Data(plan.id.uuidString.utf8),
                      !FileManager.default.fileExists(atPath: plan.candidate.path)
                else { throw DropSpaceError.invalid("Unacknowledged update or missing previous application") }
                try verify(plan.backup, plan.application)
            }
        } catch {
            if !app.isTerminated { _ = app.terminate() }
            throw error
        }
        guard app.terminate() else { throw DropSpaceError.unavailable("Quit request rejected") }
        let deadline = ContinuousClock.now.advanced(by: .seconds(30))
        while !app.isTerminated {
            guard ContinuousClock.now < deadline else { throw DropSpaceError.unavailable("Quit timeout") }
            try await Task.sleep(for: .milliseconds(100))
        }
        return plan.phase
    }

    // Both versions create Models after opening the database and hold the
    // single-instance lock throughout the lifetime of that specific profile.
    static func profileReady(_ directory: URL) -> Bool {
        guard FileManager.default.fileExists(atPath: directory.appendingPathComponent("Models").path) else { return false }
        let fd = open(directory.appendingPathComponent("instance.lock").path, O_RDONLY | O_NOFOLLOW)
        guard fd >= 0 else { return false }
        defer { close(fd) }
        return flock(fd, LOCK_SH | LOCK_NB) != 0 && errno == EWOULDBLOCK
    }
}
