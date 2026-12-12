import AppKit
@preconcurrency import ApplicationServices
import Observation
import DropSpaceCore

public enum NeteaseTransportCommand: String, Sendable, CaseIterable {
    case play, pause, previous, next
}

/// The DLC card and the media session use the same player owner. The same
/// public menu and semantic playback adapter also handles QQ Music and Kugou.
@MainActor @Observable public final class NativeNeteaseControls {
    public enum State: String, Sendable { case notInspected, notInstalled, notRunning, disconnected, needsPermission, available, noControls, failed }
    public nonisolated static let bundleID = "com.netease.163music"
    public nonisolated static let sources: Set<String> = [bundleID, "com.tencent.QQMusicMac", "com.kugou.mac.Music"]
    public let sourceID: String
    public private(set) var state = State.notInspected
    public private(set) var version: String?
    public private(set) var commands = Set<NeteaseTransportCommand>()
    public private(set) var busy = false
    public private(set) var errorCode: Int32?
    public private(set) var connected = false
    public private(set) var hasMetadata = false
    public private(set) var hasTimeline = false
    public private(set) var canSeek = false
    @ObservationIgnored private let adapter = AccessiblePlayerBridge()
    @ObservationIgnored private var work: Task<AccessiblePlayerReading, Error>?
    @ObservationIgnored private var cleanup: Task<Void, Never>?
    @ObservationIgnored private var revision = 0
    @ObservationIgnored private var closed = false
    @ObservationIgnored private var process: AccessiblePlayerIdentity?
    @ObservationIgnored private var lastReading: AccessiblePlayerReading?
    @ObservationIgnored private var visible = false

    public convenience init() { self.init(sourceID: Self.bundleID) }
    init(sourceID: String) { self.sourceID = sourceID }

    func configure(_ enabled: Bool) {
        guard !closed, enabled != connected else { return }
        connected = enabled
        reset()
        if visible { inspect() }
    }

    public func setVisible(_ visible: Bool) {
        self.visible = visible
        if visible { inspect() }
    }

    public func inspect() {
        Task { [weak self] in await self?.refresh() }
    }
    public func reconnect() async {
        guard !closed, connected else { return }
        reset()
        await refresh()
    }
    public func refresh() async {
        guard !closed, !busy else { return }
        busy = true
        defer { busy = false }
        _ = try? await read()
    }

    public func perform(_ command: NeteaseTransportCommand) {
        guard commands.contains(command), !busy, connected else { return }
        let track = lastReading?.snapshot.trackID
        Task { [weak self] in _ = try? await self?.read(.transport(command), expected: track) }
    }
    public func requestPermission() {
        guard !closed else { return }
        _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
        inspect()
    }
    public func openPlayer() {
        guard !closed, let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: sourceID) else { return }
        NSWorkspace.shared.openApplication(at: url, configuration: .init()) { [weak self] _, _ in
            Task { @MainActor [weak self] in self?.inspect() }
        }
    }

    func snapshot() async throws -> AccessiblePlayerReading? {
        guard connected else { return nil }
        return try await read()
    }
    func command(_ command: MediaCommand, expected: MediaSnapshot) async throws {
        guard connected else { throw DropSpaceError.unavailable("The player connection was disabled") }
        let action: AccessiblePlayerAction
        switch command {
        case .playPause: action = .transport(expected.playing ? .pause : .play)
        case .next: action = .transport(.next)
        case .previous: action = .transport(.previous)
        case .seek(let seconds): action = .seek(seconds)
        }
        guard try await read(action, expected: expected.trackID) != nil else {
            throw DropSpaceError.unavailable("Playback control unavailable")
        }
    }

    func playerDidExit() {
        if process != nil { reset() }
        if (visible || connected) && state != .notInstalled && state != .notRunning { state = .notRunning }
    }

    private func read(_ action: AccessiblePlayerAction? = nil, expected: String? = nil) async throws -> AccessiblePlayerReading? {
        guard !closed else { throw CancellationError() }
        let run = revision
        if let cleanup { await cleanup.value }
        while let work {
            let latest = try await work.value
            if action == nil { return latest }
        }
        try Task.checkCancellation()
        guard !closed, run == revision else { throw CancellationError() }
        let apps = NSRunningApplication.runningApplications(withBundleIdentifier: sourceID).filter { !$0.isTerminated }
        guard let app = apps.first, apps.count == 1, let start = app.launchDate else {
            let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: sourceID)
            version = url.flatMap { Bundle(url: $0)?.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String }
            clear(url == nil ? .notInstalled : apps.isEmpty ? .notRunning : .noControls)
            return nil
        }
        let identity = AccessiblePlayerIdentity(bundle: sourceID, name: app.localizedName ?? sourceID,
            pid: app.processIdentifier, launched: start)
        if process != identity {
            if action != nil { throw CancellationError() }
            version = app.bundleURL.flatMap { Bundle(url: $0)?.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String }
            process = identity
        }
        // Inspection before opt-in reports only installation and version.
        guard connected else { clear(.disconnected); return nil }
        guard AXIsProcessTrusted() else { clear(.needsPermission); return nil }
        if action != nil { busy = true }
        let includeMetadata = connected, adapter = adapter
        let operation = Task {
            // Clear the slot before waking either a poll or a queued command.
            defer {
                if revision == run {
                    work = nil
                    if action != nil { busy = false }
                }
            }
            do {
                let result = try await adapter.read(identity, includeMetadata: includeMetadata, action: action, expected: expected)
                guard !closed, revision == run, identity.current else { throw CancellationError() }
                lastReading = result
                errorCode = nil
                commands = result.commands
                hasMetadata = !result.snapshot.title.isEmpty
                hasTimeline = result.snapshot.duration > 0
                canSeek = result.snapshot.canSeek
                state = result.snapshot.hasSession ? .available : .noControls
                return result
            } catch is CancellationError { throw CancellationError() }
            catch {
                if revision == run { clear(AXIsProcessTrusted() ? .failed : .needsPermission, code: (error as? PlayerAXFailure)?.code) }
                throw error
            }
        }
        work = operation
        if action == nil { return try await operation.value }
        return try await withTaskCancellationHandler {
            try await operation.value
        } onCancel: { operation.cancel() }
    }
    private func clear(_ state: State, code: Int32? = nil) {
        self.state = state; errorCode = code
        lastReading = nil; commands = []
        hasMetadata = false; hasTimeline = false; canSeek = false
    }

    private func reset() {
        revision &+= 1
        clear(.notInspected)
        busy = false; process = nil
        let old = work, prior = cleanup, adapter = adapter
        work = nil; old?.cancel()
        cleanup = Task {
            await prior?.value
            _ = try? await old?.value
            await adapter.disconnect()
        }
    }
    func drain() async {
        await cleanup?.value
        _ = try? await work?.value
    }
    public func shutdown() async {
        closed = true; connected = false; visible = false
        reset()
        await drain()
    }
}
