import AppKit
import Carbon
import Observation
import DropSpaceCore
import DropSpaceInfrastructure

@MainActor @Observable public final class NativeMediaService: MediaSessionService {
    public static let players = [
        "com.apple.Music": "Apple Music", "com.spotify.client": "Spotify",
        NativeNeteaseControls.bundleID: "NetEase Cloud Music",
        "com.tencent.QQMusicMac": "QQ Music", "com.kugou.mac.Music": "Kugou Music"
    ]
    public private(set) var snapshot = MediaSnapshot() { didSet { onChange?(snapshot) } }
    public private(set) var coverImage: NSImage?
    public private(set) var artworkPalette: MediaArtworkPalette?
    public private(set) var heldSeek: Double?
    public var onChange: ((MediaSnapshot) -> Void)?
    public private(set) var error: String?
    public private(set) var availablePlayers: [String] = []
    public private(set) var needsConnection: Set<String> = []
    public private(set) var previewEligible: Set<String> = []
    public private(set) var automationDenied: Set<String> = []
    public let neteaseControls: NativeNeteaseControls
    private let accessible: [String: NativeNeteaseControls]
    private let scripts = MediaScripts()
    @ObservationIgnored private var downloads: MediaArtworkTransport?
    @ObservationIgnored private var timer: Timer?
    @ObservationIgnored private var observers: [NSObjectProtocol] = []
    @ObservationIgnored private var previews: [String: MediaPreviewSubscription] = [:]
    @ObservationIgnored private var sleeping = false
    @ObservationIgnored private var refreshPending = false
    @ObservationIgnored private var task: Task<Void, Never>?
    @ObservationIgnored private var controlTask: Task<Void, Error>?
    @ObservationIgnored private var controlRevision = 0
    @ObservationIgnored private var coverTask: Task<Void, Never>?
    @ObservationIgnored private var retired: Task<Void, Never>?
    @ObservationIgnored private var nextCoverAttempt = ContinuousClock.now
    @ObservationIgnored private var coverAttempts = 0
    @ObservationIgnored private var coverRevision = 0
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var suspended = false
    @ObservationIgnored private var settings = AppSettings()
    @ObservationIgnored private var playbackClock = NativePlaybackClock()

    public init() {
        let netease = NativeNeteaseControls()
        neteaseControls = netease
        var owners = [NativeNeteaseControls.bundleID: netease]
        for id in NativeNeteaseControls.sources where id != NativeNeteaseControls.bundleID {
            owners[id] = NativeNeteaseControls(sourceID: id)
        }
        accessible = owners
    }
    public func configureDownloads(_ budget: DownloadBudget) { downloads = MediaArtworkTransport(budget: budget) }
    public func controls(for source: String) -> NativeNeteaseControls? { accessible[source] }

    public func start(settings: AppSettings) {
        let old = self.settings.islandActivity, new = settings.islandActivity
        self.settings = settings
        guard new.enableMediaActivity else { stop(); return }
        let changed = old.useMediaSourceAllowList != new.useMediaSourceAllowList ||
            old.allowedMediaSourceAppIDs != new.allowedMediaSourceAppIDs ||
            old.accessibilityPlayerIDs != new.accessibilityPlayerIDs ||
            old.previewPlayerIDs != new.previewPlayerIDs
        if suspended {
            // Settings can change after reconnect has started a native read.
            // Retire its old consent before it can publish or request artwork.
            if changed || old.showArtwork != new.showArtwork { stop() }
            return
        }
        if changed {
            invalidateRead()
            for id in Array(previews.keys) where !new.previewPlayerIDs.contains(id) || !MediaSourcePolicy.allows(id, settings: new) {
                removePreview(id)
            }
        }
        configurePlayers()
        let source = snapshot.sourceID
        if !MediaSourcePolicy.allows(source, settings: new) || accessible[source]?.connected == false {
            controlTask?.cancel()
            clearSession()
        } else if !new.showArtwork, old.showArtwork {
            clearArtwork()
            if snapshot.artwork != nil { snapshot.artwork = nil }
        }
        if observers.isEmpty {
            observePlayers()
            poll()
        } else if changed || old.showArtwork != new.showArtwork { poll() }
    }

