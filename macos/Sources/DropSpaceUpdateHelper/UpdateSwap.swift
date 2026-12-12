import AppKit
import Foundation
import Darwin
import DropSpaceCore
import DropSpaceInfrastructure

/// The caller checks both signed bundles before waiting, then again immediately
/// before exchanging them. Only an acknowledged launch can retain the new app.
@MainActor enum UpdateSwap {
    static func waitForParent(_ loaded: inout UpdateInstallPlan, at planURL: URL) async throws {
        loaded.helperPID = getpid()
        loaded.phase = "waitingForExit"; try loaded.save(to: planURL)
        let deadline = ContinuousClock.now.advanced(by: .seconds(60))
        while kill(loaded.parentPID, 0) == 0 || errno == EPERM {
            guard ContinuousClock.now < deadline else { throw DropSpaceError.unavailable("The application did not exit; installation was not changed") }
            try await Task.sleep(for: .milliseconds(100))
        }
    }

    static func replace(_ loaded: inout UpdateInstallPlan, at planURL: URL,
                        environment: (update: [String: String], rollback: [String: String])) async throws -> NSRunningApplication {
        loaded.phase = "switching"; try loaded.save(to: planURL)
        // One filesystem operation swaps two complete signed bundles on the same volume.
        guard renamex_np(loaded.candidate.path, loaded.application.path, UInt32(RENAME_SWAP)) == 0 else {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
        }
        loaded.phase = "awaitingLaunch"
        do { try loaded.save(to: planURL) } catch {
            if renamex_np(loaded.candidate.path, loaded.application.path, UInt32(RENAME_SWAP)) != 0 {
                loaded.phase = "recoveryRequired"
                throw DropSpaceError.storage("Cannot persist installation state or restore previous application; previous bundle remains at \(loaded.candidate.path)")
            }
            loaded.phase = "rolledBack"
            throw error
        }
        do {
            let app = try await launch(loaded.application, environment: environment.update)
            let launchDeadline = ContinuousClock.now.advanced(by: .seconds(45))
            var acknowledged = false
            // After launch even cancellation must pass through the termination
            // check. Throwing straight into rollback could move a running app.
            while ContinuousClock.now < launchDeadline && !app.isTerminated {
                if let bytes = try? Data(contentsOf: loaded.receipt), bytes == Data(loaded.id.uuidString.utf8) { acknowledged = true; break }
                do { try await Task.sleep(for: .milliseconds(100)) } catch { break }
            }
            if !acknowledged {
                _ = app.terminate()
                let stopDeadline = ContinuousClock.now.advanced(by: .seconds(10))
                while !app.isTerminated && ContinuousClock.now < stopDeadline {
                    do { try await Task.sleep(for: .milliseconds(100)) } catch { break }
                }
                guard app.isTerminated else {
                    loaded.phase = "recoveryRequired"
                    loaded.message = "The new app did not confirm startup and is still running. Previous app retained at \(loaded.candidate.path). Quit it before recovery."
                    try loaded.save(to: planURL); exit(75)
                }
                throw DropSpaceError.unavailable("The updated app did not confirm successful startup")
            }
            // Keep the previous signed bundle for recovery until explicitly cleaned up.
            loaded.phase = "completedPendingCleanup"
            loaded.message = "Update started successfully; previous version remains at \(loaded.candidate.path)."
            do { try loaded.save(to: planURL) } catch {
                // The new process is already running and acknowledged. A journal error
                // must never enter the pre-start rollback path or move its executable.
                fputs("Update started; could not persist completion: \(error.localizedDescription)\n", stderr)
                exit(74)
            }
            guard renamex_np(loaded.candidate.path, loaded.backup.path, UInt32(RENAME_EXCL)) == 0 else {
                return app
            }
            loaded.phase = "completed"; loaded.message = nil
            do { try loaded.save(to: planURL) } catch {
                fputs("Update started and previous app retained; completion journal could not be updated\n", stderr)
                exit(74)
            }
            return app
        } catch {
            if loaded.phase == "recoveryRequired" { throw error }
            // The old bundle stayed intact at candidate. Swap back without removing user data.
            guard renamex_np(loaded.candidate.path, loaded.application.path, UInt32(RENAME_SWAP)) == 0 else {
                loaded.phase = "recoveryRequired"; loaded.message = "Update launch failed and automatic restoration failed. Previous application: \(loaded.candidate.path). \(error.localizedDescription)"
                try loaded.save(to: planURL); exit(74)
            }
            loaded.phase = "rolledBack"; loaded.message = error.localizedDescription
            try loaded.save(to: planURL)
            return try await launch(loaded.application, environment: environment.rollback)
        }
    }

    private static func launch(_ bundle: URL, environment: [String: String]) async throws -> NSRunningApplication {
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        configuration.allowsRunningApplicationSubstitution = false
        configuration.addsToRecentItems = false
        configuration.environment = environment
        return try await NSWorkspace.shared.openApplication(at: bundle, configuration: configuration)
    }
}
