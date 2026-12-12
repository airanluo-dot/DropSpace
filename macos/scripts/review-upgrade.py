#!/usr/bin/env python3
"""Manual acceptance of the local arm64 DMG. Never opens an existing profile."""
import base64
import hashlib
import json
import platform
import plistlib
from contextlib import closing
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import unicodedata

ROOT = Path(__file__).resolve().parents[1]
DISK = ROOT / "dist/candidate/DropSpace-macOS-arm64.dmg"
TEXT = "资料迁移 " + "A" * 4096 + " 🏔️"
LINK = "https://example.org/archive#legacy"
PREFIX = "B010CAFE-BEAD-4555-9000-00000000000"
PAYLOAD = PREFIX + "9.png"
PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")

# AppKit owns launch, open-document delivery and graceful termination. Only the
# new instance at our copied bundle URL may receive a termination request.
DRIVER = r'''
@preconcurrency import AppKit
import DropSpaceCore
import SQLite3

struct Failure: Error { let detail: String; init(_ message: String) { detail = message } }

@main @MainActor struct Review {
    static func main() {
        let helper = NSApplication.shared
        helper.setActivationPolicy(.prohibited)
        Task {
            do { try await launch(); exit(0) }
            catch { print("Upgrade review failed", error); exit(1) }
        }
        helper.run()
    }

    static func wait(_ label: String, until condition: () throws -> Bool) async throws {
        let deadline = ContinuousClock.now.advanced(by: .seconds(40))
        while try !condition() {
            guard ContinuousClock.now < deadline else { throw Failure(label) }
            try await Task.sleep(for: .milliseconds(150))
        }
    }

    static func received(_ path: String, count: Int) -> Bool {
        var db: OpaquePointer?
        defer { sqlite3_close(db) }
        guard sqlite3_open_v2(path, &db, SQLITE_OPEN_READONLY, nil) == SQLITE_OK else { return false }
        let sql = """
            SELECT count(*) FROM items WHERE hidden=0 AND source=1 AND kind=1
            AND json_extract(body,'$.batchAcquisition')='macos-open-files'
            """
        var statement: OpaquePointer?
        defer { sqlite3_finalize(statement) }
        return sqlite3_prepare_v2(db, sql, -1, &statement, nil) == SQLITE_OK &&
            sqlite3_step(statement) == SQLITE_ROW && sqlite3_column_int64(statement, 0) == Int64(count)
    }

    static func launch() async throws {
        let args = CommandLine.arguments
        let bundle = URL(fileURLWithPath: args[1], isDirectory: true).resolvingSymlinksInPath()
        let root = URL(fileURLWithPath: args[2], isDirectory: true)
        let document = URL(fileURLWithPath: args[3])
        let expected = Int(args[4])!
        let settings = try SettingsMerge.decodeStored(Data(contentsOf: root.appendingPathComponent("settings.json")))
        guard settings.islandAppearance.idleContent == .logo, settings.theme == .light,
              settings.islandAppearance.glassStyle == .solid, !settings.automaticDownloadConnections,
              settings.maxDownloadConnections == 7, settings.lyricsTranslationTargetExplicit,
              settings.lyricsTranslationTarget == .en, settings.retentionDays == 17, settings.clipboardPaused,
              !settings.startAtLogin, !settings.autoCheckForUpdates else { throw Failure("Beta 1 settings migration") }
        func configuration(new: Bool) -> NSWorkspace.OpenConfiguration {
            let result = NSWorkspace.OpenConfiguration()
            result.environment = ["DROPSPACE_DATA_DIRECTORY": root.path,
                                  "HOME": root.path, "CFFIXED_USER_HOME": root.path,
                                  "TMPDIR": root.appendingPathComponent("tmp").path + "/"]
            result.arguments = ["-ApplePersistenceIgnoreState", "YES", "-NSQuitAlwaysKeepsWindows", "NO"]
            result.addsToRecentItems = false
            result.allowsRunningApplicationSubstitution = false
            result.createsNewApplicationInstance = new
            result.promptsUserIfNeeded = false
            return result
        }
        let workspace = NSWorkspace.shared
        let app = try await workspace.openApplication(at: bundle, configuration: configuration(new: true))
        guard app.bundleURL?.resolvingSymlinksInPath().path == bundle.path else { throw Failure("Unexpected bundle") }
        do {
            try await wait("Application failed to finish launching") {
                if app.isTerminated { throw Failure("Unexpected exit before document delivery") }
                return app.isFinishedLaunching
            }
            let destination = try await workspace.open([document], withApplicationAt: bundle,
                                                       configuration: configuration(new: false))
            guard destination.processIdentifier == app.processIdentifier else { throw Failure("Wrong document target") }
            try await wait("No committed open-document record") {
                if app.isTerminated { throw Failure("Unexpected exit while importing") }
                return received(root.appendingPathComponent("workspace.sqlite").path, count: expected)
            }
        } catch {
            if !app.isTerminated { _ = app.terminate() }
            throw error
        }
        guard app.terminate() else { throw Failure("Graceful quit request rejected") }
        try await wait("Application did not finish quitting") { app.isTerminated }
        print("Normal quit after open-document event", expected)
    }
}
'''


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(*args):
    subprocess.run([str(part) for part in args], check=True)


