#!/bin/bash
# Synthetic PCM and isolated SQLite databases. The only process killed is the
# test writer itself. It dies without calling finish() or running any deinit.
set -euo pipefail
umask 077
project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-recovery.XXXXXX")
trap '/bin/rm -rf -- "$scratch"' EXIT
cd "$project/Sources/TinyDictation"

# Do not tell a running copy of Fari to reload the user's history.
/usr/bin/sed 's/app\.fari\.transcript-history\.changed/app.fari.probe.history.changed/g' \
    TranscriptHistory.swift > "$scratch/TranscriptHistory.swift"
/bin/cat > "$scratch/Probe.swift" <<'SWIFT'
import Darwin
import Foundation
import SQLite3

struct Failure: Error, CustomStringConvertible {
    let description: String
    init(_ message: String) { description = message }
}

func check(_ value: Bool, _ message: String, line: Int = #line) throws {
    if !value { throw Failure("Line \(line): \(message)") }
}

func reject(_ operation: () throws -> Void) throws {
    do { try operation() } catch { return }
    throw Failure("An invalid update succeeded")
}

@MainActor final class Fixture {
    let history: TranscriptHistory
    let queue = DispatchQueue(label: "fari.test.history")
    lazy var live = LiveTranscriptRecovery(history: history, queue: queue)
    let pcm = [Float](repeating: 0.25, count: 1600)

    init(_ folder: URL) throws {
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        history = TranscriptHistory(url: folder.appendingPathComponent("probe.sqlite3"))
    }

    func sql(_ statement: String) throws {
        var db: OpaquePointer?
        guard sqlite3_open(history.url.path, &db) == SQLITE_OK, let db else { throw Failure("open failed") }
        defer { sqlite3_close(db) }
        guard sqlite3_exec(db, statement, nil, nil, nil) == SQLITE_OK else {
            throw Failure(String(cString: sqlite3_errmsg(db)))
        }
    }

    func begin(_ mode: DictationStorage, id: UUID = UUID(), draft: String? = nil) throws -> UUID {
        let audio = mode == .textOnly ? nil : try DictationAudio(id: id, directory: history.recordingsDirectory)
        live.begin(id: id, modelID: "probe", audio: audio, temporary: mode == .untilTranscribed)
        audio?.append(pcm)
        if let draft { live.update(draft, id: id) }
        return id
    }

    func stop(_ id: UUID, _ text: String?, _ state: DictationState? = nil,
              retry: Bool = false) async -> LiveTranscriptRecovery.Outcome {
        await withCheckedContinuation { result in
            live.complete(id: id, final: text, state: state, needsRetry: retry) { result.resume(returning: $0) }
        }
    }

    func restore() async throws {
        let warning: String? = await withCheckedContinuation { result in
            live.restoreAtLaunch { result.resume(returning: $0) }
        }
        if let warning { throw Failure(warning) }
    }

    func file(_ id: UUID) -> URL { DictationAudio.url(id: id, directory: history.recordingsDirectory) }
    func exists(_ id: UUID) -> Bool { FileManager.default.fileExists(atPath: file(id).path) }

    func row(_ id: UUID) throws -> TranscriptEntry {
        guard let entry = try history.fetch(id: id) else { throw Failure("Missing row: \(id)") }
        return entry
    }

    func crashWriter(id: UUID, stage: String) async throws {
        if stage == "orphan" { queue.suspend() } // The very first draft transaction hasn't run yet.
        _ = try begin(.untilTranscribed, id: id, draft: stage == "draft" ? "Начало фразы" : nil)
        if stage != "orphan" { queue.sync {} }
        for _ in 0..<500 {
            if try Data(contentsOf: file(id)).count == 44 + pcm.count * 2 {
                kill(getpid(), SIGKILL)
                throw Failure("SIGKILL failed")
            }
            try await Task.sleep(for: .milliseconds(1))
        }
        throw Failure("Timed out waiting for the first 100 ms of PCM")
    }

