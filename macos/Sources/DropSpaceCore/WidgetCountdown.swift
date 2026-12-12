import Foundation

/// A session timer is independent of the view, the wall clock and the other timer.
/// ContinuousClock also advances while the Mac sleeps.
public struct WidgetCountdown: Sendable {
    public static let minutePresets = [1, 5, 10, 15, 25, 45, 60]
    public private(set) var duration: Int
    public private(set) var deadline: ContinuousClock.Instant?
    private var paused: Duration

    public init(seconds: Int) {
        duration = seconds
        paused = .seconds(seconds)
    }
    private func remaining(at now: ContinuousClock.Instant) -> Duration {
        deadline.map { max(.zero, now.duration(to: $0)) } ?? paused
    }
    public func remainingSeconds(at now: ContinuousClock.Instant = .now) -> Int {
        let parts = remaining(at: now).components
        return Int(parts.seconds) + (parts.attoseconds > 0 ? 1 : 0)
    }
    public mutating func toggle(at now: ContinuousClock.Instant = .now) {
        let time = remaining(at: now)
        if deadline != nil && time > .zero {
            paused = time
            deadline = nil
        } else {
            deadline = now.advanced(by: time > .zero ? time : .seconds(duration))
        }
    }
    public mutating func complete() {
        paused = .zero
        deadline = nil
    }
    public mutating func reset() { self = WidgetCountdown(seconds: duration) }
}
