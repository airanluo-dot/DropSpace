#!/usr/bin/env python3
"""Opt-in, offline review on an ephemeral hosted Mac after package.py.

Provide the original Beta 1 release ZIP in RUNNER_TEMP. This verifies both
real helper refusals and then calls the internal exchange transaction directly
from a separate review executable. No published feed or version is simulated.
"""
import argparse
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import runpy
import sqlite3
import subprocess
import sys
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
PACKAGE = ROOT / "dist/candidate"
MANIFEST = PACKAGE / "update-manifest-macos.json"
ZIP = "DropSpace-macOS-arm64.zip"
EXE = "Contents/MacOS/DropSpace"
HELPER = "Contents/Helpers/DropSpaceUpdateHelper"
UPGRADE = runpy.run_path(str(ROOT / "scripts/review-upgrade.py"))
require = UPGRADE["require"]

# This short-lived process owns the plan and exits only after the same handoff
# used by NativeUpdateService. Its child must wait for the real parent to exit.
OWNER = r"""
import json, os, subprocess, sys, time
from pathlib import Path
file = Path(sys.argv[2])
plan = json.loads(file.read_bytes())
plan["parentPID"] = os.getpid()
file.write_text(json.dumps(plan), encoding="utf-8")
worker = subprocess.Popen(sys.argv[1:])
limit = time.monotonic() + 30
while worker.poll() is None and time.monotonic() < limit:
    saved = json.loads(file.read_bytes())
    if saved["phase"] == "waitingForExit" and saved.get("helperPID") == worker.pid:
        print("Verified handoff to swap transaction", worker.pid, flush=True)
        sys.exit(0)
    time.sleep(0.05)
sys.exit("The swap transaction did not accept its parent")
"""


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as source:
        for part in iter(lambda: source.read(1024 * 1024), b""):
            value.update(part)
    return value.hexdigest()


def extract(archive, asset, folder):
    require(archive.stat().st_size == asset["size"] and digest(archive) == asset["sha256"],
            f"Unexpected release bytes for {archive}")
    folder.mkdir()
    subprocess.run(["/usr/bin/ditto", "-x", "-k", archive, folder], check=True)
    bundle = folder / "DropSpace.app"
    subprocess.run(["/usr/bin/codesign", "--verify", "--strict", "--deep", bundle], check=True)
    info = plistlib.loads((bundle / "Contents/Info.plist").read_bytes())
    require(all(item.get("LSHandlerRank") == "Alternate" for item in info["CFBundleDocumentTypes"]),
            "Unexpected default handler declaration")
    return bundle


def build_driver(directory):
    products = Path(subprocess.check_output(
        ["swift", "build", "--package-path", ROOT, "-c", "release", "--show-bin-path"], text=True).strip())
    objects = []
    for library in ("DropSpaceCore", "DropSpaceInfrastructure"):
        files = sorted((products / (library + ".build")).glob("*.o"))
        require(files, f"Missing {library} Release objects from the package step")
        objects.extend(files)
    driver = directory / "ReviewSwap"
    subprocess.run(["xcrun", "swiftc", "-swift-version", "6", "-parse-as-library", "-target", "arm64-apple-macosx26.0",
                    "-I", products / "Modules", "-I", ROOT / "Sources/CSQLite", "-I", ROOT / "Sources/CZlib",
                    ROOT / "scripts/ReviewSwap.swift", ROOT / "Sources/DropSpaceUpdateHelper/UpdateSwap.swift",
                    *objects, "-lsqlite3", "-lz", "-o", driver], check=True)
    return driver


def prepare(profile, rollback):
    UPGRADE["prepare"](profile)
    file = profile / "settings.json"
    settings = json.loads(file.read_bytes())
    settings.update(autoCheckForUpdates=False, autoDownloadUpdates=False, autoInstallUpdates=False,
                    enableDeviceHandoff=False, enableNearbySharing=False, enableInternetSharing=False,
                    enableCrossDeviceClipboard=False, startAtLogin=False, clipboardPaused=True)
    settings["islandActivity"]["enableMediaActivity"] = False
    settings["lyrics"].update(enabled=False, localOnly=True)
    if rollback:
        # Beta 2 rejects this field before it opens the database. Beta 1 ignores
        # the unknown key and can still open the original, unmigrated workspace.
        settings["automaticDownloadConnections"] = "invalid boolean"
    file.write_text(json.dumps(settings), encoding="utf-8")
    return file.read_bytes()


def check_previous(profile):
    require(not list(profile.glob("workspace-v1-*.sqlite")), "Migration started before rollback")
    with closing(sqlite3.connect((profile / "workspace.sqlite").as_uri() + "?mode=ro", uri=True)) as db:
        require(db.execute("PRAGMA user_version").fetchone() == (1,), "Schema changed during rollback")
        rows = {key: json.loads(body) for key, body in db.execute("SELECT id, body FROM items WHERE hidden=0")}
        prefix = UPGRADE["PREFIX"]
        require(len(rows) == 5 and rows[prefix + "1"]["text"] == UPGRADE["TEXT"] and
                rows[prefix + "2"]["text"] == UPGRADE["LINK"] and
                rows[prefix + "5"]["payloadPath"] == UPGRADE["PAYLOAD"], "Lost previous workspace records")
        for index in (3, 4):
            row = rows[prefix + str(index)]
            require(row["batchID"] == prefix + "8" and row["batchIndex"] == index - 3 and
                    row["file"]["path"] == str(profile / f"参考-{index}.txt"), "Changed original file batch")
        require({key for (key,) in db.execute("SELECT id FROM items WHERE pinned=1")} ==
                {prefix + number for number in ("1", "2", "5")}, "Lost pins")
    require((profile / "Payloads" / UPGRADE["PAYLOAD"]).read_bytes() == UPGRADE["PNG"], "Changed attachment")


