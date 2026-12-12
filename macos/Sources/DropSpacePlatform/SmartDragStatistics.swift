import Foundation

/// Aggregate counts and a bounded duration sample. No coordinates, source names,
/// paths, drag payloads, pasteboard formats or credentials are retained.
struct SmartDragStatistics {
    var verified = 0
    var rejected = 0
    var timeouts = 0
    var accepted = 0
    private var slow = 0, medium = 0, fast = 0, extreme = 0
    private var cursor = 0
    private var samples = [Double]()

    mutating func observe(velocity: Double) {
        if velocity < 500 { slow += 1 }
        else if velocity < 1_500 { medium += 1 }
        else if velocity < 3_000 { fast += 1 }
        else { extreme += 1 }
    }
    mutating func probe(milliseconds: Double) {
        if samples.count < 4096 { samples.append(milliseconds) }
        else { samples[cursor] = milliseconds }
        cursor = (cursor + 1) % 4096
    }
    func report(mode: String, local: Bool, global: Bool) -> String {
        let sorted = samples.sorted()
        func percentile(_ fraction: Double) -> String {
            let index = Int(ceil(fraction * Double(sorted.count))) - 1
            return String(format: "%.1f", index < 0 ? 0 : sorted[index])
        }
        return """
        DropSpace Smart Drag compatibility report (path-free)
        observer: AppKit mode=\(mode) local=\(local) global=\(global)
        candidates: generic=\(verified + rejected + timeouts) verified=\(verified) rejected=\(rejected) timeout=\(timeouts)
        probe-ms: p50=\(percentile(0.50)) p90=\(percentile(0.90)) p95=\(percentile(0.95)) p99=\(percentile(0.99))
        velocity-buckets (pt/s): slow=\(slow) medium=\(medium) fast=\(fast) extreme=\(extreme)
        false-reveal-proxy: \(rejected + timeouts)
        drops-accepted: \(accepted)
        """
    }
}
