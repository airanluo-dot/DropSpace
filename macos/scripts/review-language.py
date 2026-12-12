#!/usr/bin/env python3
"""Opt-in review of the ZIP's workers with the matching Swift Release host.

Run after package.py. No network access unless --fetch-18b is explicitly supplied.
Use --model to review an existing licensed 1.8B Q8_0 installation offline.
"""
import argparse
import json
import os
from pathlib import Path
import platform
import plistlib
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
ARCHIVE = ROOT / "dist/candidate/DropSpace-macOS-arm64.zip"

# Exercise the production protocol readers, song admission, downloader, model
# leases, memory-pressure handling and progress-to-row mapping with synthetic text.
DRIVER = r'''
import Foundation
import DropSpaceCore
import DropSpaceInfrastructure

actor Progress {
    var counts: [Int] = []
    func report(_ document: LyricsDocument) {
        counts.append(document.lines.filter { $0.translationOrigin == .localAI }.count)
    }
}

@main @MainActor struct Review {
    struct Failure: Error { let message: String; init(_ message: String) { self.message = message } }
    static let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
    static let app = root.appendingPathComponent("DropSpace.app/Contents")
    static let identifier = FastTextLanguageIdentifier(
        executable: app.appendingPathComponent("Helpers/language-worker"),
        model: app.appendingPathComponent("Resources/LanguageModels/lid.176.bin"))

    static func run() async throws -> [String: Any] {
        let query = LyricsQuery(title: "The quiet river", duration: 30, trackIdentity: "review")
        let english = try LyricsParser.parse("[00:01]In the morning we walk along the quiet river and watch the sunlight on the water.", provider: .localLrc)
        let chinese = try LyricsParser.parse("[00:01]清晨，我们沿着安静的河岸散步。\n[00:06]阳光慢慢洒在水面上。", provider: .localLrc)
            .binding(.init(title: query.title, artist: "", album: "", duration: 30, score: 1, candidateID: "review"), to: query)
        let own = try await identifier.prepare(english, target: "en")
        let switched = try await identifier.prepare(own, target: "zh")
        let native = try await identifier.prepare(chinese, target: "zh")
        let source = try await identifier.prepare(native, target: "en")
        let stats = await identifier.statistics()
        await identifier.stop(clearPredictions: true)
        guard let en = own.translationAdmission, let zh = source.translationAdmission,
              en.decision == .originalTarget, native.translationAdmission?.decision == .originalTarget,
              switched.translationAdmission?.decision == .allowAI, zh.decision == .allowAI,
              switched.translationAdmission?.originalPrediction.cacheHit == true, zh.originalPrediction.cacheHit,
              stats.modelLoads == 1, stats.predictions == 2 else { throw Failure("Language identification or admission") }
        let language: [String: Any] = [
            "en": en.originalPrediction.score, "zh": zh.originalPrediction.score, "targetSwitchCacheHit": true,
            "modelLoads": stats.modelLoads, "predictions": stats.predictions, "modelSHA256": FastTextLanguageIdentifier.modelSHA256
        ]
        var receipt: [String: Any] = [
            "language": language,
            "translation": ["status": "not_requested"]
        ]
        let args = CommandLine.arguments
        guard args[1] != "none" else { return receipt }
        let directory = root.appendingPathComponent("Models")
        let store = try AIModelStore(directory: directory, budget: DownloadBudget())
        let model = try store.catalog.model("hy-mt2-18-q8-plain-beta")
        guard let license = store.catalog.licenses(model).first else { throw Failure("Missing license asset") }
        if args[1] == "fetch" {
            // The native installer restricts GitHub redirects and verifies both
            // assets against the pinned manifest before handing them to inference.
            try await store.install(model.id, consent: true)
        } else {
            let input = URL(fileURLWithPath: args[2]), parent = input.deletingLastPathComponent()
            let name = license.sha256 + ".license.txt"
            let candidates = args.count > 3 ? [URL(fileURLWithPath: args[3])] :
                [parent.appendingPathComponent(name), parent.appendingPathComponent(license.name)]
            guard let terms = candidates.first(where: { FileManager.default.fileExists(atPath: $0.path) })
                else { throw Failure("Provide the corresponding license with --license") }
            try FileManager.default.copyItem(at: terms, to: directory.appendingPathComponent(name))
            try FileManager.default.copyItem(at: input, to: directory.appendingPathComponent(model.fullsha + ".gguf"))
        }
        let worker = PlainHyTranslationWorker(executable: app.appendingPathComponent("Helpers/plain-lyrics-worker"), models: store)
        let cache = root.appendingPathComponent("Cache")
        let translator = PlainHyLyricsTranslator(cache: LyricsCache(directory: cache), worker: worker)
        let progress = Progress()
        var settings = LyricsSettings()
        settings.aiTranslationEnabled = true
        settings.aiModelID = model.id
        settings.gpuAccelerationEnabled = false
        settings.gpuBackend = "cpu"
        let result: PlainHyTranslationResult
        do {
            result = try await translator.translate(query: query, document: source, target: "en", settings: settings,
                progress: { await progress.report($0) })
        } catch { await worker.stop(); throw error }
        let execution = await worker.lastExecution
        await worker.stop()
        if let failure = result.workerFailure, failure == .unavailableMemory || failure == .memoryPressure {
            receipt["translation"] = ["status": "skipped", "reason": failure.rawValue]
            return receipt
        }
        let lines = result.document.lines.compactMap {
            $0.translationOrigin == .localAI ? LyricsDisplay.secondary($0, target: "en", enabled: true, showAI: false) : nil
        }
        let counts = await progress.counts
        guard !result.fromCache, result.outcome == .translated, execution?.backend == "cpu",
              execution?.usedCPUFallback == false, lines.count == 2, counts == [1, 2] else {
            throw Failure(result.reason ?? "Incomplete CPU translation or row progress")
        }
        // Read the finished result through a fresh disk-cache owner. A stopped
        // worker must remain stopped on the second pass.
        let replay = PlainHyLyricsTranslator(cache: LyricsCache(directory: cache), worker: worker)
        let hit: PlainHyTranslationResult
        do {
            hit = try await replay.translate(query: query, document: source, target: "en", settings: settings)
        } catch { await worker.stop(); throw error }
        let repeated = await worker.lastExecution
        guard hit.fromCache, hit.outcome == .translated, repeated == nil,
              hit.document.lines.map(\.secondary) == result.document.lines.map(\.secondary) else {
            await worker.stop()
            throw Failure(result.cacheWarning ?? "CPU translation disk cache replay")
        }
        let output = lines.joined(separator: " ")
        let prediction = try await identifier.predict(output, role: .original)
        guard LyricsLanguagePolicy.predictionMatches(prediction, sample: output, target: "en") else {
            throw Failure("Translated lines did not meet the English language threshold")
        }
        receipt["translation"] = ["status": "passed", "backend": "cpu", "lines": lines,
            "progressRows": counts, "diskCacheHit": true,
            "modelSHA256": model.fullsha, "licenseSHA256": license.sha256]
        return receipt
    }

    static func main() async {
        do {
            let receipt = try await run()
            await identifier.stop()
            print(String(decoding: try JSONSerialization.data(withJSONObject: receipt), as: UTF8.self))
        } catch {
            await identifier.stop()
            print("Language review failed", error)
            exit(1)
        }
    }
}
'''


