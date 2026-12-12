#!/bin/bash
# Needs the prepared tinyASR library and a locally installed Fari GigaAM model.
set -euo pipefail
cd "$(dirname "$0")/.."
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-cancel-timecodes.XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/Runtime" "$scratch/Giga"
cp Runtime/giga_worker.py "$scratch/Runtime/"
cp scripts/giga-manifest.json "$scratch/Giga/"

/usr/bin/say -v Milena --file-format=WAVE --data-format=LEI16@16000 -o "$scratch/speech.wav" 'Вчера вечером я пошел гулять в парк со своей собакой. Спустя полчаса мы вернулись домой.'
/usr/bin/python3 - "$scratch" <<'PY'
import os, sys, wave
with wave.open(os.path.join(sys.argv[1], "speech.wav")) as original:
    frame = original.readframes(original.getnframes())
    with wave.open(os.path.join(sys.argv[1], "long.wav"), "wb") as target:
        target.setparams(original.getparams())
        for _ in range(120):
            target.writeframes(frame)
PY

cat > "$scratch/Cancel.swift" <<'SWIFT'
import Foundation
import Darwin

final class Marker: @unchecked Sendable {
    private let lock = NSLock()
    private var received = false
    func mark() { lock.withLock { received = true } }
    var ready: Bool { lock.withLock { received } }
}

@main struct Cancel {
    static func child() -> pid_t? {
        var ids = [pid_t](repeating: 0, count: 8)
        let count = ids.withUnsafeMutableBytes { proc_listchildpids(getpid(), $0.baseAddress, Int32($0.count)) }
        return count > 0 ? ids.first(where: { $0 > 0 }) : nil
    }
    static func main() async throws {
        guard let model = SpeechModel(rawValue: CommandLine.arguments[2]), model != .tiny, GigaPaths.isInstalled(model)
        else { print("Install the requested GigaAM model in Fari first."); exit(1) }
        let audio = URL(fileURLWithPath: CommandLine.arguments[1])
        for waitForWord in [false, true] {
            let marker = Marker()
            let task = Task {
                try await TimedTranscription.generate(file: audio, model: model,
                    speakerForWord: { _, _ in marker.mark(); return nil }, progress: { _ in })
            }
            for _ in 0..<900 {
                if child() != nil && (!waitForWord || marker.ready) { break }
                try await Task.sleep(for: .milliseconds(50))
            }
            let worker = child()
            let started = Date()
            task.cancel()
            do {
                _ = try await task.value
                print("Cancelled operation returned a transcript."); exit(1)
            } catch is CancellationError {}
            let elapsed = Date().timeIntervalSince(started)
            guard let worker, !waitForWord || marker.ready, elapsed < 4,
                  kill(worker, 0) != 0, errno == ESRCH, child() == nil else {
                print("Did not observe worker start, timed words, or prompt exit.", worker as Any, marker.ready, elapsed)
                exit(1)
            }
            print("PASS", model.rawValue, waitForWord ? "during recognition" : "during startup",
                  "child", worker, "exited in", Int(elapsed * 1000), "ms")
        }
    }
}
SWIFT
/usr/bin/swiftc -target "$(uname -m)-apple-macosx14.0" -swift-version 5 -parse-as-library -I Sources/CTinyASR -L .build/vendor/target/release -ltinyasr -framework Security \
    Sources/TinyDictation/{Recognition,AudioCapture,DictationAudio,DictationStorage,FileTranscription,TimedTranscription,GigaModels,GigaRecognition,MediaAudioDecoder,TranscriptHistory}.swift \
    "$scratch/Cancel.swift" -o "$scratch/test"
PYTHONDONTWRITEBYTECODE=1 "$scratch/test" "$scratch/long.wav" "${1:-gigaam-multilingual-v2}"