    // No per-second workspace scan for an empty allow-list, unavailable
    // players or an announcement-only session. Workspace events and the
    // explicit connect action resume discovery when a source can be read.
    private func observePlayers() {
        let center = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.didLaunchApplicationNotification, NSWorkspace.didTerminateApplicationNotification,
                     NSWorkspace.didActivateApplicationNotification, NSWorkspace.willSleepNotification, NSWorkspace.didWakeNotification] {
            observers.append(center.addObserver(forName: name, object: nil, queue: .main) { [weak self] event in
                let id = (event.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication)?.bundleIdentifier
                Task { @MainActor in
                    guard let self, !self.observers.isEmpty else { return }
                    switch name {
                    case NSWorkspace.willSleepNotification:
                        self.sleeping = true
                        self.setPolling(false)
                        self.invalidateRead()
                        for source in Array(self.previews.keys) { self.removePreview(source) }
                    case NSWorkspace.didWakeNotification:
                        self.sleeping = false
                        self.poll()
                    case NSWorkspace.didActivateApplicationNotification:
                        if id == Bundle.main.bundleIdentifier || id.map({ Self.players[$0] != nil }) == true {
                            self.poll()
                        }
                    default:
                        guard let id, Self.players[id] != nil else { return }
                        self.removePreview(id)
                        self.invalidateRead()
                        self.poll()
                    }
                }
            })
        }
    }

    private func setPolling(_ enabled: Bool) {
        guard enabled else { timer?.invalidate(); timer = nil; return }
        guard timer == nil, !suspended, !sleeping else { return }
        let timer = Timer(timeInterval: 1, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.poll(periodic: true) }
        }
        timer.tolerance = 0.1
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    private func removePreview(_ source: String) {
        previews.removeValue(forKey: source)?.stop()
        if snapshot.isBroadcastOnly, snapshot.sourceID == source { clearSession() }
    }

    private func updatePreviews(_ eligible: Set<String>) {
        let selected = eligible.intersection(settings.islandActivity.previewPlayerIDs)
        for id in Array(previews.keys) where !selected.contains(id) || previews[id]?.current != true { removePreview(id) }
        if previewEligible != eligible { previewEligible = eligible }
        for id in selected where previews[id] == nil {
            previews[id] = MediaPreviewSubscription(source: id) { [weak self] subscription, update in
                guard let self, self.previews[id] === subscription, subscription.current else { return }
                switch update {
                case .clear: subscription.latest = nil
                case .track(let snapshot): subscription.latest = snapshot
                }
                // Recheck user consent before publishing a fresh notification.
                self.poll()
            }
        }
    }

    private func configurePlayers() {
        let activity = settings.islandActivity
        for (id, controls) in accessible {
            controls.configure(MediaSourcePolicy.allows(id, settings: activity) && activity.accessibilityPlayerIDs.contains(id))
        }
    }

    private func invalidateRead() {
        generation &+= 1
        guard let previous = task else { return }
        previous.cancel()
        task = nil
        retire(previous)
    }
    private func retire(_ operation: Task<Void, Never>) {
        let prior = retired
        retired = Task { await prior?.value; await operation.value }
    }
    private func clearArtwork() {
        coverRevision &+= 1
        if let pending = coverTask {
            pending.cancel()
            retire(pending)
            coverTask = nil
        }
        coverImage = nil; artworkPalette = nil
        coverAttempts = 0
        nextCoverAttempt = .now
    }
    private func clearSession() {
        clearArtwork()
        playbackClock.reset()
        heldSeek = nil
        if snapshot.hasSession { snapshot = .init() }
    }

    public func stop() {
        setPolling(false)
        observers.forEach(NSWorkspace.shared.notificationCenter.removeObserver)
        observers = []; sleeping = false; refreshPending = false
        for source in Array(previews.keys) { removePreview(source) }
        previewEligible = []; automationDenied = []
        invalidateRead()
        controlTask?.cancel()
        for controls in accessible.values { controls.configure(false) }
        clearSession()
        error = nil; needsConnection = []; availablePlayers = []
    }
    public func suspend() { suspended = true; stop() }
    public func resume() { suspended = false; start(settings: settings) }
    public func drain() async {
        // Cancellation cannot undo a command already delivered to a player.
        _ = try? await controlTask?.value
        await retired?.value
        for controls in accessible.values { await controls.drain() }
    }
    public func reconnect() async throws {
        guard suspended else { throw DropSpaceError.unavailable("Music must retire before reconnecting") }
        try Task.checkCancellation()
        guard settings.islandActivity.enableMediaActivity else { return }
        configurePlayers()
        try await readPlayers(generation: generation)
    }
    public func connect(_ bundleID: String) async {
        guard !suspended, settings.islandActivity.enableMediaActivity, availablePlayers.contains(bundleID),
              MediaSourcePolicy.allows(bundleID, settings: settings.islandActivity) else { return }
        if let controls = accessible[bundleID] {
            if controls.connected { controls.requestPermission() }
            return
        }
        removePreview(bundleID)
        let run = generation
        let result = await scripts.permission(bundleID, ask: true)
        guard generation == run, !suspended, !Task.isCancelled else { return }
        if result != noErr { error = Localizer(settings.language)("Mac.MediaAutomationDenied", Self.players[bundleID] ?? bundleID) }
        else { error = nil }
        poll()
    }

    private func poll(periodic: Bool = false) {
        guard !suspended, !sleeping, settings.islandActivity.enableMediaActivity, controlTask == nil else { return }
        guard task == nil else {
            if !periodic { refreshPending = true }
            return
        }
        refreshPending = false
        let run = generation
        task = Task { [weak self] in
            guard let self else { return }
            defer {
                if generation == run {
                    task = nil
                    if refreshPending { poll() }
                }
            }
            do { try await readPlayers(generation: run) }
            catch is CancellationError { }
            catch { if generation == run { self.error = error.localizedDescription } }
        }
    }

    private func readPlayers(generation run: Int) async throws {
        try Task.checkCancellation()
        let running = Set(NSWorkspace.shared.runningApplications.compactMap(\.bundleIdentifier))
        let available = Self.players.keys.filter(running.contains).sorted()
        if availablePlayers != available { availablePlayers = available }
        for (source, controls) in accessible where !running.contains(source) { controls.playerDidExit() }
        var candidates: [MediaSnapshot] = []
        var artwork: [String: URL] = [:]
        var connections: Set<String> = []
        var previewable: Set<String> = []
        var denied: Set<String> = []
        var readable = false
        var failure: String?
        let ui = Localizer(settings.language)
        for id in available where MediaSourcePolicy.allows(id, settings: settings.islandActivity) {
            try Task.checkCancellation()
            do {
                if let controls = accessible[id] {
                    defer {
                        if controls.connected && controls.state != .needsPermission { readable = true }
                    }
                    if let reading = try await controls.snapshot() {
                        candidates.append(reading.snapshot)
                        artwork[id] = reading.artworkURL
                    } else if !controls.connected || controls.state == .needsPermission {
                        connections.insert(id)
                        if controls.connected { failure = ui("Mac.PlayerNeedsAccessibility") }
                    }
                } else {
                    let status = await scripts.permission(id, ask: false)
                    try Task.checkCancellation()
                    guard status == noErr else {
                        connections.insert(id)
                        if status == OSStatus(errAEEventWouldRequireUserConsent) {
                            previewable.insert(id)
                        } else if status == OSStatus(errAEEventNotPermitted) {
                            denied.insert(id)
                            failure = ui("Mac.MediaAutomationDenied", Self.players[id] ?? id)
                        } else { failure = ui("Mac.PlayerControlFailure") }
                        continue
                    }
                    readable = true
                    let reading = try await scripts.read(id)
                    candidates.append(reading.snapshot)
                    artwork[id] = reading.artworkURL
                }
            } catch is CancellationError { throw CancellationError() }
            catch { failure = ui("Mac.PlayerControlFailure") }
        }
        try Task.checkCancellation()
        guard generation == run else { throw CancellationError() }
        if needsConnection != connections { needsConnection = connections }
        if automationDenied != denied { automationDenied = denied }
        setPolling(readable)
        if !suspended {
            updatePreviews(previewable)
            candidates += available.compactMap { previews[$0]?.latest }
        }
        let selected = PlayerSessionSelection.select(candidates, current: snapshot.sourceID)
        guard selected.hasSession else {
            if snapshot.hasSession { clearSession() }
            if error != failure { error = failure }
            if let failure, candidates.isEmpty { throw DropSpaceError.unavailable(failure) }
            return
        }

        if error != nil { error = nil }
        if snapshot.trackID != selected.trackID { clearArtwork() }
        if selected.isBroadcastOnly {
            playbackClock.reset()
            if snapshot != selected { snapshot = selected }
            return
        }
        var metadata = playbackClock.observe(selected)
        if settings.islandActivity.showArtwork, snapshot.trackID == metadata.trackID { metadata.artwork = snapshot.artwork }
        if !metadata.playing && !snapshot.playing && snapshot.trackID == metadata.trackID && metadata.position == snapshot.position {
            // Do not republish an identical paused session every second.
            metadata.observedAt = snapshot.observedAt
            metadata.observedUptime = snapshot.observedUptime
        }
        if metadata != snapshot { snapshot = metadata }
        requestArtwork(metadata, url: artwork[metadata.sourceID])
    }

    private func requestArtwork(_ selected: MediaSnapshot, url: URL?) {
        guard settings.islandActivity.showArtwork, !selected.title.isEmpty, selected.artwork == nil,
              coverTask == nil, coverAttempts < 3, .now >= nextCoverAttempt else { return }
        let local = selected.sourceID == "com.apple.Music"
        guard local ? selected.sourceTrackID != MediaScripts.streamTitleID : url != nil else { return }
        // Artwork often arrives later than the track. Bound late-cover retries
        // per selection so a missing image cannot cause permanent network work.
        coverAttempts += 1
        let revision = coverRevision
        let scripts = scripts, downloads = downloads
        coverTask = Task { [weak self] in
            let asset: NativeMediaArtwork?
            if local { asset = await scripts.cover(selected) }
            else if let url { asset = try? await downloads?.fetch(url, player: selected.sourceID) }
            else { asset = nil }
            guard let self, !Task.isCancelled, revision == coverRevision, snapshot.trackID == selected.trackID else { return }
            coverTask = nil
            guard let asset, let image = NSImage(data: asset.data) else {
                nextCoverAttempt = .now.advanced(by: .seconds(local ? 5 : 30))
                return
            }
            coverImage = image; artworkPalette = asset.palette
            snapshot.artwork = asset.data
        }
    }

    public func command(_ command: MediaCommand) async throws {
        try await self.command(command, expectedTrackIdentity: snapshot.trackID)
    }
    public func command(_ command: MediaCommand, expectedTrackIdentity: String) async throws {
        guard !suspended, expectedTrackIdentity == snapshot.trackID, settings.islandActivity.enableMediaActivity,
              MediaSourcePolicy.allows(snapshot.sourceID, settings: settings.islandActivity) else {
            throw DropSpaceError.unavailable("The media source changed before the command")
        }
        guard snapshot.hasSession, Self.players[snapshot.sourceID] != nil else { throw DropSpaceError.unavailable("No connected media source") }
        var target: Double?
        switch command {
        case .seek(let seconds):
            guard snapshot.canSeek, (0...snapshot.duration).contains(seconds) else { throw DropSpaceError.invalid("Seeking unavailable") }
            target = seconds
        case .playPause: guard snapshot.canPlayPause else { throw DropSpaceError.unavailable("Playback control unavailable") }
        case .next: guard snapshot.canSkipNext else { throw DropSpaceError.unavailable("Next track unavailable") }
        case .previous: guard snapshot.canSkipPrevious else { throw DropSpaceError.unavailable("Previous track unavailable") }
        }
        guard controlTask == nil || (heldSeek != nil && target != nil) else {
            throw DropSpaceError.unavailable("A playback command is still completing")
        }
        let prior = controlTask
        controlRevision &+= 1
        let request = controlRevision
        heldSeek = target
        invalidateRead()
        let expected = snapshot, controls = accessible[expected.sourceID]
        let operation = Task {
            // Serialize access to each native adapter while allowing a newer
            // drag or lyric tap to replace a still-queued seek.
            if let prior {
                await withTaskCancellationHandler {
                    _ = try? await prior.value
                } onCancel: { prior.cancel() }
            }
            try Task.checkCancellation()
            guard request == controlRevision else { return }
            guard !suspended, snapshot.trackID == expected.trackID else { throw CancellationError() }
            if let controls { try await controls.command(command, expected: expected) }
            else { try await scripts.command(expected, command) }
            try Task.checkCancellation()
            guard !suspended, snapshot.trackID == expected.trackID else { throw CancellationError() }
            if let target {
                let now = ProcessInfo.processInfo.systemUptime
                let old = request != controlRevision
                playbackClock.acceptSeek(target, uptime: now, superseded: old)
                guard !old else { return }
                var pending = snapshot
                pending.position = target; pending.observedUptime = now; pending.observedAt = Date()
                pending.marqueePosition = target; pending.timelineRevision &+= 1
                snapshot = pending
            }
        }
        controlTask = operation
        defer {
            if request == controlRevision {
                heldSeek = nil; controlTask = nil; poll()
            }
        }
        do {
            try await withTaskCancellationHandler {
                try await operation.value
            } onCancel: { operation.cancel() }
        } catch {
            // A stale reply must not replace the current request's status.
            if request == controlRevision { throw error }
        }
    }
}