def build_driver(work):
    products = Path(subprocess.check_output(["swift", "build", "--package-path", ROOT, "-c", "release",
                                             "--show-bin-path"], text=True).strip())
    objects = [file for target in ("DropSpaceCore", "DropSpaceInfrastructure")
               for file in sorted((products / (target + ".build")).glob("*.o"))]
    source, executable = work / "Review.swift", work / "Review"
    source.write_text(DRIVER, encoding="utf-8")
    subprocess.run(["xcrun", "swiftc", "-swift-version", "6", "-parse-as-library", "-target", "arm64-apple-macosx26.0",
                    "-I", products / "Modules", "-I", ROOT / "Sources/CSQLite", "-I", ROOT / "Sources/CZlib",
                    source, *objects, "-lsqlite3", "-lz", "-o", executable], check=True)
    return executable


def probe(worker, option):
    started = time.monotonic()
    try:
        data = subprocess.check_output([worker, option], timeout=10)
    except subprocess.TimeoutExpired as error:
        stage = "after output" if error.output else "before output"
        raise SystemExit(f"{option} exceeded 10 s {stage}") from None
    elapsed = round((time.monotonic() - started) * 1000)
    print(f"{option} completed in {elapsed} ms", file=sys.stderr, flush=True)
    return json.loads(data), elapsed


