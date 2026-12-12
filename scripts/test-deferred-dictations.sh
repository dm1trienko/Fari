#!/bin/bash
# Test the real bundled recognizer with synthetic speech. No microphone or user database.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-deferred.XXXXXX")
trap '/bin/rm -rf -- "$scratch"' EXIT
for name in en-ru-uk.tzf silero_vad.onnx; do
    ln -s "$PWD/.build/vendor/models/$name" "$scratch/$name"
done
/usr/bin/say -v Milena -o "$scratch/example.aiff" "Сегодня хорошая погода. Проверяем восстановление записи после перезапуска."
/usr/bin/afconvert -f WAVE -d LEI16@16000 -c 1 "$scratch/example.aiff" "$scratch/example.wav"
/usr/bin/sed 's/app\.fari\.transcript-history\.changed/app.fari.probe.retry.changed/g' \
    Sources/TinyDictation/TranscriptHistory.swift > "$scratch/TranscriptHistory.swift"
cat > "$scratch/RetryTests.swift" <<'SWIFT'
import Foundation
@main struct RetryTests {
    @MainActor static func main() async throws {
        let home = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
        let store = TranscriptHistory(url: home.appendingPathComponent("qa-\(UUID().uuidString)/test.sqlite"))
        defer { try? FileManager.default.removeItem(at: store.url.deletingLastPathComponent()) }
        let source = home.appendingPathComponent("example.wav")
        let manager = DeferredDictations(store: store)
        var canStart = false, starts = 0, finishes = 0
        manager.canStart = { canStart }
        manager.onWillStart = { starts += 1 }
        manager.onFinish = { finishes += 1 }
        func expect(_ result: Bool, _ why: String) { if !result { fatalError(why) } }
        func pending(model: String = "tiny", temporary: Bool = false) throws -> UUID {
            let id = UUID()
            let audio = DictationAudio.url(id: id, directory: store.recordingsDirectory)
            try FileManager.default.createDirectory(at: store.recordingsDirectory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            try FileManager.default.copyItem(at: source, to: audio)
            try store.completeLiveDraft(id: id, text: "Черновик", modelID: model, at: Date(), state: .interrupted, pending: true, temporary: temporary)
            return id
        }
        let id = try pending(temporary: true)
        manager.retry(id: id, model: .tiny)
        expect(manager.activeID == nil && manager.errorID == id && starts == 0, "Manual must respect backpressure")
        manager.schedule()
        try await Task.sleep(for: .milliseconds(5200))
        expect(starts == 0, "Autostart must respect backpressure")
        canStart = true
        for _ in 0..<90 where finishes == 0 { try await Task.sleep(for: .milliseconds(100)) }
        let row = try store.fetch(id: id)!
        print("Recovered", row.text)
        expect(!row.pendingAudio && row.text != "Черновик" && row.dictationState == .interrupted, "Automatic transcription")
        expect(store.recordingURL(id: id) == nil, "Temporary file removed")
        let cancelID = try pending()
        manager.retry(id: cancelID, model: .tiny)
        manager.suspend()
        try await Task.sleep(for: .milliseconds(400))
        expect(try store.fetch(id: cancelID)?.pendingAudio == true, "Suspended recognition should retain pending")
        manager.retry(id: cancelID, model: .tiny)
        for _ in 0..<90 where manager.activeID != nil { try await Task.sleep(for: .milliseconds(100)) }
        expect(try store.fetch(id: cancelID)?.pendingAudio == false, "Successful retry")
        expect(store.recordingURL(id: cancelID) != nil, "Permanent file retained")
        let deletedID = try pending()
        manager.retry(id: deletedID, model: .tiny)
        _ = try store.delete(id: deletedID)
        for _ in 0..<90 where manager.activeID != nil { try await Task.sleep(for: .milliseconds(100)) }
        expect(try store.fetch(id: deletedID) == nil, "Deleted row resurrected")
        let fail = try pending(model: "missing-model")
        let next = try pending()
        manager.schedule()
        for _ in 0..<145 {
            if try store.fetch(id: next)?.pendingAudio == false { break }
            try await Task.sleep(for: .milliseconds(100))
        }
        expect(try store.fetch(id: next)?.pendingAudio == false, "A failed row must not block later processing")
        expect(try store.fetch(id: fail)?.pendingAudio == true, "Keep failures for manual retry")
        manager.retry(id: fail, model: .tiny)
        for _ in 0..<90 where manager.activeID != nil { try await Task.sleep(for: .milliseconds(100)) }
        expect(try store.fetch(id: fail)?.pendingAudio == false, "Unknown model explicit replacement")
        expect(try store.pendingDictations().isEmpty, "no remaining jobs")
        manager.suspend()
        print("PASS starts=\(starts) finishes=\(finishes)")
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 -parse-as-library -I Sources/CTinyASR -L .build/vendor/target/release -ltinyasr -framework Security \
    Sources/TinyDictation/{Recognition,AudioCapture,DictationAudio,DictationStorage,DeferredDictations,FileTranscription,TimedTranscription,GigaModels,GigaRecognition,MediaAudioDecoder}.swift \
    "$scratch/TranscriptHistory.swift" "$scratch/RetryTests.swift" -o "$scratch/tests"
"$scratch/tests" "$scratch"
