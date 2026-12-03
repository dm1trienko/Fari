import Foundation

/// Assigns words only when most of the word falls within a single, uncontested voice.
struct SpeakerTimeline: Sendable {
    private struct Edge {
        let time: Double
        let speaker: Int
        let delta: Int
    }
    private struct Slice: Sendable {
        let start: Double
        let end: Double
        let speaker: Int?
    }
    private var slices: [Slice] = []

    init(turns: [SpeakerTurn]) {
        var edges = [Edge]()
        for turn in turns where turn.start.isFinite && turn.end.isFinite && turn.end > turn.start && turn.speaker > 0 {
            edges.append(Edge(time: turn.start, speaker: turn.speaker, delta: 1))
            edges.append(Edge(time: turn.end, speaker: turn.speaker, delta: -1))
        }
        edges.sort { $0.time < $1.time }
        var active = [Int: Int]()
        var previous = 0.0
        for edge in edges {
            if edge.time > previous && !active.isEmpty {
                slices.append(Slice(start: previous, end: edge.time, speaker: active.count == 1 ? active.keys.first : nil))
            }
            active[edge.speaker, default: 0] += edge.delta
            if active[edge.speaker] == 0 { active.removeValue(forKey: edge.speaker) }
            previous = edge.time
        }
    }

    func speaker(at start: TimeInterval, end: TimeInterval) -> Int? {
        guard start.isFinite, end.isFinite, end > start else { return nil }
        var lo = 0, hi = slices.count
        while lo < hi {
            let mid = lo + (hi - lo) / 2
            if slices[mid].end <= start { lo = mid + 1 } else { hi = mid }
        }
        var coverage = [Int: Double]()
        let duration = end - start
        while lo < slices.count, slices[lo].start < end {
            let s = slices[lo]
            if let voice = s.speaker {
                coverage[voice, default: 0] += min(s.end, end) - max(s.start, start)
            }
            lo += 1
        }
        guard let winner = coverage.max(by: { $0.value < $1.value }), winner.value >= 0.7 * duration else { return nil }
        return winner.key
    }
}
