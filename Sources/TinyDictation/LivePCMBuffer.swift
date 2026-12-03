import Foundation

/// Keeps the actual start of an utterance in memory until its recognizer can consume it.
/// Sinks enqueue work and must not call back into this buffer synchronously.
final class LivePCMBuffer: @unchecked Sendable {
    private enum State { case open, atLimit, released, closed }
    private struct Sink {
        let push: ([Float]) -> Void
        let finish: () -> Void
    }

    private let lock = NSLock()
    private let maximumSamples: Int
    private let onLimit: () -> Void
    private var state = State.open
    private var samples: [Float] = []
    private var sink: Sink?
    private var receivedAudio = false

    init(maximumSamples: Int = 960_000, onLimit: @escaping () -> Void = {}) {
        precondition(maximumSamples > 0)
        self.maximumSamples = maximumSamples
        self.onLimit = onLimit
    }

    var reachedLimit: Bool { lock.withLock { state == .atLimit } }

    func append(_ pcm: [Float]) {
        guard !pcm.isEmpty else { return }
        let reachedLimit = lock.withLock {
            guard state == .open else { return false }
            receivedAudio = true
            if let sink {
                sink.push(pcm)
                return false
            }
            let remaining = maximumSamples - samples.count
            samples.append(contentsOf: pcm.prefix(remaining))
            guard pcm.count > remaining else { return false }
            state = .atLimit
            return true
        }
        if reachedLimit { onLimit() }
    }

    func attach(push: @escaping ([Float]) -> Void, finish: @escaping () -> Void) {
        lock.withLock {
            guard state != .closed, sink == nil else { return }
            // Replay in order, and keep each inference submission small even after a long model load.
            for start in stride(from: 0, to: samples.count, by: 8_000) {
                push(Array(samples[start..<min(start + 8_000, samples.count)]))
            }
            samples = []
            if state == .released {
                state = .closed
                finish()
            } else {
                sink = Sink(push: push, finish: finish)
            }
        }
    }

    /// Marks the cutoff without discarding buffered speech when the key is released before readiness.
    @discardableResult
    func finish() -> Bool {
        lock.withLock {
            guard state == .open || state == .atLimit else { return receivedAudio }
            if !receivedAudio {
                state = .closed
                sink = nil
            } else if let sink {
                state = .closed
                self.sink = nil
                sink.finish()
            } else {
                state = .released
            }
            return receivedAudio
        }
    }

    func cancel() {
        lock.withLock {
            state = .closed
            receivedAudio = false
            samples = []
            sink = nil
        }
    }
}
