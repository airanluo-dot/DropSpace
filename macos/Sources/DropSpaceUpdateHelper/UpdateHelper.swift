import AppKit
import Foundation
import Darwin
import DropSpaceCore
import DropSpaceInfrastructure

@main struct UpdateHelper {
    @MainActor static func main() async {
        if CommandLine.arguments.dropFirst().elementsEqual(["--version"]) {
            print(Baseline.display)
            return
        }
        if CommandLine.arguments.count == 4, CommandLine.arguments[1] == "--verify-release" {
            do {
                try await MacUpdateStore.verifyRelease(
                    application: URL(fileURLWithPath: CommandLine.arguments[2]),
                    manifestURL: URL(fileURLWithPath: CommandLine.arguments[3])
                )
                print("Verified \(Baseline.display) manifest, DMG and extracted signed application.")
                return
            } catch {
                fputs("DropSpace release verification failed: \(error.localizedDescription)\n", stderr)
                exit(1)
            }
        }
        guard CommandLine.arguments.count == 2, !CommandLine.arguments[1].hasPrefix("--") else { exit(64) }
        let planURL = URL(fileURLWithPath: CommandLine.arguments[1])
        var plan: UpdateInstallPlan?
        do {
            guard try planURL.resourceValues(forKeys: [.fileSizeKey, .isSymbolicLinkKey]).isSymbolicLink != true,
                  try planURL.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? Int.max < 131072 else {
                throw DropSpaceError.invalid("Invalid installation plan")
            }
            var loaded = try JSONDecoder().decode(UpdateInstallPlan.self, from: Data(contentsOf: planURL))
            try loaded.validateLocations()
            let environment = try loaded.launchEnvironments(inheriting: ProcessInfo.processInfo.environment)
            guard planURL == loaded.dataDirectory.appendingPathComponent("Updates/\(loaded.id.uuidString).plan.json"),
                  loaded.phase == "prepared" else { throw DropSpaceError.invalid("Installation plan already used") }
            try loaded.manifest.validate(channel: .beta, os: ProcessInfo.processInfo.operatingSystemVersion)
            guard loaded.parentPID == getppid(),
                  try MacVersion(loaded.manifest.tag) > MacVersion("macos-" + Baseline.version) else {
                throw DropSpaceError.invalid("Update is no longer current for this process")
            }
            try AppBundleIntegrity.verify(loaded.application, installed: true)
            try AppBundleIntegrity.verify(loaded.candidate, manifest: loaded.manifest)
            defer { plan = loaded }
            try await UpdateSwap.waitForParent(&loaded, at: planURL)
            try AppBundleIntegrity.verify(loaded.application, installed: true)
            try AppBundleIntegrity.verify(loaded.candidate, manifest: loaded.manifest)
            _ = try await UpdateSwap.replace(&loaded, at: planURL, environment: environment)
            exit(loaded.phase == "rolledBack" ? 1 : 0)
        } catch {
            if var plan {
                if !["rolledBack", "recoveryRequired"].contains(plan.phase) { plan.phase = "failed" }
                plan.message = error.localizedDescription
                try? plan.save(to: planURL)
            }
            fputs("DropSpace update failed: \(error.localizedDescription)\n", stderr)
            exit(1)
        }
    }
}