def review(driver, previous, release, manifest, rollback):
    mode = "rollback" if rollback else "success"
    case = driver.parent / mode
    profile = case / "profile"
    original = prepare(profile, rollback)
    env = {"HOME": str(profile), "CFFIXED_USER_HOME": str(profile), "TMPDIR": str(profile / "tmp") + "/",
           "DROPSPACE_DATA_DIRECTORY": str(profile), "RUNNER_TEMP": str(case.parents[1]),
           "RUNNER_ENVIRONMENT": os.environ["RUNNER_ENVIRONMENT"], "PATH": "/usr/bin:/bin", "LANG": "en_US.UTF-8"}
    identifier = str(uuid.uuid4()).upper()
    app = case / "DropSpace.app"
    candidate = case / f".DropSpace-candidate-{identifier}.app"
    for source, target in ((previous, app), (release, candidate)):
        subprocess.run(["/usr/bin/ditto", source, target], check=True)
    updates = profile / "Updates"
    updates.mkdir()
    plan = dict(id=identifier, application=app.as_uri(), candidate=candidate.as_uri(), manifest=manifest,
                backup=(case / f".DropSpace-backup-{identifier}.app").as_uri(), parentPID=os.getpid(),
                receipt=(updates / f"{identifier}.receipt").as_uri(), dataDirectory=profile.as_uri(), phase="prepared")
    file = updates / f"{identifier}.plan.json"
    file.write_text(json.dumps(plan), encoding="utf-8")
    if not rollback:
        subprocess.run([candidate / HELPER, "--verify-release", candidate, MANIFEST],
                       cwd=case, env=env, timeout=150, check=True)
        for bundle, reason in ((app, "Incompatible macOS update manifest"),
                               (candidate, "Update is no longer current for this process")):
            result = subprocess.run([bundle / HELPER, file], cwd=case, env=env, timeout=15,
                                    capture_output=True, text=True)
            require(result.returncode == 1 and reason in result.stderr and json.loads(file.read_bytes()) == plan,
                    f"Unexpected helper result for {bundle.name}: {result.stderr}")
            print("Confirmed production helper refusal:", reason, flush=True)

    # Inherit the job log, never a capture pipe that could keep the parent alive.
    subprocess.run([sys.executable, "-c", OWNER, driver, file, digest(previous / EXE), digest(release / EXE), mode],
                   cwd=case, env=env, check=True, timeout=40)
    helper = json.loads(file.read_bytes())["helperPID"]
    result = case / "result.txt"
    deadline = time.monotonic() + 150
    while not result.is_file() and time.monotonic() < deadline:
        try:
            os.kill(helper, 0)
        except ProcessLookupError:
            break
        time.sleep(0.2)
    phase = json.loads(file.read_bytes())["phase"]
    require(result.is_file() and result.read_text() == ("rolledBack" if rollback else "completed"),
            f"Failed {mode} review at phase {phase}")
    require((profile / "settings.json").read_bytes() == original, "Changed settings")
    if rollback:
        check_previous(profile)
        print("OK startup timeout, Beta 2 termination, restored Beta 1 launch and intact V1 workspace", flush=True)
    else:
        UPGRADE["check"](profile, [])
        print("OK transaction, Beta 2 launch receipt, retained Beta 1 backup and migrated workspace", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--beta1-zip", type=Path, required=True)
    args = parser.parse_args()
    require(platform.system() == "Darwin" and platform.machine() == "arm64" and
            os.getenv("GITHUB_ACTIONS") == "true" and os.getenv("RUNNER_ENVIRONMENT") == "github-hosted",
            "Run this opt-in review on an ephemeral GitHub-hosted Apple silicon Mac")
    temporary = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    archive = args.beta1_zip.resolve(strict=True)
    require(temporary in archive.parents, "Provide the original Beta 1 ZIP in RUNNER_TEMP")
    evidence = json.loads((ROOT / "docs/evidence/beta1-public-release-2026-10-21.json").read_bytes())
    asset = next(item for item in evidence["publicDownloads"]["downloaded"] if item["name"] == ZIP)
    manifest = json.loads(MANIFEST.read_bytes())
    require(manifest["tag"] == "macos-v0.1.0-beta.2" and manifest["archive"]["name"] == ZIP, "Expected Beta 2")
    directory = Path(tempfile.mkdtemp(prefix="DropSpaceSwap-", dir=temporary))
    print("Private swap review", directory, flush=True)
    previous = extract(archive, asset, directory / "beta1")
    release = extract(PACKAGE / ZIP, manifest["archive"], directory / "beta2")
    driver = build_driver(directory)
    for rollback in (False, True):
        review(driver, previous, release, manifest, rollback)


if __name__ == "__main__":
    main()
