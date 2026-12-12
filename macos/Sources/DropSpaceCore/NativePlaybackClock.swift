import Foundation

/// Adapts fractional, polled public player observations to a monotonic display
/// anchor. Fractional macOS timestamps use a subsecond anti-rewind window.
/// Explicit seeks and backward source observations win.
public struct NativePlaybackClock: Sendable {
    private var raw: MediaSnapshot?
    private var presented: MediaSnapshot?
    private var explicitSeek = false
    private struct Seek: Sendable {
        let track: String
        let previous: Double
        let target: Double
        let acceptedAt: Double
        var position: Double
        var sampledAt: Double
        var playing: Bool
    }
    private var seek: Seek?
    private var superseded: [Seek] = []
    private static let observationWindow = 8.0
    private var revision: UInt64 = 0
    public init() {}
    public mutating func reset() {
        raw = nil; presented = nil; explicitSeek = false; seek = nil; superseded.removeAll()
    }
    /// A player may acknowledge the command before publishing a new playhead.
    /// An unchanged observation cannot snap the UI back to its pre-seek position.
    public mutating func acceptSeek(_ seconds: Double, uptime: Double = ProcessInfo.processInfo.systemUptime,
                                    superseded wasSuperseded: Bool = false) {
        guard let raw, raw.canSeek, (0...raw.duration).contains(seconds) else { return }
        superseded.removeAll { uptime - $0.acceptedAt > Self.observationWindow }
        let accepted = Seek(track: raw.trackID, previous: raw.position, target: seconds, acceptedAt: uptime,
                            position: seconds, sampledAt: uptime, playing: raw.playing)
        if wasSuperseded { superseded.append(accepted); return }
        if let seek { superseded.append(seek) }
        explicitSeek = true
        seek = accepted
    }
    public mutating func observe(_ value: MediaSnapshot) -> MediaSnapshot {
        var incoming = value
        let wasPending = seek != nil
        if var pending = seek {
            let elapsed = incoming.observedUptime - pending.sampledAt
            func near(_ prior: Seek) -> Bool {
                let age = incoming.observedUptime - prior.acceptedAt
                let delta = incoming.position - prior.target
                return age <= Self.observationWindow && delta >= -1 && delta <= 1 + (incoming.playing ? age : 0)
            }
            let unchanged = incoming.position == pending.previous && incoming.position != pending.target
            let oldReply = !near(pending) && superseded.contains(where: near)
            if incoming.trackID == pending.track, incoming.canSeek, unchanged || oldReply {
                if pending.playing && (0...5).contains(elapsed) { pending.position += elapsed }
                pending.sampledAt = incoming.observedUptime; pending.playing = incoming.playing
                incoming.position = min(incoming.duration, pending.position)
                if incoming.observedUptime - pending.acceptedAt >= Self.observationWindow {
                    incoming.positionEstimated = true; incoming.canSeek = false
                }
                seek = pending
            } else { seek = nil; superseded.removeAll() }
        }
        if incoming.positionEstimated, seek == nil, let presented, presented.trackID == incoming.trackID {
            // While the player supplies metadata but no timeline, continue from
            // the last observed position. Never jump across a lock/sleep gap.
            let elapsed = incoming.observedUptime - presented.observedUptime
            incoming.position = presented.position
            if presented.playing, (0...5).contains(elapsed) { incoming.position += elapsed }
            if incoming.duration > 0 { incoming.position = min(incoming.position, incoming.duration) }
        }
        var result = incoming
        // Music can report a pause position slightly before even its last raw
        // playing sample. Keep that authoritative lyric time, but do not restart
        // decorative scrolling for a bounded playing -> paused correction.
        let pauseCorrection = !wasPending && raw?.trackID == incoming.trackID &&
            raw?.playing == true && !incoming.playing && raw?.canSeek == true && incoming.canSeek &&
            raw.map({ incoming.position >= $0.position - 1 &&
                incoming.position <= $0.interpolatedPosition(uptime: incoming.observedUptime) + 1 }) == true
        if explicitSeek || raw?.trackID != incoming.trackID ||
            !wasPending && !pauseCorrection && (raw.map({ incoming.position < $0.position }) == true ||
            presented.map({ abs(incoming.position - $0.interpolatedPosition(uptime: incoming.observedUptime)) >= 1 && incoming.position != raw?.position }) == true) {
            revision &+= 1
        }
        result.timelineRevision = revision
        result.marqueePosition = incoming.position
        if !wasPending, let raw, let presented, raw.trackID == incoming.trackID,
           incoming.position >= raw.position || pauseCorrection, raw.canSeek, incoming.canSeek,
           pauseCorrection || abs(incoming.position - presented.interpolatedPosition(uptime: incoming.observedUptime)) < 1 {
            // Public polling notices an external pause after the actual pause.
            // Correct lyric/seek time below, but freeze decorative motion where
            // it was displayed instead of treating that correction as a seek.
            result.marqueePosition = presented.interpolatedMarqueePosition(uptime: incoming.observedUptime)
        }
        if !wasPending, let raw, let presented,
           raw.trackID == incoming.trackID, raw.playing, incoming.playing,
           raw.canSeek, incoming.canSeek, incoming.position >= raw.position {
            let interpolated = presented.interpolatedPosition(uptime: incoming.observedUptime)
            if incoming.position == raw.position {
                result.position = presented.position
                result.observedUptime = presented.observedUptime
                result.observedAt = presented.observedAt
                result.marqueePosition = presented.marqueePosition
            } else if interpolated > incoming.position, interpolated - incoming.position < 1 {
                result.position = interpolated
            }
        }
        #if DEBUG
        if ProcessInfo.processInfo.environment["DROPSPACE_VALIDATION_LYRICS_TRACE"] == "1",
           raw?.playing != incoming.playing || presented?.timelineRevision != revision {
            NSLog("DropSpaceLyrics clock raw=%.3f priorRaw=%.3f priorInterpolated=%.3f playing=%d pauseCorrection=%d explicitSeek=%d revision=%llu",
                incoming.position, raw?.position ?? -1, presented?.interpolatedPosition(uptime: incoming.observedUptime) ?? -1,
                incoming.playing ? 1 : 0, pauseCorrection ? 1 : 0, explicitSeek ? 1 : 0, revision)
        }
        #endif
        explicitSeek = false; raw = value; presented = result
        return result
    }
}