def review(args, work):
    subprocess.run(["/usr/bin/ditto", "-x", "-k", args.archive, work], check=True)
    app = work / "DropSpace.app"
    subprocess.run(["/usr/bin/codesign", "--verify", "--strict", "--deep", app], check=True)
    info = plistlib.loads((app / "Contents/Info.plist").read_bytes())
    bundle = "DropSpaceMac_DropSpaceCore.bundle"
    (work / bundle).symlink_to(app / "Contents/Resources" / bundle, target_is_directory=True)
    worker = app / "Contents/Helpers/plain-lyrics-worker"
    version, version_ms = probe(worker, "--version")
    cpu, cpu_ms = probe(worker, "--check-cpu")
    if (cpu["protocol"] != 1 or cpu["backend"] != "cpu" or not cpu["cpuAvailable"]
            or not cpu["metalLinked"] or cpu["metalDeviceCount"] != 0):
        raise SystemExit(f"Unexpected CPU backend registration: {cpu}")
    capabilities, capabilities_ms = probe(worker, "--capabilities")
    if (version["profile"] != "hy-q8-plain-resident-v1" or version["protocol"] != 1 or
            (capabilities["protocol"], capabilities["platform"], capabilities["architecture"]) != (1, "macos", "arm64")):
        raise SystemExit("Unexpected translation worker protocol")
    driver = args.driver.resolve() if args.driver else build_driver(work)
    mode, skip = ["none"], None
    if args.fetch_18b or args.model:
        if capabilities["reclaimableHostBytesEstimate"] < 4 * 1024**3:
            skip = "Less than the required 3 GiB resident budget plus 1 GiB startup reserve"
        elif shutil.disk_usage(work).free < 2 * 1024**3:
            skip = "Insufficient space for the isolated 1.8B component"
        elif args.fetch_18b:
            mode = ["fetch"]
        else:
            mode = ["local", args.model.resolve()] + ([args.license.resolve()] if args.license else [])
    print(f"Verified CPU registry. Translation input: {mode[0]}", file=sys.stderr, flush=True)
    result = subprocess.run([driver, *mode], cwd=work, stdout=subprocess.PIPE, text=True, timeout=2100)
    if result.returncode:
        raise SystemExit(result.stdout.strip() or f"Language review exited with {result.returncode}")
    receipt = json.loads(result.stdout)
    if skip:
        receipt["translation"] = {"status": "skipped", "reason": skip}
    receipt.update(version=info["DropSpaceVersionLabel"], translationEngine=version["engineCommit"],
                   capabilities=capabilities, cpuProbe=cpu,
                   probeMs={"version": version_ms, "cpu": cpu_ms, "capabilities": capabilities_ms})
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, default=ARCHIVE, help="Trusted local ZIP from package.py")
    parser.add_argument("--build-driver", type=Path, help="Build the Swift host for a separate Apple Silicon runner")
    parser.add_argument("--driver", type=Path, help="Swift host built by the same workflow against the matching sources")
    choice = parser.add_mutually_exclusive_group()
    choice.add_argument("--model", type=Path, help="Existing 1.8B Q8_0 GGUF with its matching license")
    choice.add_argument("--fetch-18b", action="store_true", help="Download the pinned 1.8B model and license into RUNNER_TEMP")
    parser.add_argument("--license", type=Path, help="Local license if stored separately from --model")
    args = parser.parse_args()
    if args.license and not args.model:
        parser.error("--license requires --model")
    if args.fetch_18b and not os.getenv("RUNNER_TEMP"):
        parser.error("--fetch-18b requires RUNNER_TEMP")
    if platform.system() != "Darwin" or platform.machine() != "arm64":
        parser.error("Use an Apple silicon Mac with the matching Swift Release build")
    with tempfile.TemporaryDirectory(prefix="DropSpaceLanguage-", dir=os.getenv("RUNNER_TEMP")) as folder:
        if args.build_driver:
            shutil.copy2(build_driver(Path(folder).resolve()), args.build_driver)
            return
        receipt = review(args, Path(folder).resolve())
    print(json.dumps(receipt, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