private actor MediaScripts {
    static let streamTitleID = "current-stream-title"
    private var observations: [String: NSAppleScript] = [:]

    func permission(_ id: String,ask: Bool) -> OSStatus {
        let descriptor = NSAppleEventDescriptor(bundleIdentifier: id)
        return AEDeterminePermissionToAutomateTarget(descriptor.aeDesc,typeWildCard,typeWildCard,ask)
    }
    func read(_ id: String) throws -> (snapshot: MediaSnapshot, artworkURL: URL?) {
        try Task.checkCancellation()
        let apple = id == "com.apple.Music"
        guard apple || id == "com.spotify.client" else { throw DropSpaceError.invalid("Unknown player") }
        let result = try execute(Self.observationSource(id, apple: apple), cacheID: id)
        guard let state = result.atIndex(1)?.stringValue, state == "playing" || state == "paused" else { return (.init(), nil) }
        var snapshot = MediaSnapshot()
        snapshot.sourceID = id; snapshot.sourceName = apple ? "Apple Music" : "Spotify"
        snapshot.playing = state == "playing"
        snapshot.title = result.atIndex(2)?.stringValue ?? ""; snapshot.artist = result.atIndex(3)?.stringValue ?? ""
        snapshot.album = result.atIndex(4)?.stringValue ?? ""
        snapshot.sourceTrackID = result.atIndex(7)?.stringValue ?? ""; snapshot.albumArtist = result.atIndex(8)?.stringValue ?? ""
        if let duration = result.atIndex(5)?.doubleValue, (0...86400).contains(duration), duration > 0 {
            snapshot.duration = duration
        }
        if let position = result.atIndex(6)?.doubleValue, (0...86400).contains(position),
           snapshot.duration == 0 || position <= snapshot.duration {
            snapshot.position = position
            snapshot.canSeek = snapshot.duration > 0 && !snapshot.title.isEmpty
        } else { snapshot.positionEstimated = !snapshot.title.isEmpty }
        snapshot.canPlayPause = true
        snapshot.canSkip = !snapshot.title.isEmpty && snapshot.sourceTrackID != Self.streamTitleID
        let url = result.atIndex(9)?.stringValue.flatMap { $0.isEmpty ? nil : URL(string: $0) }
        return (snapshot, url)
    }

    /// macOS Music can return -1728 for a non-library track, or omit duration
    /// and persistent ID on a station. Isolate optional properties so that a
    /// missing value cannot discard the current state or unrelated metadata.
    private static func observationSource(_ id: String, apple: Bool) -> String {
        let length = apple ? "duration of current track" : "(duration of current track) / 1000"
        let key = apple ? "persistent ID of current track" : "id of current track"
        let optional = apple ? "set albumPerformer to album artist of current track" : "set coverLink to artwork url of current track"
        let radio = apple ? """
        if trackLabel is "" then
            try
                set streamLabel to current stream title
                if streamLabel is not missing value and streamLabel is not "" then
                    set trackLabel to streamLabel
                    set trackIdentity to "\(Self.streamTitleID)"
                end if
            end try
        end if
        """ : ""
        return """
        if application id "\(id)" is not running then return {"stopped"}
        tell application id "\(id)"
            set playbackState to player state
            if playbackState is playing then
                set playbackLabel to "playing"
            else if playbackState is paused then
                set playbackLabel to "paused"
            else
                return {"stopped"}
            end if
            set {trackLabel, trackPerformer, recordLabel, trackIdentity, albumPerformer, coverLink} to {"", "", "", "", "", ""}
            set {lengthValue, playheadValue} to {-1, -1}
            try
                set trackLabel to name of current track
            end try
            if trackLabel is missing value then set trackLabel to ""
            if trackLabel is not "" then
                try
                    set trackPerformer to artist of current track
                end try
                try
                    set recordLabel to album of current track
                end try
                try
                    set lengthValue to (\(length)) as real
                end try
                try
                    set playheadValue to player position as real
                end try
                try
                    set trackIdentity to \(key)
                end try
                try
                    \(optional)
                end try
            end if
            \(radio)
            if trackPerformer is missing value then set trackPerformer to ""
            if recordLabel is missing value then set recordLabel to ""
            if trackIdentity is missing value then set trackIdentity to ""
            if albumPerformer is missing value then set albumPerformer to ""
            if coverLink is missing value then set coverLink to ""
            return {playbackLabel, trackLabel, trackPerformer, recordLabel, lengthValue, playheadValue, trackIdentity, albumPerformer, coverLink}
        end tell
        """
    }
    func cover(_ snapshot: MediaSnapshot) -> NativeMediaArtwork? {
        guard !Task.isCancelled else { return nil }
        if let bytes = try? execute(Self.coverSource(snapshot), timeout: 1).data, !Task.isCancelled {
            return NativeMediaArtwork.decode(bytes)
        }
        return nil
    }
    private static func coverSource(_ snapshot: MediaSnapshot) -> String {
        // Guard both sides of the optional read so a track transition cannot
        // attach the next recording's cover.
        let check = Self.trackGuard(snapshot)
        return """
        tell application id "com.apple.Music"
            \(check)
            set coverData to raw data of artwork 1 of current track
            \(check)
            return coverData
        end tell
        """
    }
    func command(_ expected: MediaSnapshot, _ command: MediaCommand) throws {
        try Task.checkCancellation()
        let source = try Self.commandSource(expected, command)
        _ = try execute(source)
    }
    private static func commandSource(_ expected: MediaSnapshot, _ command: MediaCommand) throws -> String {
        let id = expected.sourceID
        guard ["com.apple.Music", "com.spotify.client"].contains(id) else { throw DropSpaceError.invalid("Unknown player") }
        let body: String
        switch command {
        case .playPause: body = expected.playing ? "if player state is playing then pause" : "if player state is paused then play"
        case .next: body = "next track"
        case .previous: body = "previous track"
        case .seek(let seconds):
            guard seconds.isFinite, seconds >= 0 else { throw DropSpaceError.invalid("Invalid seek position") }
            let duration = id == "com.apple.Music" ? "duration of current track" : "(duration of current track) / 1000"
            body = "if \(seconds) > (\(duration)) then error \"The track duration changed before seeking\"\nset player position to \(seconds)"
        }
        return "tell application id \"\(id)\"\n\(Self.trackGuard(expected))\n\(body)\nend tell"
    }
    private static func trackGuard(_ expected: MediaSnapshot) -> String {
        func literal(_ value: String) -> String {
            "\"" + value.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") + "\""
        }
        if expected.title.isEmpty { return "if player state is stopped then error \"The player stopped\"" }
        if expected.sourceTrackID == streamTitleID {
            return "if current stream title is not \(literal(expected.title)) then error \"The station changed\""
        }
        var checks = ["name of current track is not \(literal(expected.title))"]
        if !expected.artist.isEmpty { checks.append("artist of current track is not \(literal(expected.artist))") }
        if !expected.album.isEmpty { checks.append("album of current track is not \(literal(expected.album))") }
        if !expected.sourceTrackID.isEmpty {
            let property = expected.sourceID == "com.apple.Music" ? "persistent ID" : "id"
            checks.append("\(property) of current track is not \(literal(expected.sourceTrackID))")
        }
        return checks.map { "if \($0) then error \"The media recording changed before the command\"" }.joined(separator: "\n")
    }
    #if DEBUG && DROPSPACE_WINDOW_REVIEW
    static func reviewSources() throws -> [(String, Int)] {
        var track = MediaSnapshot()
        track.sourceID = "com.apple.Music"
        track.title = "海风来信 \"夏至\""
        track.artist = "南岸"
        track.album = "夏至"
        track.sourceTrackID = "0000000000000001"
        var sources = [(observationSource(track.sourceID, apple: true), 3), (coverSource(track), 1)]
        for command: MediaCommand in [.playPause, .previous, .next, .seek(66.5)] {
            sources.append((try commandSource(track, command), 3))
        }
        track.playing = true
        sources.append((try commandSource(track, .playPause), 3))
        track.sourceTrackID = streamTitleID
        sources.append((try commandSource(track, .playPause), 3))
        return sources
    }
    #endif
    static func timed(_ source: String, _ timeout: Int) -> String {
        "with timeout of \(timeout) seconds\n" + source + "\nend timeout"
    }
    private func execute(_ source: @autoclosure () -> String, timeout: Int = 3, cacheID: String? = nil) throws -> NSAppleEventDescriptor {
        let cached = cacheID.flatMap { observations[$0] }
        guard let script = cached ?? NSAppleScript(source: Self.timed(source(), timeout)) else {
            throw DropSpaceError.invalid("Media command could not compile")
        }
        var error: NSDictionary?
        let output = script.executeAndReturnError(&error)
        if let error {
            if let cacheID { observations[cacheID] = nil }
            throw DropSpaceError.unavailable(error[NSAppleScript.errorMessage] as? String ?? "Media command failed")
        }
        if let cacheID, cached == nil { observations[cacheID] = script }
        return output
    }
}

