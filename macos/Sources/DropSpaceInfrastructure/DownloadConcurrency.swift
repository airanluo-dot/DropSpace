import Foundation

/// Transfer-local targets govern shared lease admission, including workers
/// resuming after a server retry. Time is monotonic, in milliseconds.
struct DownloadConcurrency {
    let length: Int64
    let userFile: Bool
    private(set) var target = 0
    private var automatic = false
    private var sampleTime = 0
    private var sampleBytes: Int64 = 0
    private var holdUntil = 0
    private var startupTime = 0
    private var baselineRate = 0.0
    private var baselineWorkers = 0
    private var recovering = false

    init(length: Int64, userFile: Bool) { self.length = length; self.userFile = userFile }

    mutating func update(time: Int, bytes: Int64, canGrow: Bool, workers: Int,
                         capacity: DownloadPermitPool.Capacity, transfers: Int,
                         bandwidth: (rate: Int64, throttled: Bool), retries: Int, busyWait: Int) -> Int {
        var limit = capacity.automatic ? max(1, capacity.limit / max(1, transfers)) : capacity.limit
        if capacity.automatic && target >= limit && time >= 250 { limit = max(limit, capacity.current + capacity.free) }
        let start = bandwidth.rate == 0 ? 32 : min(32, max(1, Int(bandwidth.rate / (256 * 1024))))
        let manualStart = userFile ? 16 : 4
        if target == 0 || automatic != capacity.automatic {
            automatic = capacity.automatic; recovering = false; startupTime = 0
            reset(min(limit, automatic ? start : manualStart), time: time, bytes: bytes)
        } else if !automatic {
            target = min(limit, bandwidth.throttled ? target : (canGrow ? target * 2 : max(target, manualStart)))
        } else if retries > 0 {
            let group = min(target, workers)
            recovering = recovering || busyWait > 0
            let admitted = recovering ? group - retries : min(group / 2, group - retries)
            reset(max(1, min(limit, admitted)), time: time, bytes: bytes, hold: max(1000, busyWait))
        } else if bandwidth.throttled || limit < target {
            reset(min(target, limit, bandwidth.throttled ? start : limit), time: time, bytes: bytes, hold: bandwidth.throttled ? 250 : 0)
        } else if canGrow && workers <= target && time >= holdUntil && time - sampleTime >= 40 {
            if recovering {
                recovering = false
                reset(min(limit, target + 1), time: time, bytes: bytes, hold: 500)
                return target
            }
            let duration = time - sampleTime
            let rate = Double(bytes - sampleBytes) / Double(duration)
            if startupTime == 0 { startupTime = duration }
            guard Double(length - bytes) > rate * Double(startupTime) else { return target }
            if baselineWorkers > 0 && rate <= baselineRate {
                if duration >= 250 { reset(baselineWorkers, time: time, bytes: bytes, hold: 500) }
            } else if target < limit {
                baselineWorkers = target; baselineRate = rate; sampleBytes = bytes; sampleTime = time
                target = min(limit, target * 2)
            }
        }
        return target
    }

    private mutating func reset(_ count: Int, time: Int, bytes: Int64, hold: Int = 0) {
        target = count; baselineWorkers = 0; sampleTime = time; sampleBytes = bytes; holdUntil = time + hold
    }
}
