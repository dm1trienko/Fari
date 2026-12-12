#!/bin/bash
# Synthetic inputs only. No microphone permission, audio engine or system tap.
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-live-audio.XXXXXX")
cleanup() {
    for file in "$scratch/Probe.swift" "$scratch/probe"; do
        if [[ -f $file ]]; then /bin/unlink "$file"; fi
    done
    /bin/rmdir "$scratch"
}
trap cleanup EXIT

cd "$project/Sources/TinyDictation"
/bin/cat AudioCapture.swift LiveAudioRouting.swift > "$scratch/Probe.swift"
/bin/cat >> "$scratch/Probe.swift" <<'SWIFT'

private enum ProbeError: Error { case unavailable }

@MainActor private final class InputProbe {
    var samples: LiveAudioRouting.Samples?
    var lost: (() -> Void)?
    var stopped = false
    var started: CheckedContinuation<Void, Error>?

    func endpoint() -> LiveAudioRouting.Endpoint {
        .init(start: { consume, unavailable in
            self.samples = consume
            self.lost = unavailable
            try await withCheckedThrowingContinuation { self.started = $0 }
        }, stop: {
            self.stopped = true
            self.send(-1)
        }, microphoneID: { "probe" }, setGain: { _ in })
    }

    func send(_ sample: Float) { samples?([sample], sample) }
    func open() { started?.resume(); started = nil }
}

@main private struct LiveAudioChecks {
    @MainActor static func waitFor(_ condition: () -> Bool) async throws {
        for _ in 0..<1000 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(1))
        }
        fatalError("Timed out")
    }

    static func checkSamples() {
        let format = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 16_000,
                                   channels: 1, interleaved: false)!
        let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 512)!
        buffer.frameLength = 512
        buffer.floatChannelData![0].update(repeating: 0.25, count: 512)
        var received: [Float] = []
        let mic = MicrophoneSamples(signal: MicrophoneSignal()) { pcm, _ in received += pcm }
        mic.receive(buffer)
        precondition(received.isEmpty && mic.lastDelivery == nil, "Unverified audio escaped")
        mic.activate()
        precondition(received == Array(repeating: 0.25, count: 512) && mic.lastDelivery != nil)
        mic.cancel()
        mic.receive(buffer)
        precondition(received.count == 512, "Audio arrived after stop")
    }

    @MainActor static func checkRetry() async throws {
        var attempts = 0
        let result = try await RoutedMicrophone.openWithRetry {
            attempts += 1
            if attempts == 1 { throw ProbeError.unavailable }
            return "ready"
        }
        precondition(attempts == 2 && result == "ready")
        attempts = 0
        let opening = Task {
            try await RoutedMicrophone.openWithRetry {
                attempts += 1
                throw ProbeError.unavailable
            }
        }
        try await waitFor { attempts == 1 }
        opening.cancel()
        do {
            _ = try await opening.value
            fatalError("Cancelled startup succeeded")
        } catch is CancellationError {}
        precondition(attempts == 1, "A cancelled retry opened the microphone")
        attempts = 0
        do {
            _ = try await RoutedMicrophone.openWithRetry {
                attempts += 1
                throw ProbeError.unavailable
            }
            fatalError("Permanent error ignored")
        } catch ProbeError.unavailable {}
        precondition(attempts == 3)
    }

    @MainActor static func main() async throws {
        checkSamples()
        try await checkRetry()
        var inputs: [InputProbe] = []
        let routing = LiveAudioRouting { _ in
            let probe = InputProbe()
            inputs.append(probe)
            return probe.endpoint()
        }
        var pcm: [Float] = []
        var connected = 0, failures = 0, lost = 0
        func start(_ source: LiveAudioSource) async throws -> InputProbe {
            routing.replace(with: .init(source: source), gain: 1, submit: { pcm += $0 },
                            level: { _ in }, unavailable: { lost += 1 }) { result in
                switch result {
                case .success: connected += 1
                case .failure: failures += 1
                }
            }
            let probe = inputs.last!
            try await waitFor { probe.started != nil }
            return probe
        }

        let early = try await start(.microphone)
        early.send(1)
        precondition(pcm == [1] && routing.route == nil)
        early.open()
        try await waitFor { connected == 1 }
        routing.stop()
        early.send(-2)
        early.lost?()

        let silent = try await start(.system)
        silent.open()
        try await waitFor { connected == 2 }
        silent.send(2)
        let late = try await start(.microphone)
        late.open()
        try await Task.sleep(for: .milliseconds(10))
        late.samples?([], 0)
        precondition(connected == 2 && !silent.stopped && routing.route?.source == .system)
        silent.send(3)
        let oldInput = silent.samples!, newInput = late.samples!
        await withCheckedContinuation { done in
            DispatchQueue.global(qos: .userInitiated).async {
                newInput([4], 0)
                oldInput([-3], 0)
                newInput([5], 0)
                done.resume()
            }
        }
        try await waitFor { connected == 3 }
        precondition(silent.stopped && routing.route?.source == .microphone)

        let stalled = try await start(.microphone)
        stalled.open()
        try await Task.sleep(for: .milliseconds(10))
        stalled.lost?()
        stalled.send(-4)
        late.send(6)
        precondition(failures == 1 && !late.stopped && stalled.stopped)
        let pending = try await start(.microphone)
        routing.cancelPending()
        pending.open()
        pending.send(-5)
        late.send(7)

        let afterLoss = try await start(.microphone)
        routing.discardActive()
        afterLoss.send(8)
        late.send(-7)
        afterLoss.open()
        try await waitFor { connected == 4 }
        routing.stop()

        let quick = try await start(.microphone)
        quick.open()
        quick.send(9)
        routing.stop()
        quick.send(-6)
        try await Task.sleep(for: .milliseconds(10))
        precondition(connected == 4 && failures == 1 && lost == 0 && routing.route == nil)
        precondition(pcm == (1...9).map(Float.init), "Dropped or duplicated PCM: \(pcm)")
        print("PASS: verified PCM, startup retry, first-frame readiness, handover, failure, cancellation, rapid stop")
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 -target "$(/usr/bin/uname -m)-apple-macosx14.0" -parse-as-library "$scratch/Probe.swift" AudioSource.swift AppAudioCapture.swift -o "$scratch/probe"
"$scratch/probe"
