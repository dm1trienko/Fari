import Darwin
import Foundation
import SQLite3

enum QueueJobStatus: String, Codable, Hashable, Sendable {
    case waiting, running, done, failed, cancelled
}

struct TranscriptionJob: Identifiable, Hashable, Sendable {
    let id: UUID
    let fileURL: URL
    let fileName: String
    let model: SpeechModel
    let enqueuedAt: Date
    let status: QueueJobStatus
    let errorMessage: String?
    let historyID: UUID?
    let hasPendingText: Bool
}

struct QueueSnapshot: Sendable {
    let jobs: [TranscriptionJob]
    let paused: Bool
}

struct QueueRemoval: Sendable {
    let snapshot: QueueSnapshot
    let keptRunning: Bool
    let keptTranscript: Bool
}

extension Notification.Name {
    static let fariTranscriptionQueueChanged = Notification.Name("app.fari.transcription-queue.changed")
}

private struct QueueError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

fileprivate struct QueueFileRevision: Codable, Equatable, Sendable {
    let identity: String
    let size: Int64
    let modifiedSeconds: Int
    let modifiedNanoseconds: Int

    init?(_ url: URL) {
        var attributes = stat()
        guard stat(url.path, &attributes) == 0, attributes.st_mode & S_IFMT == S_IFREG else { return nil }
        identity = "\(attributes.st_dev):\(attributes.st_ino)"
        size = attributes.st_size
        modifiedSeconds = attributes.st_mtimespec.tv_sec
        modifiedNanoseconds = attributes.st_mtimespec.tv_nsec
    }

    var modificationDate: Date {
        Date(timeIntervalSince1970: Double(modifiedSeconds) + Double(modifiedNanoseconds) / 1_000_000_000)
    }
}

struct QueueTimecodeInput: Sendable {
    let id: UUID
    let file: URL
    let model: SpeechModel
    fileprivate let sourceText: String
    fileprivate let identifyingSpeakers: Bool
    fileprivate let revision: QueueFileRevision
}

private struct StoredJob: Codable {
    let id: UUID
    var url: URL
    var bookmark: Data?
    var identity: String?
    var recognizedRevision: QueueFileRevision?
    let modelID: String
    let enqueuedAt: Date
    var status: QueueJobStatus
    var error: String?
    var pendingText: String?
    var finishedAt: Date?

    func view() throws -> TranscriptionJob {
        guard let model = SpeechModel(rawValue: modelID) else { throw QueueError("Для этой очереди требуется более новая версия Fari.") }
        return TranscriptionJob(id: id, fileURL: url, fileName: url.lastPathComponent, model: model,
                                enqueuedAt: enqueuedAt, status: status, errorMessage: error,
                                historyID: status == .done && pendingText == nil ? id : nil, hasPendingText: pendingText != nil)
    }
}

private struct StoredQueue: Codable {
    var version = 1
    var paused = false
    var jobs: [StoredJob] = []
}

final class TranscriptionQueueStore: @unchecked Sendable {
    static let shared = TranscriptionQueueStore()
    private static let defaultDirectory = TranscriptHistory.defaultURL.deletingLastPathComponent().appendingPathComponent("Queue", isDirectory: true)
    private let directory: URL
    private let history: TranscriptHistory
    private let mutex = NSLock()
    private var worker: Int32 = -1
    private var needsRecovery = true

    init(directory: URL = TranscriptionQueueStore.defaultDirectory, history: TranscriptHistory = .shared) {
        self.directory = directory
        self.history = history
    }

    deinit { if worker >= 0 { Darwin.close(worker) } }

    func snapshot() throws -> QueueSnapshot {
        try withState { state, _ in QueueSnapshot(jobs: try state.jobs.map { try $0.view() }, paused: state.paused) }
    }

    @discardableResult
    func enqueue(_ files: [URL], model: SpeechModel) throws -> [TranscriptionJob] {
        try withState { state, changed in
            var accepted: [TranscriptionJob] = [], returned = Set<UUID>()
            for file in files where file.isFileURL {
                let url = file.standardizedFileURL, identity = Self.identity(url)
                let match = state.jobs.first { old in
                    old.modelID == model.rawValue && (old.status == .waiting || old.status == .running) &&
                        ((identity != nil && identity == old.identity) || old.url == url)
                }
                if let match {
                    if returned.insert(match.id).inserted { accepted.append(try match.view()) }
                    continue
                }
                let job = StoredJob(id: UUID(), url: url, bookmark: Self.bookmark(url), identity: identity,
                                    modelID: model.rawValue, enqueuedAt: Date(), status: .waiting)
                state.jobs.append(job)
                returned.insert(job.id)
                accepted.append(try job.view())
                changed = true
            }
            return accepted
        }
    }

