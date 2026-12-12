#!/bin/bash
# Exercise sheet dismissal and the real file queue with isolated storage and synthetic speech.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-timecode-controls.XXXXXX")
trap '/bin/rm -rf -- "$scratch"' EXIT
mkdir "$scratch"/{src,home}
for item in Sources/TinyDictation/*.swift; do
    [[ "$item" != */main.swift ]] || continue
    sed -e 's/app\.fari\.transcript-history\.changed/app.fari.probe.timing.history/g' \
        -e 's/app\.fari\.transcription-queue\.changed/app.fari.probe.timing.queue/g' \
        "$item" >"$scratch/src/${item##*/}"
done
for name in en-ru-uk.tzf silero_vad.onnx; do
    ln -s "$PWD/.build/vendor/models/$name" "$scratch/$name"
done
/usr/bin/say -v Milena --file-format=WAVE --data-format=LEI16@16000 -o "$scratch/example.wav" 'Сегодня хорошая погода. Проверяем создание таймкодов.'
cp "$scratch/example.wav" "$scratch/other.wav"
cat > "$scratch/Check.swift" <<'SWIFT'
import AppKit

@main struct Check {
    @MainActor static func main() async throws {
        let home = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
        let history = TranscriptHistory(url: home.appendingPathComponent("history.sqlite3"))
        let queue = TranscriptionQueueStore(directory: home.appendingPathComponent("Queue"), history: history)
        let state = StudioState()
        let controller = StudioFilesController(state: state, store: queue)
        defer { withExtendedLifetime(controller) {} }
        let text = "Сохранённая расшифровка."
        try queue.enqueue(["example.wav", "other.wav"].map { home.appendingPathComponent($0) }, model: .tiny)
        while let job = try queue.claimNext() {
            _ = try queue.resolveFile(for: job)
            _ = try queue.finish(id: job.id, text: text)
        }
        state.fileQueue = try queue.snapshot().jobs
        let targets = state.fileQueue.map {
            FileTimecodesTarget(id: $0.historyID!, filename: $0.fileName, queueID: $0.id,
                                mediaURL: $0.fileURL, store: history)
        }
        let first = targets[0], second = targets[1]
        func check(_ matches: Bool, _ why: String) { if !matches { fatalError(why) } }
        @MainActor func drain() async throws {
            for _ in 0..<400 where state.timing != nil { try await Task.sleep(for: .milliseconds(50)) }
            check(state.timing == nil && !state.fileBusy, "Worker still busy after termination")
            check(state.timingError.isEmpty, "Unexpected error: \(state.timingError)")
        }
        state.showTimecodes(first)
        state.onGenerateFileTimecodes(first, false)
        check(state.timingFileID == first.queueID && state.fileBusy, "Job did not start")
        state.showTimecodes(nil)
        check(state.timing?.phase == .stopping, "Closing must initiate cancellation")
        try await drain()
        check(try history.timecodes(id: first.id).isEmpty, "Cancelled job overwrote timecodes")
        check(try history.fetch(id: first.id)?.text == text, "Cancelled job lost source text")

        state.showTimecodes(first)
        state.onGenerateFileTimecodes(first, false)
        state.continueTimecodesInBackground()
        state.showTimecodes(nil) // A second system dismissal must be harmless.
        state.showTimecodes(second)
        state.onGenerateFileTimecodes(second, false)
        state.showTimecodes(nil)
        check(state.timingFileID == first.queueID && state.timing?.phase == .running,
              "Another sheet interfered with background job")
        state.onCancelFileTimecodes(first.queueID!)
        try await drain()

        state.showTimecodes(second)
        state.onGenerateFileTimecodes(second, false)
        state.continueTimecodesInBackground()
        try await drain()
        check(try !history.timecodes(id: second.id).isEmpty, "New job failed after cancellation")
        check(try history.fetch(id: second.id)?.text == text, "Source text changed")
        check(try queue.snapshot().jobs.allSatisfy { $0.status == .done }, "Queue changed")
        print("PASS dismissal, explicit background, unrelated sheet, stop, restart, original text and queue")
    }
}
SWIFT
/usr/bin/swiftc -j4 -whole-module-optimization -Onone -swift-version 5 -parse-as-library \
    -target "$(uname -m)-apple-macosx14.0" -I Sources/CTinyASR -L .build/vendor/target/release -ltinyasr \
    -framework Security "$scratch"/src/*.swift "$scratch/Check.swift" -o "$scratch/check"
CFFIXED_USER_HOME="$scratch/home" "$scratch/check" "$scratch"