    func checkCrash(_ stage: String) async throws {
        let id = UUID()
        let child = Process()
        child.executableURL = URL(fileURLWithPath: CommandLine.arguments[0])
        child.arguments = [history.url.deletingLastPathComponent().path, stage, id.uuidString]
        try child.run()
        child.waitUntilExit()
        try check(child.terminationReason == .uncaughtSignal && child.terminationStatus == SIGKILL,
                  "Writer did not terminate with SIGKILL")
        try check(history.list().isEmpty, "A live draft became a finished transcript")
        try restoreHeader(id, repaired: false)
        try await restore()
        try await restore()
        let entry = try row(id)
        try check(entry.dictationState == .interrupted && entry.pendingAudio, "Lost interrupt state")
        try check(entry.text == (stage == "draft" ? "Начало фразы" : ""), "Wrong partial text")
        try check(history.list().map(\.id) == [id], "Duplicate recovery")
        try check(history.pendingDictations().map(\.id) == [id], "Missing retry")
        try check(entry.temporaryAudio && entry.modelID == "probe", "Draft metadata lost")
        try restoreHeader(id, repaired: true)
        try retry(id, temporary: entry.temporaryAudio)
    }

    func restoreHeader(_ id: UUID, repaired: Bool) throws {
        let bytes = try Data(contentsOf: file(id))
        let count = pcm.count * 2
        try check(bytes.count == 44 + count, "Truncated PCM")
        let size = bytes.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: 40, as: UInt32.self).littleEndian }
        try check(size == (repaired ? count : 0), "Unexpected WAV size \(size)")
        try check(bytes[44] == 0 && bytes[45] == 32, "PCM was altered")
    }

    func retry(_ id: UUID, temporary: Bool) throws {
        let original = try row(id)
        try reject { try history.finishDeferred(id: id, text: " \n ", modelID: "probe") }
        try check(exists(id), "Failed retry removed audio")
        try history.finishDeferred(id: id, text: "Вся фраза", modelID: "retry")
        let updated = try row(id)
        try check(updated.text == "Вся фраза" && updated.modelID == "retry" && !updated.pendingAudio,
                  "Retry did not update existing row")
        try check(updated.timestamp == original.timestamp && updated.dictationState == original.dictationState,
                  "Retry replaced metadata")
        try check(exists(id) != temporary, "Wrong lifetime for retried audio")
        try reject { try history.finishDeferred(id: id, text: "Дубликат", modelID: "retry") }
        try check(history.list().filter { $0.id == id }.count == 1, "Duplicate transcript")
        try check(history.delete(id: id), "Delete failed")
        try check(!exists(id), "Orphan after delete")
    }

    func checkSessions() async throws {
        let escape = try begin(.untilTranscribed, draft: "Первое")
        live.update("Последний черновик", id: escape)
        queue.sync {}
        try await restore()
        try check(history.list().isEmpty, "Reclaimed a live session")
        // A missing proc_pidinfo result must not override a writer's exclusive lock.
        try history.restoreLiveDrafts { _, _ in false }
        try check(history.list().isEmpty, "Reclaimed a locked WAV after a failed owner lookup")
        let cancelled = await stop(escape, nil, .cancelled, retry: true)
        try check(cancelled.saved && cancelled.pending && cancelled.warning == nil, "Escape did not save")
        try await restore()
        let page = try history.page()
        try check(page.count == 1 && page[0].id == escape && page[0].dictationState == .cancelled &&
                  page[0].pendingAudio && page[0].preview == "Последний черновик", "Incorrect Escape entry")
        try retry(escape, temporary: true)

        // Escape normally drains the recognizer before storing its final words.
        let drained = try begin(.untilTranscribed, draft: "Начало")
        let finished = await stop(drained, "Начало и конец", .cancelled)
        try await restore()
        let final = try row(drained)
        try check(finished.saved && !finished.pending && !exists(drained), "Final Esc handling failed")
        try check(final.dictationState == .cancelled && final.text == "Начало и конец",
                  "Final words after Escape were discarded")
        try check(history.list().count == 1, "Duplicate Escape entry")
        try check(history.delete(id: drained), "Esc transcript not deletable")

        for incomplete in [nil, "", "  \n  "] as [String?] {
            let partial = try begin(.untilTranscribed, draft: "Не весь текст")
            let result = await stop(partial, incomplete)
            try check(result.saved && result.pending && exists(partial), "Empty final discarded audio")
            try check(row(partial).text == "Не весь текст", "Empty final replaced draft")
            try retry(partial, temporary: true)
        }

        let lengthy = String(repeating: "Много слов. ", count: 40)
        let short = try begin(.untilTranscribed, draft: lengthy)
        _ = await stop(short, nil, .interrupted, retry: true)
        try reject { try history.finishDeferred(id: short, text: "Обрыв.", modelID: "test") }
        try check(row(short).pendingAudio && exists(short), "Partial decoder output replaced long draft")
        _ = try history.delete(id: short)

        // If the writer overflows, its truncated prefix must not replace a longer draft.
        let truncated = UUID()
        let writer = try DictationAudio(id: truncated, directory: history.recordingsDirectory)
        live.begin(id: truncated, modelID: "probe", audio: writer, temporary: true)
        writer.append(pcm)
        writer.append(Array(repeating: 0.1, count: 128_001))
        live.update("Последние слова", id: truncated)
        let warning = await stop(truncated, nil, .interrupted, retry: true)
        try await restore()
        try check(warning.saved && !warning.pending && warning.warning != nil && exists(truncated),
                  "Damaged prefix eligible for automatic retry")
        try check(row(truncated).text == "Последние слова", "Incomplete recording replaced draft")
        try check(history.delete(id: truncated), "Cannot delete truncated recording")

        let temporary = try begin(.untilTranscribed)
        let normal = await stop(temporary, "Готовая фраза")
        try check(normal.saved && !normal.pending && !exists(temporary), "Temporary audio left behind")
        try check(row(temporary).text == "Готовая фраза", "Temporary transcript absent")

        let permanent = try begin(.always)
        let kept = await stop(permanent, "Всегда")
        try await restore()
        try check(kept.saved && !kept.pending && exists(permanent), "Permanent audio lost")
        try check(history.delete(id: permanent), "Cannot delete recording")
        try check(!exists(permanent), "Permanent audio remains after delete")

        let interrupted = try begin(.always)
        let empty = await stop(interrupted, nil, .interrupted)
        try check(empty.pending && empty.saved, "Missing audio-only entry")
        try retry(interrupted, temporary: false)

        let textOnly = try begin(.textOnly, draft: "Только текст")
        let text = await stop(textOnly, nil, .cancelled, retry: true)
        try check(text.saved && !text.pending && !exists(textOnly), "Text-only mode wrote audio")
        try check(row(textOnly).text == "Только текст", "Text-only draft lost")
        let silence = try begin(.textOnly)
        let none = await stop(silence, nil, .cancelled)
        try check(!none.saved && !none.pending && !exists(silence), "Spurious empty session")
        try await restore()
        let removed = try begin(.always)
        _ = await stop(removed, nil, .interrupted, retry: true)
        try check(history.delete(id: removed), "Cannot delete while retry is pending")
        try reject { try history.finishDeferred(id: removed, text: "Не возвращать", modelID: "retry") }
        try await restore()
        try check(Set(try history.list().map(\.id)) == [temporary, textOnly], "Unexpected history rows")
    }

    func checkCommittedCleanup() async throws {
        // Simulate exit after the COMMIT but before unlinking the transient WAV.
        let id = UUID()
        let writer = try DictationAudio(id: id, directory: history.recordingsDirectory)
        writer.append(pcm)
        try check(writer.finish(), "Missing PCM")
        try history.completeLiveDraft(id: id, text: "Уже готово", modelID: "probe",
                                      at: Date(), temporary: true)
        try check(exists(id), "Missing initial fixture")
        try await restore()
        try await restore()
        try check(!exists(id) && (try history.list()).count == 1, "Post-commit cleanup failed")
        try check(row(id).text == "Уже готово", "Lost committed original")
    }

    func checkSQLite() async throws {
        let id = try begin(.untilTranscribed, draft: "Черновик до ошибки")
        queue.sync {}
        try sql("""
            CREATE TRIGGER reject_test BEFORE INSERT ON transcripts
            BEGIN SELECT RAISE(ABORT, 'probe'); END;
            """)
        let failed = await stop(id, "Полный текст")
        try check(!failed.saved && failed.warning != nil && exists(id), "SQL error destroyed WAV")
        try check(history.list().isEmpty, "Failed INSERT was committed")
        try sql("DROP TRIGGER reject_test")
        try history.restoreLiveDrafts { _, _ in false } // Simulate reopening after the owner has exited.
        try check(row(id).pendingAudio, "No recovery after failed transaction")
        try sql("""
            CREATE TRIGGER reject_test BEFORE UPDATE ON transcripts
            BEGIN SELECT RAISE(ABORT, 'probe'); END;
            """)
        try reject { try history.finishDeferred(id: id, text: "Повтор", modelID: "retry") }
        try check(row(id).pendingAudio && exists(id), "Failed retry discarded last copy")
        try sql("DROP TRIGGER reject_test")
        try retry(id, temporary: true)
    }

    func checkLegacy() async throws {
        let old = UUID(), draft = UUID()
        try sql("""
            PRAGMA user_version=1;
            CREATE TABLE transcripts(id TEXT PRIMARY KEY, timestamp REAL, source TEXT,
                model_id TEXT, display_name TEXT, text TEXT, styled_text TEXT, style_name TEXT, timecodes BLOB);
            INSERT INTO transcripts VALUES ('\(old.uuidString.lowercased())', 10, 'dictation',
                'tiny', NULL, 'Старая фраза', 'Редакция', 'Стиль', NULL);
            CREATE TABLE live_transcript_drafts(id TEXT PRIMARY KEY, timestamp REAL, model_id TEXT,
                text TEXT, owner_pid INTEGER, owner_start INTEGER);
            INSERT INTO live_transcript_drafts VALUES ('\(draft.uuidString.lowercased())', 11,
                'tiny', 'Старый черновик', 0, 0);
            """)
        try await restore()
        try await restore()
        let existing = try row(old)
        try check(existing.text == "Старая фраза" && existing.styledText == "Редакция" &&
                  existing.styleName == "Стиль" && existing.dictationState == nil &&
                  !existing.pendingAudio && !existing.temporaryAudio, "Old row corrupted")
        try check(row(draft).text == "Старый черновик", "Legacy draft lost")
        try check(history.list().count == 2, "Legacy migration duplicated rows")
    }
}