    func claimNext() throws -> TranscriptionJob? {
        var durableReceipts: [UUID] = []
        let next: TranscriptionJob? = try withState { state, changed in
            if worker < 0 {
                guard let fd = try openLock(named: "worker.lock", nonblocking: true) else { return nil }
                worker = fd
                needsRecovery = true
            }
            if needsRecovery {
                for i in state.jobs.indices {
                    if state.jobs[i].pendingText != nil {
                        if commit(&state.jobs[i]) { durableReceipts.append(state.jobs[i].id) }
                        changed = true
                    } else if state.jobs[i].status == .running {
                        let jobID = state.jobs[i].id
                        if let _ = try? history.fetch(id: jobID) { state.jobs[i].status = .done }
                        else { state.jobs[i].status = .waiting }
                        changed = true
                    }
                }
            }
            guard !state.paused, !state.jobs.contains(where: { $0.status == .running }),
                  let i = state.jobs.firstIndex(where: { $0.status == .waiting }) else { return nil }
            state.jobs[i].status = .running
            state.jobs[i].error = nil
            changed = true
            return try state.jobs[i].view()
        } afterSave: {
            if worker >= 0 { needsRecovery = false }
            for id in durableReceipts { try? QueueReceipt.forget(id, in: history.url) }
        }
        return next
    }

    func releaseWorker() {
        mutex.withLock {
            if worker >= 0 { Darwin.close(worker); worker = -1 }
            needsRecovery = true
        }
        notify()
    }

    func setPaused(_ paused: Bool) throws {
        try withState { state, changed in
            if state.paused != paused { state.paused = paused; changed = true }
        }
    }

    func resolveFile(for job: TranscriptionJob) throws -> URL {
        try withState { state, changed in
            let i = try Self.index(job.id, in: state)
            let (url, revision) = try Self.resolve(&state.jobs[i], changed: &changed)
            if state.jobs[i].status == .running, state.jobs[i].recognizedRevision != revision {
                state.jobs[i].recognizedRevision = revision
                changed = true
            }
            return url
        }
    }

    func prepareTimecodes(id: UUID, identifyingSpeakers: Bool = false) throws -> QueueTimecodeInput? {
        try withState { state, changed in
            let i = try Self.index(id, in: state), job = state.jobs[i]
            guard job.status == .done, job.pendingText == nil, let entry = try history.fetch(id: id), entry.source == .file,
                  let model = SpeechModel(rawValue: job.modelID), entry.modelID == job.modelID else {
                throw QueueError("Для таймкодов нужна сохраненная расшифровка файла.")
            }
            if entry.hasTimecodes {
                if !identifyingSpeakers { return nil }
                if try history.timecodes(id: id).contains(where: { $0.speaker != nil }) { return nil }
            }
            let (file, revision) = try Self.resolve(&state.jobs[i], changed: &changed)
            if let original = job.recognizedRevision {
                guard original == revision else { throw Self.changedFile }
            } else {
                // Older jobs recorded the inode and enqueue time, but no size or modification time.
                guard job.identity == revision.identity, revision.modificationDate <= job.enqueuedAt else { throw Self.changedFile }
                state.jobs[i].recognizedRevision = revision
                changed = true
            }
            return QueueTimecodeInput(id: id, file: file, model: model, sourceText: entry.text,
                                      identifyingSpeakers: identifyingSpeakers, revision: revision)
        }
    }

    func saveTimecodes(_ segments: [TranscriptSegment], for input: QueueTimecodeInput) throws {
        try withState { state, changed in
            let i = try Self.index(input.id, in: state)
            let (_, current) = try Self.resolve(&state.jobs[i], changed: &changed)
            guard state.jobs[i].status == .done, state.jobs[i].recognizedRevision == input.revision,
                  current == input.revision, QueueFileRevision(input.file) == input.revision else { throw Self.changedFile }
            try Task.checkCancellation()
            try history.saveTimecodes(id: input.id, sourceText: input.sourceText, segments: segments,
                                     identifyingSpeakers: input.identifyingSpeakers)
        }
    }

    private static var changedFile: QueueError {
        QueueError("Исходный файл изменился. Добавь его заново, чтобы расшифровать текущую версию.")
    }

