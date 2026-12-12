#!/usr/bin/env python3
"""Build an ad-hoc signed development/release candidate. Does not publish or assert parity."""
import argparse
import hashlib
import json
import os
import pathlib
import plistlib
import shutil
import stat
import subprocess
import tempfile
import time
import zipfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
REPO = ROOT.parent

def run(*args, **kwargs):
    return subprocess.run([str(x) for x in args], check=True, **kwargs)

def digest(file):
    with open(file, "rb") as stream:
        hasher = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            hasher.update(chunk)
        return hasher.hexdigest()

def create_image(stage, dmg, version):
    # Disk Arbitration can briefly hold a new image on hosted Macs. The
    # output directory belongs to this invocation, so a retry can replace
    # its partial image without touching any previously delivered build.
    command = ["/usr/bin/hdiutil", "create", "-ov", "-volname", "DropSpace " + version,
               "-srcfolder", stage, "-format", "UDZO", "-fs", "APFS", dmg]
    for attempt in range(3):
        result = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                text=True, env={**os.environ, "LC_ALL": "C"})
        print(result.stdout, flush=True)
        if result.returncode == 0:
            return
        if "resource busy" not in result.stdout.lower() or attempt == 2:
            result.check_returncode()
        time.sleep(2 ** (attempt + 1))

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--skip-build", action="store_true", help="Package previously built Release products; byte validation still runs")
    parser.add_argument("--output", type=pathlib.Path, default=ROOT / "dist" / "development")
    args = parser.parse_args()
    output = args.output.resolve()
    if output.exists():
        raise SystemExit("Output already exists; choose a new directory to preserve earlier evidence.")
    version = (ROOT / "RELEASE_VERSION").read_text().strip()
    tag = "macos-" + version
    if not args.skip_build:
        run(ROOT / "scripts/build.sh", env={**os.environ, "CONFIGURATION": "Release"})
    app_source = ROOT / "build/Build/Products/Release/DropSpace.app"
    if not app_source.is_dir():
        raise SystemExit("Release app is missing. Run macos/scripts/build.sh with CONFIGURATION=Release.")
    output.mkdir(parents=True)
    with tempfile.TemporaryDirectory(prefix="package-", dir=ROOT / "build") as temporary:
        stage = pathlib.Path(temporary)
        app = stage / "DropSpace.app"
        shutil.copytree(app_source, app, symlinks=True)
        helpers = app / "Contents/Helpers"
        required_helpers = {"DropSpaceAgentClient", "DropSpaceUpdateHelper", "plain-lyrics-worker",
                            "language-worker", "module-guardian"}
        if {file.name for file in helpers.iterdir()} != required_helpers:
            raise SystemExit("Unexpected or missing signed helper in the Release app.")
        with (app / "Contents/Info.plist").open("rb") as stream:
            info = plistlib.load(stream)
        if info.get("DropSpaceReleaseTag") != tag or info.get("CFBundleIdentifier") != "io.github.airanluo-dot.DropSpace.macOS":
            raise SystemExit("Version or bundle identity disagrees with the release source.")
        # The app is sealed by Xcode after the single embedding phase. Preserve
        # its runtime flags and Apple Events entitlement when staging packages.
        resources = app / "Contents/Resources"
        for name in ("DropSpace.icns", "DropSpaceLogo.png", "default.metallib", "LanguageModels/lid.176.bin", "Distribution.md",
                     "ThirdPartyLicenses/Attribution.md", "ThirdPartyLicenses/llama.cpp-LICENSE.txt",
                     "ThirdPartyLicenses/fastText-LICENSE.txt"):
            if not (resources / name).is_file():
                raise SystemExit("Missing native resource: " + name)
        bundled = list(resources.rglob("Localizable.xcstrings"))
        if len(bundled) != 1:
            raise SystemExit("Missing or duplicate SwiftPM interface catalog.")
        source = ROOT / "Sources/DropSpaceCore/Resources"
        for item in source.rglob("*"):
            if item.is_file() and not item.name.startswith("."):
                packaged = bundled[0].parent / item.relative_to(source)
                if not packaged.is_file() or digest(packaged) != digest(item):
                    raise SystemExit("Stale or missing Swift package resource: " + str(item.relative_to(source)))
        if digest(resources / "LanguageModels/lid.176.bin") != "7e69ec5451bc261cc7844e49e4792a85d7f09c06789ec800fc4a44aec362764e":
            raise SystemExit("Bundled fastText model does not match its manifest.")
        for file in [app / "Contents/MacOS/DropSpace", *helpers.iterdir()]:
            architecture = subprocess.check_output(["/usr/bin/lipo", "-archs", str(file)], text=True).strip()
            if architecture != "arm64": raise SystemExit(f"Unexpected architecture: {file.name}: {architecture}")
            load_commands = subprocess.check_output(["xcrun", "vtool", "-show-build", str(file)], text=True)
            if "minos 26.0" not in load_commands: raise SystemExit(f"Unexpected minimum OS: {file.name}")
            # The app has no embedded dynamic libraries. Reject dependencies
            # that work only because a package manager is present on the builder.
            libraries = subprocess.check_output(["xcrun", "otool", "-L", str(file)], text=True)
            for entry in libraries.splitlines()[1:]:
                library = entry.strip().split(" (compatibility version", 1)[0]
                if not library.startswith(("/System/Library/Frameworks/", "/usr/lib/")):
                    raise SystemExit(f"Non-system dependency in {file.name}: {library}")
        run("/usr/bin/codesign", "--verify", "--deep", "--strict", app)
        for name in ("DropSpaceUpdateHelper", "DropSpaceAgentClient"):
            actual = subprocess.check_output([helpers / name, "--version"], text=True).strip()
            if actual != info["DropSpaceVersionLabel"]:
                raise SystemExit(f"Stale {name} in the Release app.")
        for name in ["plain-lyrics-worker", "language-worker"]:
            run(helpers / name, "--version")
        # Stable order/time/modes make the ZIP reproducible for the same signed input bytes.
        epoch = int(os.environ.get("SOURCE_DATE_EPOCH", subprocess.check_output(["git", "-C", str(REPO), "show", "-s", "--format=%ct", "HEAD"], text=True).strip()))
        stamp = time.gmtime(max(epoch, 315532800))[:6]
        archive = output / "DropSpace-macOS-arm64.zip"
        with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as stream:
            for file in [app, *sorted(app.rglob("*"))]:
                if file.is_symlink(): raise SystemExit(f"Release archive forbids symlinks: {file}")
                relative = file.relative_to(stage).as_posix() + ("/" if file.is_dir() else "")
                entry = zipfile.ZipInfo(relative, stamp)
                entry.create_system = 3
                entry.external_attr = ((stat.S_IFDIR | 0o755) if file.is_dir() else (stat.S_IFREG | (0o755 if os.access(file, os.X_OK) else 0o644))) << 16
                entry.compress_type = zipfile.ZIP_DEFLATED
                stream.writestr(entry, b"" if file.is_dir() else file.read_bytes(), compresslevel=9)
        # DMG has filesystem metadata; reproducibility here means a repeatable recipe,
        # not a claim that hdiutil chooses identical filesystem UUIDs between runs.
        os.symlink("/Applications", stage / "Applications")
        (stage / "READ ME.txt").write_text(
            "DropSpace for macOS — " + version + "\n\n"
            "Not notarized by Apple. No Developer ID signature. Locally ad-hoc signed.\n"
            "Requires macOS 26 or later and Apple Silicon.\n"
            "Upgrading from Beta 1? Quit DropSpace and back up ~/Library/Application Support/DropSpace/macOS first.\n"
            "Beta 2 upgrades the database. A downgrade requires the entire older profile, including payloads.\n"
            "Copy DropSpace to Applications, eject this disk, then open the copied app.\n\n"
            "从 Beta 1 升级前，请退出应用并备份上面的完整数据目录。旧版无法直接打开升级后的资料库。\n"
            "将 DropSpace 拖入“应用程序”文件夹，推出磁盘后再打开。此版本使用本地签名，未经 Apple 公证。\n\n"
            "If blocked and you trust this download, use System Settings > Privacy & Security > Open Anyway.\n"
            "Do not disable Gatekeeper, SIP, or global security protections.\n"
            "https://support.apple.com/en-us/102445\n", encoding="utf-8")
        dmg = output / "DropSpace-macOS-arm64.dmg"
        create_image(stage, dmg, version)
        run("/usr/bin/hdiutil", "verify", dmg)
        def asset(file):
            return {"name": file.name, "url": f"https://github.com/airanluo-dot/DropSpace/releases/download/{tag}/{file.name}", "size": file.stat().st_size, "sha256": digest(file)}
        notes_file = ROOT / "docs/RELEASE-NOTES.md"
        notes = notes_file.read_text() if notes_file.exists() else "Development candidate. Feature parity and installation acceptance remain incomplete. Not a public release."
        manifest = {"schemaVersion": 1, "platform": "macos", "architecture": "arm64", "tag": tag,
            "channel": "beta" if "-beta." in tag else "stable", "bundleID": info["CFBundleIdentifier"],
            "bundleVersion": info["CFBundleVersion"], "minimumOS": info["LSMinimumSystemVersion"],
            "windowsBaseline": info["DropSpaceWindowsBaseline"], "signing": "ad-hoc", "notarized": False,
            "archive": asset(archive), "installer": asset(dmg), "releaseNotes": notes,
            "releaseURL": f"https://github.com/airanluo-dot/DropSpace/releases/tag/{tag}"}
        manifest_file = output / "update-manifest-macos.json"
        manifest_file.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n")
        run(helpers / "DropSpaceUpdateHelper", "--verify-release", app, manifest_file)
        (output / "SHA256SUMS-macos.txt").write_text("".join(f"{digest(file)}  {file.name}\n" for file in [archive, dmg, manifest_file]))
        receipt = {"sourceCommit": subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip(),
            "workingTreeDirty": bool(subprocess.check_output(["git", "-C", str(REPO), "status", "--porcelain"], text=True).strip()),
            "xcode": subprocess.check_output(["xcodebuild", "-version"], text=True).strip(),
            "platform": "macos-arm64", "signing": "ad-hoc", "notarized": False, "parityAccepted": False,
            "firstDownloadedInstallValidated": False, "files": {str(file.relative_to(stage)): digest(file) for file in sorted(app.rglob("*")) if file.is_file()}}
        (output / "build-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
    print(f"Candidate package prepared at {output}. Publication and functional acceptance have not been performed.")

if __name__ == "__main__": main()
