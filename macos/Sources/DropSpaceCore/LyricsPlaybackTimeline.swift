import Foundation

/// A compiled, immutable list of cue changes. Translation-only copies share it.
/// A gap retains the previous anchor, and the next voice can be a returning lead.
struct LyricsPlaybackTimeline: Equatable, Sendable {
    struct Cue: Equatable, Sendable {
        let start: Double
        let active: Int?
        let anchor: Int?
        var next: Int?
    }
    private let cues: [Cue]

    init(_ lines: [LyricLine]) {
        let hasBacking = lines.contains { $0.isBackground == true }
        var sequential = [Cue]()
        var previous: Int?
        for (index, line) in lines.enumerated() where !line.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            if line.end <= line.start {
                cues = Self.overlapping(lines, voices: hasBacking); return
            }
            if let previous {
                let prior = lines[previous]
                if line.start <= prior.start || line.end < prior.end || hasBacking && line.start < prior.end {
                    cues = Self.overlapping(lines, voices: hasBacking); return
                }
                sequential.append(Cue(start: prior.start, active: previous, anchor: previous, next: index))
                if prior.end < line.start { sequential.append(Cue(start: prior.end, active: nil, anchor: previous, next: index)) }
            }
            previous = index
        }
        if let previous {
            sequential.append(Cue(start: lines[previous].start, active: previous, anchor: previous))
            sequential.append(Cue(start: lines[previous].end, active: nil, anchor: previous))
        }
        cues = sequential
    }

    private struct Edge {
        let time: Double
        let index: Int
        let begins: Bool
        let singing: Bool
    }
    private static func overlapping(_ lines: [LyricLine], voices: Bool) -> [Cue] {
        var edges = [Edge]()
        func interval(_ start: Double, _ end: Double, _ index: Int, singing: Bool) {
            edges.append(Edge(time: start, index: index, begins: true, singing: singing))
            if end > start { edges.append(Edge(time: end, index: index, begins: false, singing: singing)) }
        }
        for (index, line) in lines.enumerated() where !line.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            interval(line.start, line.end, index, singing: false)
            guard voices else { continue }
            if line.words.isEmpty { interval(line.start, line.end, index, singing: true); continue }
            var start = 0.0, end = 0.0
            for word in line.words {
                let a = max(word.start, line.start), b = min(word.end, line.end)
                if b <= a { continue }
                if end > start {
                    if a <= end && b >= start { start = min(a, start); end = max(b, end); continue }
                    interval(start, end, index, singing: true)
                }
                start = a; end = b
            }
            if end > start { interval(start, end, index, singing: true) }
        }
        edges.sort { $0.time < $1.time }
        var active: Int?, anchor: Int?, cursor = 0, result = [Cue]()
        var lead = IndexSet(), background = IndexSet(), singingLead = IndexSet(), singingBackground = IndexSet()
        var counts = Array(repeating: 0, count: voices ? lines.count : 0)
        func update(_ set: inout IndexSet, _ index: Int, _ enabled: Bool) {
            if enabled { set.insert(index) } else { set.remove(index) }
        }
        while cursor < edges.count {
            let time = edges[cursor].time
            repeat {
                let edge = edges[cursor], index = edge.index
                let backing = lines[index].isBackground == true
                if edge.singing {
                    counts[index] += edge.begins ? 1 : -1
                    if backing { update(&singingBackground, index, counts[index] > 0) }
                    else { update(&singingLead, index, counts[index] > 0) }
                } else if backing { update(&background, index, edge.begins) }
                else { update(&lead, index, edge.begins) }
                cursor += 1
            } while cursor < edges.count && edges[cursor].time == time
            let voice = singingLead.last ?? singingBackground.last ?? lead.last ?? background.last
            guard active != voice else { continue }
            active = voice; anchor = voice ?? anchor
            result.append(Cue(start: time, active: voice, anchor: anchor))
        }
        var next: Int?
        for index in result.indices.reversed() {
            result[index].next = next
            if let current = result[index].active { next = current }
        }
        return result
    }

    func at(_ position: Double) -> Cue {
        var low = 0, high = cues.count
        while low < high {
            let mid = low + (high - low) / 2
            if cues[mid].start <= position { low = mid + 1 } else { high = mid }
        }
        if low > 0 { return cues[low - 1] }
        return Cue(start: 0, active: nil, anchor: cues.first?.active, next: cues.first?.next)
    }
}