    private static func resolve(_ job: inout StoredJob, changed: inout Bool) throws -> (URL, QueueFileRevision) {
        var candidates: [URL] = []
        var stale = false
        if let bookmark = job.bookmark,
           let relocated = try? URL(resolvingBookmarkData: bookmark, options: [.withoutUI, .withoutMounting],
                                    relativeTo: nil, bookmarkDataIsStale: &stale) { candidates.append(relocated) }
        candidates.append(job.url)
        for url in candidates {
            guard FileManager.default.isReadableFile(atPath: url.path), let revision = QueueFileRevision(url),
                  job.identity == nil || job.identity == revision.identity else { continue }
            if url != job.url || stale || job.identity == nil {
                job.url = url
                job.bookmark = Self.bookmark(url)
                job.identity = revision.identity
                changed = true
            }
            return (url, revision)
        }
        if FileManager.default.fileExists(atPath: job.url.path), let current = QueueFileRevision(job.url),
           let old = job.identity, current.identity != old { throw changedFile }
        let hint = job.status == .done ? "Подключи диск или верни его на прежнее место." : "Подключи диск или выбери новое расположение файла."
        throw QueueError("Исходный файл недоступен. " + hint)
    }
    func interrupt(id: UUID) throws {
        try withState { state, changed in
            let i = try Self.index(id, in: state)
            if worker >= 0, state.jobs[i].status == .running {
                state.jobs[i].status = .waiting; changed = true
            }
        }
    }

    func cancel(id: UUID) throws {
        try withState { state, changed in
            let i = try Self.index(id, in: state)
            if state.jobs[i].status == .running, worker < 0, try !workerAvailable() {
                throw QueueError("Задание выполняется другим экземпляром Fari.")
            }
            if [.waiting, .running].contains(state.jobs[i].status) {
                state.jobs[i].status = .cancelled; state.jobs[i].error = nil; changed = true
            }
        }
    }

    func fail(id: UUID, message: String) throws {
        try withState { state, changed in
            let i = try Self.index(id, in: state)
            if worker >= 0, state.jobs[i].status == .running {
                state.jobs[i].status = .failed; state.jobs[i].error = message; changed = true
            }
        }
    }

    func retry(id: UUID, replacementURL: URL? = nil) throws {
        var cleared = false
        try withState { state, changed in
            let i = try Self.index(id, in: state)
            if state.jobs[i].pendingText != nil {
                cleared = commit(&state.jobs[i]); changed = true; return
            }
            guard [.failed, .cancelled].contains(state.jobs[i].status) else { return }
            if let url = replacementURL {
                guard url.isFileURL else { throw QueueError("Выбери файл на Mac.") }
                state.jobs[i].url = url.standardizedFileURL
                state.jobs[i].identity = Self.identity(url)
                state.jobs[i].recognizedRevision = nil
                state.jobs[i].bookmark = Self.bookmark(url)
            }
            state.jobs[i].status = .waiting; state.jobs[i].error = nil; changed = true
        } afterSave: { if cleared { try? QueueReceipt.forget(id, in: history.url) } }
    }