#if DEBUG && DROPSPACE_WINDOW_REVIEW
extension NativeMediaService {
    /// Compile the actual Music.app scripts without delivering any Apple event.
    public func compileReviewScripts() throws -> Int {
        let sources = try MediaScripts.reviewSources()
        for (index, entry) in sources.enumerated() {
            var failure: NSDictionary?
            guard let script = NSAppleScript(source: MediaScripts.timed(entry.0, entry.1)),
                  script.compileAndReturnError(&failure) else {
                let reason = failure?[NSAppleScript.errorMessage] as? String ?? "No error text"
                throw DropSpaceError.invalid("Music.app script \(index + 1) failed to compile. \(reason)")
            }
        }
        return sources.count
    }

    /// Compiled only into the isolated window-review build. Keep the service
    /// suspended so the fixture can never issue playback or artwork requests.
    public func showReviewTrack() {
        suspend()
        var track = MediaSnapshot()
        track.sourceID = "com.dropspace.local-preview"
        track.sourceName = "DropSpace"
        track.title = "海风来信"
        track.artist = "南岸"
        track.album = "夏至"
        track.position = 66
        track.duration = 228
        track.playing = true
        track.canSeek = true
        track.canPlayPause = true
        track.canSkip = true
        if let cover = NativeMediaArtwork.reviewCover() {
            track.artwork = cover.data
            coverImage = NSImage(data: cover.data)
            artworkPalette = cover.palette
        }
        snapshot = track
    }
}
#endif