@main struct RecoveryProbe {
    @MainActor static func main() async {
        do {
            let args = CommandLine.arguments
            let root = URL(fileURLWithPath: args[1], isDirectory: true)
            if args.count == 4, let id = UUID(uuidString: args[3]) {
                try await Fixture(root).crashWriter(id: id, stage: args[2])
                return
            }
            for stage in ["orphan", "audio", "draft"] {
                try await Fixture(root.appendingPathComponent(stage)).checkCrash(stage)
                print("PASS: SIGKILL \(stage), WAV repair, repeated restore and retry")
            }
            try await Fixture(root.appendingPathComponent("sessions")).checkSessions()
            print("PASS: active writer, Escape, all three storage modes and deletion")
            try await Fixture(root.appendingPathComponent("cleanup")).checkCommittedCleanup()
            print("PASS: delayed cleanup after a committed transcript")
            try await Fixture(root.appendingPathComponent("sqlite")).checkSQLite()
            print("PASS: SQLite INSERT and UPDATE failures")
            try await Fixture(root.appendingPathComponent("legacy")).checkLegacy()
            print("PASS: 0.8.0 history and old live draft migration")
        } catch {
            FileHandle.standardError.write(Data("FAIL: \(error)\n".utf8))
            exit(1)
        }
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 -parse-as-library DictationAudio.swift DictationStorage.swift \
    "$scratch/TranscriptHistory.swift" LiveTranscriptRecovery.swift "$scratch/Probe.swift" -o "$scratch/probe"
"$scratch/probe" "$scratch"