def prepare(profile):
    """The v1 schema and JSON representation come from f0febba's ItemStore and JSONEncoder."""
    (profile / "tmp").mkdir(parents=True)
    (profile / "Payloads").mkdir()
    (profile / "Payloads" / PAYLOAD).write_bytes(PNG)
    settings = {
        "privacyChoicesCompleted": True, "language": "zh-CN", "clipboardPaused": True,
        "captureImages": False, "startAtLogin": False, "autoCheckForUpdates": False,
        "autoDownloadUpdates": False, "maxDownloadConnections": 7, "retentionDays": 17,
        "lyricsTranslationTarget": "en", "theme": "light",
        "islandAppearance": {"showLogoWhenIdle": True, "theme": "light"},
        "islandActivity": {"useMediaSourceAllowList": True, "allowedMediaSourceAppIDs": []},
        "lyrics": {"localOnly": True, "aiTranslationEnabled": False},
    }
    (profile / "settings.json").write_text(json.dumps(settings), encoding="utf-8")
    with closing(sqlite3.connect(profile / "workspace.sqlite")) as db:
        db.executescript("""
            PRAGMA journal_mode=WAL;
            PRAGMA user_version=1;
            CREATE TABLE items(id TEXT PRIMARY KEY,source INTEGER NOT NULL,kind INTEGER NOT NULL,
                pinned INTEGER NOT NULL,created REAL NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,body TEXT NOT NULL);
            CREATE INDEX items_source_created ON items(source,created DESC);
            CREATE INDEX items_pinned_created ON items(pinned,created DESC);
            CREATE TABLE undo(slot INTEGER PRIMARY KEY CHECK(slot=1),receipt TEXT NOT NULL,originals TEXT NOT NULL);
            CREATE TABLE cleanup(path TEXT PRIMARY KEY,attempts INTEGER NOT NULL DEFAULT 0,error TEXT);
            CREATE TABLE owned_imports(id TEXT PRIMARY KEY,paths TEXT NOT NULL);
        """)

        def insert(number, source, kind, title, pinned, status=1, **details):
            # SQLite stores Unix seconds. Swift's default Date JSON epoch is 2001.
            identifier = PREFIX + str(number)
            item = dict(id=identifier, source=source, kind=kind, isPinned=pinned, title=title, status=status,
                        createdAt=1760000000 - 978307200, revision=1, **details)
            db.execute("INSERT INTO items VALUES (?,?,?,?,1760000000,0,?)",
                       (identifier, source, kind, pinned, json.dumps(item, ensure_ascii=False)))
        insert(1, 1, 3, "资料迁移", True, text=TEXT)
        insert(2, 2, 5, "example.org", True, text=LINK)
        for index in (3, 4):
            title = f"参考-{index}.txt"
            insert(index, 1, 1, title, False, status=2, file={"path": str(profile / title), "availabilityReason": "missing"},
                   batchID=PREFIX + "8", batchIndex=index - 3, batchCount=2, batchAcquisition="file-drop")
        insert(5, 2, 4, "图片", True, payloadPath=PAYLOAD, fingerprint=hashlib.sha256(PNG).hexdigest())
        db.commit()


