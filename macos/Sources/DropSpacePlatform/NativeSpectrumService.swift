import AppKit
import Observation
import DropSpaceCore

@MainActor @Observable public final class NativeSpectrumService {
    public enum State: Sendable { case stopped, sourceUnconfirmed, starting, capturing, waiting, failed }
    public private(set) var state: State = .stopped
    @ObservationIgnored public private(set) var frame = SpectrumFrame()
    public private(set) var barLevels = [Double](repeating: 0, count: 6)
    // The mesh samples on its own display schedule. Analysis at 60 Hz must
    // not invalidate a paused, occluded or 30 Hz playback background.
    @ObservationIgnored public private(set) var backgroundEnergy = 0.0
    public private(set) var failure: String?
    public private(set) var droppedSamples: UInt64 = 0
    public private(set) var presentationTrack: String?
    public private(set) var trackIdentity = ""
    public var onPresentationChange: (() -> Void)?
    @ObservationIgnored private let capture = ProcessAudioTap()
    @ObservationIgnored private var task: Task<Void, Never>?
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var target: AudioProcessIdentity?
    @ObservationIgnored private var media = MediaSnapshot()
    @ObservationIgnored private var settings = AppSettings()
    @ObservationIgnored private var closed = false
    @ObservationIgnored private var suspended = false
    @ObservationIgnored private var visibleOwners = Set<UUID>()
    @ObservationIgnored private var glowOwners = Set<UUID>()
    @ObservationIgnored private var sleeping = false
    @ObservationIgnored private var displayAsleep = false
    @ObservationIgnored private var sessionInactive = false
    private var pausedBySystem: Bool { sleeping || displayAsleep || sessionInactive }
    @ObservationIgnored private var musicWindowActive = false
    @ObservationIgnored private var motion = CapsuleSpectrumMotion()
    @ObservationIgnored private var response = LyricsGlowAudioResponse()
    @ObservationIgnored private var previousTick = ContinuousClock.now
    @ObservationIgnored private var settling: Task<Void, Never>?
    @ObservationIgnored private var reducedMotion = false
    @ObservationIgnored private var sleepObservers: [NSObjectProtocol] = []
    public init() {
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.didWakeNotification,
                     NSWorkspace.screensDidSleepNotification, NSWorkspace.screensDidWakeNotification,
                     NSWorkspace.sessionDidResignActiveNotification, NSWorkspace.sessionDidBecomeActiveNotification] {
            sleepObservers.append(NSWorkspace.shared.notificationCenter.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated {
                    guard let self, !self.closed else { return }
                    switch name {
                    case NSWorkspace.willSleepNotification: self.sleeping = true
                    case NSWorkspace.didWakeNotification: self.sleeping = false
                    case NSWorkspace.screensDidSleepNotification: self.displayAsleep = true
                    case NSWorkspace.screensDidWakeNotification: self.displayAsleep = false
                    case NSWorkspace.sessionDidResignActiveNotification: self.sessionInactive = true
                    case NSWorkspace.sessionDidBecomeActiveNotification: self.sessionInactive = false
                    default: break
                    }
                    self.configure(snapshot: self.media, settings: self.settings)
                }
            })
        }
    }
    public var hasPresentation: Bool {
        presentationTrack == media.trackID && media.hasSession
    }
    #if DEBUG && DROPSPACE_WINDOW_REVIEW
    /// The review process has no process tap. Use the same presentation path
    /// with a frame analyzed from the repository's local audio sample.
    public func showReviewSpectrum(_ sample: SpectrumFrame) {
        guard media.sourceID == "com.dropspace.local-preview" else { return }
        trackIdentity = media.trackID
        present(sample)
        presentationTrack = trackIdentity
        onPresentationChange?()
    }
    #endif
    public func configure(snapshot: MediaSnapshot, settings: AppSettings) {
        guard !closed else { return }
        self.media = snapshot; self.settings = settings
        guard !suspended else { return }
        reducedMotion = settings.overlayMotion == .reduced ||
            settings.overlayMotion == .system && NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        #if DEBUG && DROPSPACE_WINDOW_REVIEW
        if snapshot.sourceID == "com.dropspace.local-preview" {
            if target != nil { target = nil; replace(with: nil, idle: .stopped) }
            return
        }
        #endif
        let wanted = !pausedBySystem && !snapshot.isBroadcastOnly && settings.islandActivity.enableMediaActivity &&
            (settings.islandActivity.showSpectrum && !visibleOwners.isEmpty || !glowOwners.isEmpty || musicWindowActive)
        let identity = wanted && snapshot.playing && snapshot.hasSession ? Self.identity(snapshot.sourceID) : nil
        let changedTrack = trackIdentity != snapshot.trackID
        if changedTrack {
            trackIdentity = snapshot.trackID; presentationTrack = nil
            resetPresentation()
            onPresentationChange?()
        }
        let desiredState: State = wanted && snapshot.playing && identity == nil ? .sourceUnconfirmed : .stopped
        guard target != identity || (identity == nil && state != desiredState) else { return }
        target = identity
        replace(with: identity, idle: desiredState)
    }
    public func setPresentation(_ owner: UUID, visible: Bool) {
        let changed = visible ? visibleOwners.insert(owner).inserted : visibleOwners.remove(owner) != nil
        if changed {
            #if DEBUG
            if ProcessInfo.processInfo.environment["DROPSPACE_VALIDATION_SPECTRUM_TRACE"] == "1" { FileHandle.standardError.write(Data(("Spectrum presentation owners=\(visibleOwners.count)\n").utf8)) }
            #endif
            configure(snapshot: media, settings: settings)
        }
    }
    /// The music background consumes the same process tap when its meter is hidden.
    public func setMusicWindow(active: Bool) {
        guard active != musicWindowActive else { return }
        musicWindowActive = active
        if !active { response.reset(); backgroundEnergy = 0 }
        configure(snapshot: media, settings: settings)
    }

    /// Exterior glow remains audio-driven even when the spectrum meter is hidden.
    public func setGlow(_ owner: UUID, eligible: Bool) {
        let changed = eligible ? glowOwners.insert(owner).inserted : glowOwners.remove(owner) != nil
        if changed { configure(snapshot: media, settings: settings) }
    }
    public func retry() {
        guard !closed, !suspended, !media.isBroadcastOnly else { return }
        let wanted = settings.islandActivity.showSpectrum && !visibleOwners.isEmpty || !glowOwners.isEmpty || musicWindowActive
        let identity = !pausedBySystem && settings.islandActivity.enableMediaActivity && wanted && media.playing ? Self.identity(media.sourceID) : nil
        target = identity
        replace(with: identity, idle: identity == nil && media.playing ? .sourceUnconfirmed : .stopped)
    }
    private func replace(with source: AudioProcessIdentity?, idle: State) {
        generation += 1; let run = generation
        let previous = task; previous?.cancel()
        settlePresentation(); droppedSamples = 0; failure = nil; state = source == nil ? idle : .starting
        task = Task { [weak self] in
            await previous?.value
            guard let self, generation == run, !Task.isCancelled else { return }
            guard let source else {
                // Join cancellation and retry any retained HAL handle. An old
                // generation cannot report cleanup failures as the new state.
                do { try await capture.stop() }
                catch { if generation == run { state = .failed; failure = Self.describe(error) } }
                return
            }
            do {
                while !Task.isCancelled && generation == run {
                    guard Self.identity(source.bundleID) == source else { state = .sourceUnconfirmed; break }
                    state = .starting
                    do { try await capture.start(source) }
                    catch ProcessAudioError.sourceUnavailable {
                        state = .waiting
                        try await Task.sleep(for: .seconds(5))
                        continue
                    }
                    guard generation == run, !Task.isCancelled else { break }
                    let started = ContinuousClock.now
                    var lastIdentityCheck = started
                    while !Task.isCancelled && generation == run {
                        // Recheck launch identity as well as PID, avoiding PID reuse.
                        if Self.seconds(lastIdentityCheck.duration(to: .now)) >= 1 {
                            guard Self.identity(source.bundleID) == source else { throw ProcessAudioError.sourceUnavailable }
                            lastIdentityCheck = .now
                            // Electron and CEF players can replace the audio helper
                            // without relaunching their main process.
                            guard await capture.matchesCurrentProcesses(source) else { break }
                        }
                        let reading = try await capture.read()
                        guard generation == run, !Task.isCancelled else { break }
                        // A new PCM sequence number alone does not change the
                        // visible spectrum. Preserve native analysis revisions
                        // in the capture owner without invalidating SwiftUI for
                        // every identical silent frame.
                        present(reading.frame)
                        if droppedSamples != reading.droppedSamples { droppedSamples = reading.droppedSamples }
                        if reading.frame.revision > 0, reading.sampleAge < 0.6 {
                            if presentationTrack != trackIdentity { presentationTrack = trackIdentity; onPresentationChange?() }
                            if state != .capturing { state = .capturing }
                        }
                        else if state != .waiting { state = .waiting }
                        let elapsed = Self.seconds(started.duration(to: .now))
                        if SpectrumFreshness.shouldRecover(wanted: true, mode: frame.mode, sampleAge: reading.sampleAge, sinceAttempt: elapsed) { break }
                        let liveMeter = self.settings.islandActivity.showSpectrum && !visibleOwners.isEmpty
                        try await Task.sleep(for: .milliseconds(liveMeter ? 16 : 33))
                    }
                    try await capture.stop()
                    guard generation == run, !Task.isCancelled else { break }
                    settlePresentation()
                }
            } catch is CancellationError {
                // Cleanup below is joined by the replacement or shutdown task.
            } catch {
                if generation == run { state = .failed; failure = Self.describe(error); settlePresentation(unavailable: true) }
            }
            do { try await capture.stop() }
            catch { if generation == run { state = .failed; failure = Self.describe(error) } }
        }
    }
    private func present(_ latest: SpectrumFrame) {
        settling?.cancel(); settling = nil
        let now = ContinuousClock.now
        let step = Self.seconds(previousTick.duration(to: now)); previousTick = now
        if frame.mode != latest.mode || frame.bands != latest.bands || frame.responseBands != latest.responseBands {
            frame = latest
        }
        if settings.islandActivity.showSpectrum, !visibleOwners.isEmpty {
            motion.advance(latest.bands, playing: media.playing, reducedMotion: reducedMotion, elapsed: step)
            if motion.positions != barLevels { barLevels = motion.positions }
        }
        if musicWindowActive {
            response.advance(energy: latest.responseBands.max() ?? 0, bands: latest.responseBands, seconds: step)
            if backgroundEnergy != response.energy { backgroundEnergy = response.energy }
        }
    }

    private func resetPresentation() {
        settling?.cancel(); settling = nil
        motion = .init(); barLevels = motion.positions
        response.reset(); backgroundEnergy = 0
        frame = .init(); previousTick = .now
    }

    /// The last real six-bar presentation remains in its slot across an audio
    /// interruption or pause. Only the bar heights settle, never the track ID.
    private func settlePresentation(unavailable: Bool = false) {
        settling?.cancel(); settling = nil
        response.reset(); backgroundEnergy = 0
        frame = .init(mode: unavailable ? .unavailable : .stopped)
        if visibleOwners.isEmpty || pausedBySystem || !settings.islandActivity.showSpectrum {
            motion = .init()
            if barLevels != motion.positions { barLevels = motion.positions }
            return
        }
        guard !barLevels.allSatisfy({ $0 == 0 }) else { return }
        settling = Task { [weak self] in
            while let self, !Task.isCancelled {
                let immediate = reducedMotion || visibleOwners.isEmpty || pausedBySystem
                motion.advance(frame.bands, playing: false, reducedMotion: immediate, elapsed: 1.0 / 60)
                barLevels = motion.positions
                if !motion.isMoving { return }
                do { try await Task.sleep(for: .milliseconds(16)) } catch { return }
            }
        }
    }

    public func suspendForReconnect() async throws {
        suspended = true; generation += 1; task?.cancel(); resetPresentation()
        await task?.value; task = nil
        try await capture.stop()
        target = nil; frame = .init(); state = .stopped; presentationTrack = nil; droppedSamples = 0
        onPresentationChange?()
    }
    public func resumeAfterReconnect(snapshot: MediaSnapshot, settings: AppSettings) {
        suspended = false; configure(snapshot: snapshot, settings: settings)
    }
    public func shutdown() async -> Bool {
        closed = true; generation += 1; task?.cancel(); resetPresentation()
        sleepObservers.forEach(NSWorkspace.shared.notificationCenter.removeObserver); sleepObservers = []
        await task?.value; task = nil; frame = .init(); state = .stopped; target = nil
        do { try await capture.stop(); return true }
        catch { state = .failed; failure = Self.describe(error); return false }
    }
    private static func identity(_ bundle: String) -> AudioProcessIdentity? {
        guard NativeMediaService.players[bundle] != nil else { return nil }
        let matches = NSRunningApplication.runningApplications(withBundleIdentifier: bundle).filter { !$0.isTerminated }
        guard matches.count == 1, let app = matches.first, let date = app.launchDate else { return nil }
        return .init(pid: app.processIdentifier, bundleID: bundle, launchedAt: date, bundlePath: app.bundleURL?.path)
    }
    private static func seconds(_ value: Duration) -> Double {
        Double(value.components.seconds) + Double(value.components.attoseconds) / 1e18
    }
    private static func describe(_ error: any Error) -> String {
        switch error {
        case ProcessAudioError.sourceUnavailable: "source-unavailable"
        case ProcessAudioError.unsupportedFormat: "unsupported-format"
        case ProcessAudioError.system(let operation, let code): "\(operation) (\(code))"
        default: error.localizedDescription
        }
    }
}