    @discardableResult
    func finish(id: UUID, text: String) throws -> TranscriptionJob {
        var cleared = false
        return try withState { state, changed in
            let i = try Self.index(id, in: state)
            guard worker >= 0 else { throw QueueError("Задание выполняется другим экземпляром Fari.") }
            if state.jobs[i].status != .done {
                guard state.jobs[i].status == .running else { throw QueueError("Задание уже остановлено.") }
                guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                    state.jobs[i].status = .failed
                    state.jobs[i].error = "В записи не обнаружена речь."
                    changed = true
                    return try state.jobs[i].view()
                }
                state.jobs[i].status = .done
                state.jobs[i].pendingText = text
                state.jobs[i].finishedAt = Date()
                // First checkpoint. A crash here recovers the finished text even if the input disappears.
                // Keep the state lock through the history commit so an external removal cannot race it.
                try write(state, to: directory.appendingPathComponent("jobs.json"))
            }
            if state.jobs[i].pendingText != nil { cleared = commit(&state.jobs[i]); changed = true }
            return try state.jobs[i].view()
        } afterSave: { if cleared { try? QueueReceipt.forget(id, in: history.url) } }
    }

    func transcript(id: UUID, preferStyled: Bool = false) throws -> String? {
        try withState { state, _ in
            let job = state.jobs[try Self.index(id, in: state)]
            guard job.status == .done else { return nil }
            if let pending = job.pendingText {
                if let entry = try? history.fetch(id: id) { return entry.text(preferStyled: preferStyled) }
                if (try? QueueReceipt.wasSaved(id, in: history.url)) == true { return nil }
                return pending
            }
            return try history.fetch(id: id)?.text(preferStyled: preferStyled)
        }
    }

    func remove(id: UUID) throws {
        let removal = try remove(ids: [id])
        if removal.keptRunning { throw QueueError("Сначала останови обработку файла.") }
        if removal.keptTranscript { throw QueueError("Текст оставлен в очереди, потому что история недоступна.") }
    }

    func remove(ids: Set<UUID>, stoppedID: UUID? = nil) throws -> QueueRemoval {
        var removed = Set<UUID>()
        var receipts = Set<UUID>()
        return try withState { state, changed in
            var keptRunning = false, keptTranscript = false
            for i in state.jobs.indices where ids.contains(state.jobs[i].id) {
                let id = state.jobs[i].id
                if state.jobs[i].status == .running {
                    // The local controller releases a live job only after draining its decoder.
                    // Without this instance's lease, a leftover running row is removable only
                    // when no other instance holds the queue's worker lock.
                    let stopped = worker >= 0 ? stoppedID == id : try workerAvailable()
                    guard stopped else { keptRunning = true; continue }
                }
                if state.jobs[i].pendingText != nil {
                    changed = true
                    guard commit(&state.jobs[i]) else { keptTranscript = true; continue }
                }
                if state.jobs[i].status == .done { receipts.insert(id) }
                removed.insert(id)
            }
            if !removed.isEmpty {
                state.jobs.removeAll { removed.contains($0.id) }
                changed = true
            }
            let snapshot = QueueSnapshot(jobs: try state.jobs.map { try $0.view() }, paused: state.paused)
            return QueueRemoval(snapshot: snapshot, keptRunning: keptRunning, keptTranscript: keptTranscript)
        } afterSave: {
            try? QueueReceipt.forget(receipts, in: history.url)
        }
    }

    private func commit(_ job: inout StoredJob) -> Bool {
        guard let text = job.pendingText else { return false }
        do {
            // Prepare the history schema via its owner. A small receipt marks the exact transaction
            // that creates the transcript, even if it is deleted before this JSON can be finalized.
            let existing = try history.fetch(id: job.id)
            if existing == nil, try !QueueReceipt.track(job.id, in: history.url) {
                try history.append(text: text, source: .file, modelID: job.modelID, displayName: job.url.lastPathComponent,
                                   id: job.id, at: job.finishedAt ?? job.enqueuedAt)
            }
            job.pendingText = nil; job.error = nil; job.status = .done
            return true
        } catch {
            job.status = .done
            job.error = "Текст готов и сохранен в очереди. Не удалось записать его в историю."
            return false
        }
    }

    private static func index(_ id: UUID, in state: StoredQueue) throws -> Int {
        guard let i = state.jobs.firstIndex(where: { $0.id == id }) else { throw QueueError("Этого задания уже нет в очереди.") }
        return i
    }

    private static func bookmark(_ url: URL) -> Data? {
        try? url.bookmarkData(options: [.minimalBookmark], includingResourceValuesForKeys: nil, relativeTo: nil)
    }

    private static func identity(_ url: URL) -> String? {
        QueueFileRevision(url)?.identity
    }

    private func withState<T>(_ body: (inout StoredQueue, inout Bool) throws -> T,
                              afterSave: () -> Void = {}) throws -> T {
        var changed = false
        let result = try mutex.withLock {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            guard let fd = try openLock(named: "state.lock", nonblocking: false) else { throw QueueError("Не удалось открыть очередь.") }
            defer { Darwin.close(fd) }
            // The state lock guarantees a staging file left after a crash is no longer in use.
            let staging = directory.appendingPathComponent(".jobs-write.tmp")
            if unlink(staging.path) != 0 && errno != ENOENT { throw posixError() }
            let url = directory.appendingPathComponent("jobs.json")
            var state: StoredQueue
            do { state = try JSONDecoder().decode(StoredQueue.self, from: Data(contentsOf: url)) }
            catch let error as CocoaError where error.code == .fileReadNoSuchFile { state = StoredQueue() }
            guard state.version == 1 else { throw QueueError("Для этой очереди требуется более новая версия Fari.") }
            let result = try body(&state, &changed)
            if changed { try write(state, to: url) }
            afterSave()
            return result
        }
        if changed { notify() }
        return result
    }

    private func openLock(named name: String, nonblocking: Bool) throws -> Int32? {
        let fd = Darwin.open(directory.appendingPathComponent(name).path, O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw posixError() }
        while flock(fd, LOCK_EX | (nonblocking ? LOCK_NB : 0)) != 0 {
            if errno == EINTR { continue }
            let busy = nonblocking && (errno == EWOULDBLOCK || errno == EAGAIN)
            let error = posixError(); Darwin.close(fd)
            if busy { return nil }; throw error
        }
        return fd
    }

    private func workerAvailable() throws -> Bool {
        guard let fd = try openLock(named: "worker.lock", nonblocking: true) else { return false }
        Darwin.close(fd)
        return true
    }

    private func write(_ state: StoredQueue, to url: URL) throws {
        let data = try JSONEncoder().encode(state)
        let temp = directory.appendingPathComponent(".jobs-write.tmp")
        let fd = Darwin.open(temp.path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw posixError() }
        defer { Darwin.close(fd); unlink(temp.path) }
        try data.withUnsafeBytes { bytes in
            var offset = 0
            while offset < bytes.count {
                let n = Darwin.write(fd, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
                if n < 0 && errno == EINTR { continue }
                guard n > 0 else { throw posixError() }
                offset += n
            }
        }
        guard fsync(fd) == 0, rename(temp.path, url.path) == 0 else { throw posixError() }
        let dir = Darwin.open(directory.path, O_RDONLY | O_CLOEXEC)
        if dir >= 0 { _ = fsync(dir); Darwin.close(dir) }
    }

    private func notify() {
        DistributedNotificationCenter.default().postNotificationName(.fariTranscriptionQueueChanged, object: nil,
                                                                    userInfo: nil, deliverImmediately: true)
    }
    private func posixError() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
}