def check(profile, documents):
    backups = list(profile.glob("workspace-v1-*.sqlite"))
    require(len(backups) == 1, "Expected exactly one Beta 1 snapshot")

    def read(file):
        return closing(sqlite3.connect(file.as_uri() + "?mode=ro", uri=True))

    with read(backups[0]) as old:
        require(old.execute("PRAGMA user_version").fetchone() == (1,), "Snapshot schema")
        originals = dict(old.execute("SELECT id,body FROM items"))
        require(len(originals) == 5 and json.loads(originals[PREFIX + "1"])["text"] == TEXT, "Snapshot contents")
    with read(profile / "workspace.sqlite") as db:
        require(db.execute("PRAGMA user_version").fetchone() == (2,), "Migration did not commit")
        require(db.execute("PRAGMA foreign_key_check").fetchall() == [], "Dangling foreign keys")
        rows = dict(db.execute("SELECT id,body FROM items JOIN item_lookup USING(id) WHERE hidden=0"))
        require(len(rows) == 5 + len(documents), "Unexpected number of indexed records")
        require(db.execute("SELECT id,content FROM item_text").fetchall() == [(PREFIX + "1", TEXT)], "Full text")
        require(json.loads(rows[PREFIX + "1"])["deferredTextLength"] == len(TEXT.encode("utf-16-le")) // 2, "Text length")
        require(json.loads(rows[PREFIX + "2"])["text"] == LINK, "URL fragment")
        require(db.execute("SELECT count(*) FROM items WHERE pinned=1").fetchone() == (3,), "Pinned records")
        require(db.execute("SELECT batch_index FROM item_lookup WHERE batch=? ORDER BY batch_index",
                           (PREFIX + "8",)).fetchall() == [(0,), (1,)], "Original batch membership")
        require(db.execute("SELECT payload FROM item_lookup WHERE id=?", (PREFIX + "5",)).fetchone() == (PAYLOAD,), "Attachment reference")
        received = [json.loads(body) for key, body in rows.items() if key not in originals]
        # A bookmark may resolve /private/var as /var on relaunch. Compare
        # both canonical names and live identities, including after refresh.
        def canonical(path):
            return unicodedata.normalize("NFC", str(path.resolve(strict=True)))

        paths = [Path(item["file"]["path"]) for item in received if item.get("batchAcquisition") == "macos-open-files"]
        require(len(paths) == len(documents), "Finder acquisition count")
        for document in documents:
            matches = [path for path in paths if canonical(path) == canonical(document) and path.samefile(document)]
            require(len(matches) == 1, f"Expected Finder document {document}, observed {paths}")
            if matches[0] != document:
                print("Bookmark resolved the same Finder document", document, "as", matches[0])
    require((profile / "Payloads" / PAYLOAD).read_bytes() == PNG, "Changed attachment")
    return backups[0].name, hashlib.sha256(backups[0].read_bytes()).hexdigest()


def main():
    require(platform.system() == "Darwin" and platform.machine() == "arm64", "Requires an Apple silicon Mac")
    require(DISK.is_file(), "First prepare the local Release DMG in macos/dist/candidate")
    root = Path(tempfile.mkdtemp(prefix="DropSpaceUpgrade-")).resolve()
    print("Isolated upgrade evidence", root, flush=True)
    profile, mount, bundle = root / "profile", root / "mounted", root / "DropSpace.app"
    prepare(profile)
    settings = (profile / "settings.json").read_bytes()
    mount.mkdir()
    run("/usr/bin/hdiutil", "attach", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, DISK)
    try:
        run("/usr/bin/ditto", mount / "DropSpace.app", bundle)
    finally:
        run("/usr/bin/hdiutil", "detach", mount)
    run("/usr/bin/codesign", "--verify", "--strict", "--deep", bundle)
    info = plistlib.loads((bundle / "Contents/Info.plist").read_bytes())
    require(info.get("DropSpaceVersionLabel") == "v0.1.0 Beta 2", "Unexpected candidate version")

    products = Path(subprocess.check_output(["swift", "build", "--package-path", str(ROOT), "-c", "release",
                                             "--show-bin-path"], text=True).strip())
    objects = sorted((products / "DropSpaceCore.build").glob("*.o"))
    require(objects, "Expected Release DropSpaceCore build products from the package step")
    source, driver = root / "Upgrade.swift", root / "Review"
    source.write_text(DRIVER, encoding="utf-8")
    run("xcrun", "swiftc", "-swift-version", "6", "-parse-as-library", "-target", "arm64-apple-macosx26.0",
        "-I", products / "Modules", source, *objects, "-lsqlite3", "-o", driver)
    documents = []
    first = None
    for attempt in (1, 2):
        document = root / f"Finder 文件 {attempt}.txt"
        document.write_text("DropSpace " + str(attempt), encoding="utf-8")
        documents.append(document)
        run(driver, bundle, profile, document, attempt)
        snapshot = check(profile, documents)
        require(first is None or snapshot == first, "The second launch replaced the Beta 1 snapshot")
        first = snapshot
        require((profile / "settings.json").read_bytes() == settings, "Upgrade unexpectedly rewrote preferences")
        require(document.read_text(encoding="utf-8") == "DropSpace " + str(attempt), "Changed source file")
    print("OK Release DMG, Beta 1 settings and SQLite, snapshot, full text, payload, two Finder opens and normal quits")


if __name__ == "__main__":
    main()