// Receipts contain a UUID and a bit only and are discarded after the queue commits its history link.
private enum QueueReceipt {
    static func track(_ id: UUID, in url: URL) throws -> Bool {
        try database(url) { db in
            try execute(db, """
                CREATE TABLE IF NOT EXISTS fari_queue_commits (id TEXT PRIMARY KEY NOT NULL, saved INTEGER NOT NULL);
                CREATE TRIGGER IF NOT EXISTS fari_queue_history_insert AFTER INSERT ON transcripts
                BEGIN UPDATE fari_queue_commits SET saved=1 WHERE id=NEW.id; END;
                """)
            try statement(db, "INSERT OR IGNORE INTO fari_queue_commits (id,saved) VALUES (?,0)", id)
            return try statement(db, "SELECT saved FROM fari_queue_commits WHERE id=?", id)
        }
    }
    static func wasSaved(_ id: UUID, in url: URL) throws -> Bool {
        try database(url) { try statement($0, "SELECT saved FROM fari_queue_commits WHERE id=?", id) }
    }
    static func forget(_ id: UUID, in url: URL) throws {
        _ = try database(url) { try statement($0, "DELETE FROM fari_queue_commits WHERE id=?", id) }
    }

    static func forget(_ ids: Set<UUID>, in url: URL) throws {
        guard !ids.isEmpty else { return }
        try database(url) { db in
            try execute(db, "BEGIN IMMEDIATE")
            do {
                for id in ids { try statement(db, "DELETE FROM fari_queue_commits WHERE id=?", id) }
                try execute(db, "COMMIT")
            } catch {
                try? execute(db, "ROLLBACK")
                throw error
            }
        }
    }

    private static func database<T>(_ url: URL, body: (OpaquePointer) throws -> T) throws -> T {
        var pointer: OpaquePointer?
        let status = sqlite3_open_v2(url.path, &pointer, SQLITE_OPEN_READWRITE | SQLITE_OPEN_FULLMUTEX, nil)
        defer { if let pointer { sqlite3_close_v2(pointer) } }
        guard status == SQLITE_OK, let pointer else { throw QueueError("Недоступна база истории.") }
        sqlite3_busy_timeout(pointer, 5000)
        return try body(pointer)
    }

    private static func execute(_ db: OpaquePointer, _ sql: String) throws {
        guard sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK else { throw QueueError("Не удалось подготовить запись в историю.") }
    }

    @discardableResult
    private static func statement(_ db: OpaquePointer, _ sql: String, _ id: UUID) throws -> Bool {
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK, let stmt else { throw QueueError("Не удалось открыть запись очереди.") }
        defer { sqlite3_finalize(stmt) }
        return try id.uuidString.lowercased().withCString { text in
            guard sqlite3_bind_text(stmt, 1, text, -1, unsafeBitCast(-1, to: sqlite3_destructor_type.self)) == SQLITE_OK else { throw QueueError("Не удалось проверить задание.") }
            let code = sqlite3_step(stmt)
            if code == SQLITE_ROW { return sqlite3_column_int(stmt, 0) != 0 }
            guard code == SQLITE_DONE else { throw QueueError("Не удалось сохранить состояние очереди.") }
            return false
        }
    }
}
