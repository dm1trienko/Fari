import Darwin
import Foundation
import SQLite3

enum HistorySource: String, CaseIterable, Hashable, Sendable {
    case dictation, file, cli, mcp
}

struct TranscriptSegment: Codable, Hashable, Sendable {
    let start: TimeInterval
    let end: TimeInterval
    let text: String
    let speaker: Int?

    init(start: TimeInterval, end: TimeInterval, text: String, speaker: Int? = nil) {
        self.start = start
        self.end = end
        self.text = text
        self.speaker = speaker
    }
}

struct TranscriptEntry: Identifiable, Hashable, Sendable {
    let id: UUID
    let timestamp: Date
    let source: HistorySource
    let modelID: String
    let displayName: String?
    let text: String
    let styledText: String?
    let styleName: String?
    let hasTimecodes: Bool
    var dictationState: DictationState?
    var pendingAudio = false
    var temporaryAudio = false

    init(id: UUID, timestamp: Date, source: HistorySource, modelID: String, displayName: String?, text: String,
         styledText: String? = nil, styleName: String? = nil, hasTimecodes: Bool = false) {
        self.id = id
        self.timestamp = timestamp
        self.source = source
        self.modelID = modelID
        self.displayName = displayName
        self.text = text
        self.styledText = styledText
        self.styleName = styleName
        self.hasTimecodes = hasTimecodes
    }

    func text(preferStyled: Bool) -> String { preferStyled ? (styledText ?? text) : text }
}

struct TranscriptSummary: Identifiable, Hashable, Sendable {
    let id: UUID
    let timestamp: Date
    let source: HistorySource
    let modelID: String
    let displayName: String?
    let preview: String
    var dictationState: DictationState?
    var pendingAudio = false
}

extension Notification.Name {
    static let fariTranscriptHistoryChanged = Notification.Name("app.fari.transcript-history.changed")
}

private struct HistoryError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

// A connection lasts for one operation. GUI, CLI and MCP can use this value from any queue or process.
struct TranscriptHistory: Sendable {
    static let shared = TranscriptHistory(url: defaultURL)
    static let defaultURL: URL = {
        let files = FileManager.default
        let support = files.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? files.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support", isDirectory: true)
        return support.appendingPathComponent("Fari/history.sqlite3", isDirectory: false)
    }()

    let url: URL
    init(url: URL) { self.url = url }

    @discardableResult
    func append(text: String, source: HistorySource, modelID: String, displayName: String? = nil,
                id: UUID = UUID(), at timestamp: Date = Date()) throws -> TranscriptEntry {
        try append(text: text, source: source, modelID: modelID, displayName: displayName,
                   id: id, at: timestamp, clearingLiveDraft: false)
    }

    var recordingsDirectory: URL { url.deletingLastPathComponent().appendingPathComponent("Recordings", isDirectory: true) }

    func recordingURL(id: UUID) -> URL? {
        let file = DictationAudio.url(id: id, directory: recordingsDirectory)
        var info = stat()
        guard lstat(file.path, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              info.st_uid == geteuid(), info.st_size > 44 else { return nil }
        return file
    }

    func completeLiveDraft(id: UUID, text: String, modelID: String, at timestamp: Date,
                           state: DictationState? = nil, pending: Bool = false, temporary: Bool = false) throws {
        _ = try append(text: text, source: .dictation, modelID: modelID, displayName: nil,
                       id: id, at: timestamp, clearingLiveDraft: true, state: state, pending: pending, temporary: temporary)
    }

    func saveStyle(id: UUID, text: String, styleName: String) throws {
        let name = styleName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, text.unicodeScalars.contains(where: { !CharacterSet.whitespacesAndNewlines.contains($0) }) else {
            throw HistoryError("Для сохранения нужны обработанный текст и название стиля.")
        }
        let db = try HistoryDatabase(url: url)
        let changed = try db.transaction {
            let update = try db.prepare("""
                UPDATE transcripts SET styled_text = ?1, style_name = ?2
                WHERE id = ?3 AND (styled_text IS NOT ?1 OR style_name IS NOT ?2)
                """)
            try update.bind(text, at: 1)
            try update.bind(name, at: 2)
            try update.bind(id.uuidString.lowercased(), at: 3)
            try Task.checkCancellation()
            try update.finish()
            if db.changes > 0 { return true }
            let exists = try db.prepare("SELECT 1 FROM transcripts WHERE id = ?")
            try exists.bind(id.uuidString.lowercased(), at: 1)
            guard try exists.next() else { throw HistoryError("Этой расшифровки больше нет в истории.") }
            return false
        }
        if changed { notify() }
    }

    func hasTimecodes(id: UUID) throws -> Bool {
        let db = try HistoryDatabase(url: url)
        let statement = try db.prepare("SELECT 1 FROM transcripts WHERE id = ? AND timecodes IS NOT NULL")
        try statement.bind(id.uuidString.lowercased(), at: 1)
        return try statement.next()
    }

    func timecodes(id: UUID) throws -> [TranscriptSegment] {
        let db = try HistoryDatabase(url: url)
        let statement = try db.prepare("SELECT timecodes FROM transcripts WHERE id = ?")
        try statement.bind(id.uuidString.lowercased(), at: 1)
        guard try statement.next(), let data = statement.data(0) else { return [] }
        return try JSONDecoder().decode([TranscriptSegment].self, from: data)
    }

    func saveTimecodes(id: UUID, sourceText: String, segments: [TranscriptSegment], identifyingSpeakers: Bool = false) throws {
        guard !segments.isEmpty else { throw HistoryError("Не удалось найти речь с таймкодами.") }
        if identifyingSpeakers && !segments.contains(where: { $0.speaker != nil }) {
            throw HistoryError("Не удалось уверенно определить говорящих в этой записи.")
        }
        var previousEnd: TimeInterval = 0
        for segment in segments {
            guard segment.start.isFinite, segment.end.isFinite, segment.start >= previousEnd, segment.end > segment.start,
                  segment.speaker.map({ $0 > 0 }) ?? true,
                  segment.text.unicodeScalars.contains(where: { !CharacterSet.whitespacesAndNewlines.contains($0) }) else {
                throw HistoryError("В таймкодах есть неверный интервал или пустая реплика.")
            }
            previousEnd = segment.end
        }
        let data = try JSONEncoder().encode(segments)
        let db = try HistoryDatabase(url: url)
        let changed = try db.transaction {
            let update = try db.prepare("""
                UPDATE transcripts SET timecodes = ?1 WHERE id = ?2 AND source = 'file' AND text = ?3
                  AND (timecodes IS NULL OR (?4 AND timecodes IS NOT ?1))
                """)
            try update.bind(data, at: 1)
            try update.bind(id.uuidString.lowercased(), at: 2)
            try update.bind(sourceText, at: 3)
            try update.bind(Int64(identifyingSpeakers ? 1 : 0), at: 4)
            try Task.checkCancellation()
            try update.finish()
            if db.changes > 0 { return true }
            let existing = try db.prepare("SELECT 1 FROM transcripts WHERE id = ? AND source = 'file' AND text = ? AND timecodes IS NOT NULL")
            try existing.bind(id.uuidString.lowercased(), at: 1)
            try existing.bind(sourceText, at: 2)
            guard try existing.next() else { throw HistoryError("Исходная расшифровка изменилась или удалена.") }
            return false
        }
        if changed { notify() }
    }

    private func append(text: String, source: HistorySource, modelID: String, displayName: String?,
                        id: UUID, at timestamp: Date, clearingLiveDraft: Bool, state: DictationState? = nil,
                        pending: Bool = false, temporary: Bool = false) throws -> TranscriptEntry {
        guard text.unicodeScalars.contains(where: { !CharacterSet.whitespacesAndNewlines.contains($0) })
                || (clearingLiveDraft && recordingURL(id: id) != nil),
              !modelID.isEmpty, timestamp.timeIntervalSince1970.isFinite else {
            throw HistoryError("Для сохранения нужны текст, модель и время расшифровки.")
        }
        let entry = TranscriptEntry(id: id, timestamp: timestamp, source: source, modelID: modelID,
                                    displayName: Self.basename(displayName), text: text)
        let db = try HistoryDatabase(url: url)
        if clearingLiveDraft { try db.prepareLiveDrafts() }
        let (saved, changed): (TranscriptEntry, Bool) = try db.transaction {
            let insert = try db.prepare("""
                INSERT INTO transcripts (id, timestamp, source, model_id, display_name, text, dictation_state, pending_audio, temporary_audio)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?) ON CONFLICT(id) DO NOTHING
                """)
            try insert.bind(id.uuidString.lowercased(), at: 1)
            try insert.bind(timestamp.timeIntervalSince1970, at: 2)
            try insert.bind(source.rawValue, at: 3)
            try insert.bind(modelID, at: 4)
            try insert.bind(entry.displayName, at: 5)
            try insert.bind(text, at: 6)
            try insert.bind(state?.rawValue, at: 7)
            try insert.bind(Int64(pending ? 1 : 0), at: 8)
            try insert.bind(Int64(temporary ? 1 : 0), at: 9)
            try insert.finish()
            let inserted = db.changes > 0
            if clearingLiveDraft { try db.removeLiveDraft(id.uuidString.lowercased()) }
            if inserted { return (entry, true) }
            // Retrying the same completion is safe. A different transcript cannot replace an existing ID.
            guard let existing = try fetch(id: id, in: db), existing.source == source,
                  existing.modelID == modelID, existing.displayName == entry.displayName, existing.text == text else {
                throw HistoryError("Этот идентификатор уже принадлежит другой расшифровке.")
            }
            return (existing, false)
        }
        if changed { notify() }
        return saved
    }

    func saveLiveDraft(id: UUID, text: String, modelID: String, startedAt: Date,
                       ownerPID: Int32, ownerStarted: Int64, temporary: Bool = false) throws {
        let db = try HistoryDatabase(url: url)
        try db.prepareLiveDrafts()
        let write = try db.prepare("""
            INSERT INTO live_transcript_drafts (id, timestamp, model_id, text, owner_pid, owner_start, temporary_audio)
            VALUES (?, ?, ?, ?, ?, ?, ?) ON CONFLICT(id) DO UPDATE SET text = excluded.text
            """)
        try write.bind(id.uuidString.lowercased(), at: 1)
        try write.bind(startedAt.timeIntervalSince1970, at: 2)
        try write.bind(modelID, at: 3)
        try write.bind(text, at: 4)
        try write.bind(Int64(ownerPID), at: 5)
        try write.bind(ownerStarted, at: 6)
        try write.bind(Int64(temporary ? 1 : 0), at: 7)
        try write.finish()
    }

    func discardLiveDraft(id: UUID) throws {
        let db = try HistoryDatabase(url: url)
        try db.prepareLiveDrafts()
        try db.removeLiveDraft(id.uuidString.lowercased())
    }

    func restoreLiveDrafts(ownerIsRunning: (Int32, Int64) -> Bool) throws {
        let db = try HistoryDatabase(url: url)
        try db.prepareLiveDrafts()
        let restored: Bool = try db.transaction {
            let drafts = try db.prepare("SELECT id, owner_pid, owner_start FROM live_transcript_drafts")
            var abandoned: [String] = []
            while try drafts.next() {
                guard let id = drafts.string(0) else { continue }
                let pid = sqlite3_column_int(drafts.handle, 1)
                let started = sqlite3_column_int64(drafts.handle, 2)
                if !ownerIsRunning(pid, started) { abandoned.append(id) }
            }
            var inserted = false
            for key in abandoned {
                guard let id = UUID(uuidString: key) else { continue }
                let audio: Bool
                do { audio = try DictationAudio.repair(id: id, directory: recordingsDirectory) }
                catch let error as POSIXError where error.code == .EWOULDBLOCK { continue }
                catch { audio = recordingURL(id: id) != nil }
                let insert = try db.prepare("""
                    INSERT INTO transcripts (id, timestamp, source, model_id, display_name, text, dictation_state, pending_audio, temporary_audio)
                    SELECT id, timestamp, 'dictation', model_id, NULL, text, 'interrupted', ?2, temporary_audio
                    FROM live_transcript_drafts WHERE id = ?1 AND (length(text) > 0 OR ?2) ON CONFLICT(id) DO NOTHING
                    """)
                try insert.bind(key, at: 1)
                try insert.bind(Int64(audio ? 1 : 0), at: 2)
                try insert.finish()
                inserted = inserted || db.changes > 0
                try db.removeLiveDraft(key)
            }
            return inserted
        }
        if restored { notify() }
        try reconcileRecordings(in: db)
    }

    // A kill can fall between the first audio packet and the first SQLite transaction,
    // or between a durable transcript commit and unlinking its temporary audio.
    private func reconcileRecordings(in db: HistoryDatabase) throws {
        let files = FileManager.default
        guard files.fileExists(atPath: recordingsDirectory.path) else { return }
        let urls = try files.contentsOfDirectory(at: recordingsDirectory, includingPropertiesForKeys: [.creationDateKey])
        for file in urls where file.pathExtension == "wav" {
            guard let id = UUID(uuidString: file.deletingPathExtension().lastPathComponent),
                  file.lastPathComponent == id.uuidString.lowercased() + ".wav" else { continue }
            let key = id.uuidString.lowercased()
            let restored = try db.transaction { () -> Bool in
                let draft = try db.prepare("SELECT 1 FROM live_transcript_drafts WHERE id = ?")
                try draft.bind(key, at: 1)
                if try draft.next() { return false }
                let saved = try db.prepare("SELECT temporary_audio, pending_audio FROM transcripts WHERE id = ?")
                try saved.bind(key, at: 1)
                if try saved.next() {
                    if sqlite3_column_int(saved.handle, 0) != 0 && sqlite3_column_int(saved.handle, 1) == 0 {
                        try files.removeItem(at: file)
                    }
                    return false
                }
                let date = (try? file.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? Date()
                // repair takes a nonblocking file lock, so it leaves other Fari sessions alone.
                guard (try? DictationAudio.repair(id: id, directory: recordingsDirectory)) == true else { return false }
                let info = DictationAudio.recoveryInfo(at: file)
                let insert = try db.prepare("""
                    INSERT INTO transcripts (id, timestamp, source, model_id, text, dictation_state, pending_audio, temporary_audio)
                    VALUES (?, ?, 'dictation', ?, '', 'interrupted', 1, ?)
                    """)
                try insert.bind(key, at: 1)
                try insert.bind(date.timeIntervalSince1970, at: 2)
                try insert.bind(info?.modelID ?? "tiny", at: 3)
                try insert.bind(Int64(info?.temporary == true ? 1 : 0), at: 4)
                try insert.finish()
                return true
            }
            if restored { notify() }
        }
    }

    func pendingDictations() throws -> [TranscriptEntry] {
        let db = try HistoryDatabase(url: url)
        let statement = try db.prepare("""
            SELECT id, timestamp, source, model_id, display_name, '', NULL, NULL, 0,
                   dictation_state, pending_audio, temporary_audio FROM transcripts
            WHERE source = 'dictation' AND pending_audio = 1 ORDER BY timestamp
            """)
        var rows = [TranscriptEntry]()
        while try statement.next() { rows.append(try statement.entry()) }
        return rows
    }

    func finishDeferred(id: UUID, text: String, modelID: String) throws {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw HistoryError("Не удалось распознать речь.")
        }
        let db = try HistoryDatabase(url: url)
        let temporary = try db.transaction {
            guard let row = try fetch(id: id, in: db), row.source == .dictation, row.pendingAudio else {
                throw HistoryError("Эта запись уже обработана или удалена.")
            }
            guard row.text.count < 150 || text.count * 2 >= row.text.count else {
                throw HistoryError("Новая расшифровка заметно короче черновика. Звук и черновик сохранены. Попробуй другую модель.")
            }
            let update = try db.prepare("""
                UPDATE transcripts SET text = ?, model_id = ?, pending_audio = 0, styled_text = NULL, style_name = NULL
                WHERE id = ? AND pending_audio = 1
                """)
            try update.bind(text, at: 1)
            try update.bind(modelID, at: 2)
            try update.bind(id.uuidString.lowercased(), at: 3)
            try update.finish()
            return row.temporaryAudio
        }
        defer { notify() }
        if temporary, let file = recordingURL(id: id) { try FileManager.default.removeItem(at: file) }
    }

    func page(query: String = "", limit: Int = 50, before: TranscriptSummary? = nil) throws -> [TranscriptSummary] {
        let db = try HistoryDatabase(url: url)
        var predicates = [String]()
        if !query.isEmpty { predicates.append(Self.searchPredicate) }
        if before != nil { predicates.append("(timestamp, id) < (?, ?)") }
        let whereClause = predicates.isEmpty ? "" : " WHERE " + predicates.joined(separator: " AND ")
        let statement = try db.prepare("SELECT id, timestamp, source, model_id, display_name, substr(COALESCE(styled_text, text), 1, 180), dictation_state, pending_audio FROM transcripts" +
                                       whereClause + " ORDER BY timestamp DESC, id DESC LIMIT ?")
        var parameter: Int32 = 1
        if !query.isEmpty { try statement.bind(query, at: parameter); parameter += 1 }
        if let before {
            try statement.bind(before.timestamp.timeIntervalSince1970, at: parameter)
            try statement.bind(before.id.uuidString.lowercased(), at: parameter + 1)
            parameter += 2
        }
        try statement.bind(Int64(min(200, max(0, limit))), at: parameter)
        var rows = [TranscriptSummary]()
        while try statement.next() {
            let row = try statement.entry(includingStyle: false)
            rows.append(TranscriptSummary(id: row.id, timestamp: row.timestamp, source: row.source, modelID: row.modelID,
                                          displayName: row.displayName, preview: row.text,
                                          dictationState: row.dictationState, pendingAudio: row.pendingAudio))
        }
        return rows
    }

    func list(query: String = "", limit: Int = 50, offset: Int = 0) throws -> [TranscriptEntry] {
        let db = try HistoryDatabase(url: url)
        let filter = query.isEmpty ? "" : " WHERE " + Self.searchPredicate
        let statement = try db.prepare("SELECT id, timestamp, source, model_id, display_name, text, styled_text, style_name, timecodes IS NOT NULL, dictation_state, pending_audio, temporary_audio FROM transcripts" +
                                       filter + " ORDER BY timestamp DESC, id DESC LIMIT ? OFFSET ?")
        if !query.isEmpty { try statement.bind(query, at: 1) }
        let first: Int32 = query.isEmpty ? 1 : 2
        try statement.bind(Int64(min(100, max(0, limit))), at: first)
        try statement.bind(Int64(max(0, offset)), at: first + 1)
        var rows = [TranscriptEntry]()
        while try statement.next() { rows.append(try statement.entry()) }
        return rows
    }

    func fetch(id: UUID) throws -> TranscriptEntry? { try fetch(id: id, in: HistoryDatabase(url: url)) }

    private func fetch(id: UUID, in db: HistoryDatabase) throws -> TranscriptEntry? {
        let statement = try db.prepare("SELECT id, timestamp, source, model_id, display_name, text, styled_text, style_name, timecodes IS NOT NULL, dictation_state, pending_audio, temporary_audio FROM transcripts WHERE id = ?")
        try statement.bind(id.uuidString.lowercased(), at: 1)
        return try statement.next() ? statement.entry() : nil
    }

    @discardableResult
    func delete(id: UUID) throws -> Bool {
        let db = try HistoryDatabase(url: url)
        let removed = try db.transaction {
            guard let row = try fetch(id: id, in: db) else { return false }
            let statement = try db.prepare("DELETE FROM transcripts WHERE id = ?")
            try statement.bind(id.uuidString.lowercased(), at: 1)
            try statement.finish()
            if row.source == .dictation, let file = recordingURL(id: id) {
                try FileManager.default.removeItem(at: file)
            }
            return db.changes > 0
        }
        if removed { notify() }
        return removed
    }

    // SQLite's built-in NOCASE compares ASCII only. fari_contains performs a literal Unicode search,
    // so percent signs, underscores and backslashes have their ordinary meanings.
    private static let searchPredicate = "(fari_contains(text, ?1) OR fari_contains(styled_text, ?1) OR fari_contains(display_name, ?1))"

    private static func basename(_ value: String?) -> String? {
        guard var value, !value.isEmpty else { return nil }
        if value.hasPrefix("file:"), let file = URL(string: value), file.isFileURL { value = file.path }
        let component = value.replacingOccurrences(of: "\\", with: "/").split(separator: "/").last.map(String.init)
        guard let component, !component.isEmpty, component != ".", component != ".." else { return nil }
        return component
    }

    private func notify() {
        DistributedNotificationCenter.default().postNotificationName(.fariTranscriptHistoryChanged, object: nil,
                                                                    userInfo: nil, deliverImmediately: true)
    }
}

private let transientText = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

private final class HistoryDatabase {
    private static let creationLock = NSLock()
    private let handle: OpaquePointer
    var changes: Int32 { sqlite3_changes(handle) }

    init(url: URL) throws {
        guard url.isFileURL else { throw HistoryError("Для истории нужен локальный файл.") }
        try Self.creationLock.withLock { try Self.createPrivateFile(url) }
        var database: OpaquePointer?
        let flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_FULLMUTEX | SQLITE_OPEN_NOFOLLOW
        // macOS aliases /var to /private/var. Resolve parent directories while continuing to
        // reject a symlink at the database itself.
        guard let parent = realpath(url.deletingLastPathComponent().path, nil) else {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .ENOENT)
        }
        defer { free(parent) }
        let path = String(cString: parent) + "/" + url.lastPathComponent
        let code = sqlite3_open_v2(path, &database, flags, nil)
        guard code == SQLITE_OK, let database else {
            let message = database.map { String(cString: sqlite3_errmsg($0)) } ?? "SQLite \(code)"
            if let database { sqlite3_close(database) }
            throw HistoryError("Не удалось открыть историю. \(message)")
        }
        handle = database
        try check(sqlite3_busy_timeout(database, 5000))
        try installSearchFunction()
        let version = try schemaVersion()
        if version == 0 { try initializeSchema() }
        else if version != 1 { throw HistoryError("Эта история создана более новой версией Fari.") }
        try ensureOptionalColumns()
        try execute("PRAGMA synchronous=FULL")
        try execute("PRAGMA secure_delete=ON")
    }

    deinit { sqlite3_close_v2(handle) }

    private static func createPrivateFile(_ url: URL) throws {
        let files = FileManager.default
        let directory = url.deletingLastPathComponent()
        try files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        // Closing any unrelated descriptor for an already-open SQLite file can drop POSIX locks
        // held by another connection in this process. Only open a file descriptor when creating it.
        let fd = Darwin.open(url.path, O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, 0o600)
        if fd >= 0 { Darwin.close(fd); return }
        guard errno == EEXIST else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        var info = stat()
        guard lstat(url.path, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_uid == geteuid() else {
            throw HistoryError("История должна быть обычным файлом текущего пользователя.")
        }
        if info.st_mode & 0o777 != 0o600, fchmodat(AT_FDCWD, url.path, 0o600, AT_SYMLINK_NOFOLLOW) != 0 {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EACCES)
        }
    }

    // Only the first opener creates the schema. BEGIN IMMEDIATE serializes two simultaneous first launches.
    private func initializeSchema() throws {
        for attempt in 0..<4 {
            let code = sqlite3_exec(handle, "PRAGMA journal_mode=WAL", nil, nil, nil)
            if code == SQLITE_OK { break }
            if (code == SQLITE_BUSY || code == SQLITE_LOCKED) && attempt < 3 {
                Thread.sleep(forTimeInterval: 0.025 * Double(attempt + 1))
            } else { try check(code) }
        }
        try transaction {
            let current = try schemaVersion()
            if current == 1 { return }
            guard current == 0 else { throw HistoryError("Эта история создана более новой версией Fari.") }
            try execute("""
                CREATE TABLE transcripts (
                    id TEXT PRIMARY KEY NOT NULL,
                    timestamp REAL NOT NULL,
                    source TEXT NOT NULL,
                    model_id TEXT NOT NULL,
                    display_name TEXT,
                    text TEXT NOT NULL,
                    styled_text TEXT,
                    style_name TEXT,
                    timecodes BLOB
                );
                CREATE INDEX transcripts_chronological ON transcripts(timestamp DESC, id DESC);
                PRAGMA user_version=1;
                """)
        }
    }

    // These optional columns are additive. Older Fari versions sharing this database still
    // understand schema 1 and read or insert the original text using explicit column names.
    private func ensureOptionalColumns() throws {
        func columns() throws -> Set<String> {
            let query = try prepare("SELECT name FROM pragma_table_info('transcripts') WHERE name IN ('styled_text', 'style_name', 'timecodes', 'dictation_state', 'pending_audio', 'temporary_audio')")
            var found = Set<String>()
            while try query.next() { if let name = query.string(0) { found.insert(name) } }
            return found
        }
        guard try columns().count < 6 else { return }
        try transaction {
            let found = try columns()
            if !found.contains("styled_text") { try execute("ALTER TABLE transcripts ADD COLUMN styled_text TEXT") }
            if !found.contains("style_name") { try execute("ALTER TABLE transcripts ADD COLUMN style_name TEXT") }
            if !found.contains("dictation_state") { try execute("ALTER TABLE transcripts ADD COLUMN dictation_state TEXT") }
            if !found.contains("pending_audio") { try execute("ALTER TABLE transcripts ADD COLUMN pending_audio INTEGER NOT NULL DEFAULT 0") }
            if !found.contains("temporary_audio") { try execute("ALTER TABLE transcripts ADD COLUMN temporary_audio INTEGER NOT NULL DEFAULT 0") }
            if !found.contains("timecodes") { try execute("ALTER TABLE transcripts ADD COLUMN timecodes BLOB") }
        }
    }

    private func schemaVersion() throws -> Int32 {
        let statement = try prepare("PRAGMA user_version")
        guard try statement.next() else { throw HistoryError("SQLite не вернул версию истории.") }
        return sqlite3_column_int(statement.handle, 0)
    }

    private func installSearchFunction() throws {
        let result = sqlite3_create_function_v2(handle, "fari_contains", 2, SQLITE_UTF8 | SQLITE_DETERMINISTIC,
                                                nil, { context, count, values in
            guard count == 2, let values,
                  let haystack = sqliteValueText(values[0]), let needle = sqliteValueText(values[1]) else {
                sqlite3_result_int(context, 0); return
            }
            let found = haystack.range(of: needle, options: [.caseInsensitive, .diacriticInsensitive]) != nil
            sqlite3_result_int(context, found ? 1 : 0)
        }, nil, nil, nil)
        try check(result)
    }

    func transaction<T>(_ block: () throws -> T) throws -> T {
        try execute("BEGIN IMMEDIATE")
        do { let value = try block(); try execute("COMMIT"); return value }
        catch { try? execute("ROLLBACK"); throw error }
    }

    func prepare(_ sql: String) throws -> HistoryStatement {
        var statement: OpaquePointer?
        try check(sqlite3_prepare_v2(handle, sql, -1, &statement, nil))
        guard let statement else { throw HistoryError("Не удалось подготовить запрос истории.") }
        return HistoryStatement(database: self, handle: statement)
    }

    func prepareLiveDrafts() throws {
        try execute("""
            PRAGMA fullfsync=ON;
            CREATE TABLE IF NOT EXISTS live_transcript_drafts (
                id TEXT PRIMARY KEY NOT NULL,
                timestamp REAL NOT NULL,
                model_id TEXT NOT NULL,
                text TEXT NOT NULL,
                owner_pid INTEGER NOT NULL,
                owner_start INTEGER NOT NULL,
                temporary_audio INTEGER NOT NULL DEFAULT 0
            )
            """)
        func needsMode() throws -> Bool {
            let query = try prepare("SELECT 1 FROM pragma_table_info('live_transcript_drafts') WHERE name = 'temporary_audio'")
            return try !query.next()
        }
        if try needsMode() {
            try transaction {
                if try needsMode() { try execute("ALTER TABLE live_transcript_drafts ADD COLUMN temporary_audio INTEGER NOT NULL DEFAULT 0") }
            }
        }
    }

    func removeLiveDraft(_ id: String) throws {
        let remove = try prepare("DELETE FROM live_transcript_drafts WHERE id = ?")
        try remove.bind(id, at: 1)
        try remove.finish()
    }

    private func execute(_ sql: String) throws { try check(sqlite3_exec(handle, sql, nil, nil, nil)) }
    func check(_ code: Int32) throws {
        guard code == SQLITE_OK else { throw HistoryError("Ошибка истории SQLite \(code). \(String(cString: sqlite3_errmsg(handle)))") }
    }
}

private func sqliteValueText(_ cell: OpaquePointer?) -> String? {
    guard let cell, sqlite3_value_type(cell) != SQLITE_NULL, let pointer = sqlite3_value_text(cell) else { return nil }
    return String(decoding: UnsafeBufferPointer(start: pointer, count: Int(sqlite3_value_bytes(cell))), as: UTF8.self)
}

private final class HistoryStatement {
    private let database: HistoryDatabase
    let handle: OpaquePointer
    init(database: HistoryDatabase, handle: OpaquePointer) { self.database = database; self.handle = handle }
    deinit { sqlite3_finalize(handle) }

    func bind(_ text: String?, at index: Int32) throws {
        guard let text else { try database.check(sqlite3_bind_null(handle, index)); return }
        let size = text.utf8.count
        guard size <= Int(Int32.max) else { throw HistoryError("Текст слишком велик для SQLite.") }
        try text.withCString { try database.check(sqlite3_bind_text(handle, index, $0, Int32(size), transientText)) }
    }
    func bind(_ data: Data, at index: Int32) throws {
        try data.withUnsafeBytes { bytes in
            try database.check(sqlite3_bind_blob64(handle, index, bytes.baseAddress, UInt64(bytes.count), transientText))
        }
    }
    func data(_ index: Int32) -> Data? {
        guard let bytes = sqlite3_column_blob(handle, index) else { return nil }
        return Data(bytes: bytes, count: Int(sqlite3_column_bytes(handle, index)))
    }
    func bind(_ value: Double, at index: Int32) throws { try database.check(sqlite3_bind_double(handle, index, value)) }
    func bind(_ value: Int64, at index: Int32) throws { try database.check(sqlite3_bind_int64(handle, index, value)) }
    func next() throws -> Bool {
        let result = sqlite3_step(handle)
        if result == SQLITE_ROW { return true }
        if result == SQLITE_DONE { return false }
        try database.check(result)
        return false
    }
    func finish() throws {
        guard try !next() else { throw HistoryError("Неожиданный результат операции с историей.") }
    }

    func entry(includingStyle: Bool = true) throws -> TranscriptEntry {
        guard let id = string(0).flatMap(UUID.init(uuidString:)), let code = string(2), let source = HistorySource(rawValue: code),
              let modelID = string(3), let text = string(5) else { throw HistoryError("Повреждена запись истории.") }
        var result = TranscriptEntry(id: id, timestamp: Date(timeIntervalSince1970: sqlite3_column_double(handle, 1)),
                               source: source, modelID: modelID, displayName: string(4), text: text,
                               styledText: includingStyle ? string(6) : nil, styleName: includingStyle ? string(7) : nil,
                               hasTimecodes: includingStyle && sqlite3_column_int(handle, 8) != 0)
        result.dictationState = string(includingStyle ? 9 : 6).flatMap(DictationState.init(rawValue:))
        result.pendingAudio = sqlite3_column_int(handle, includingStyle ? 10 : 7) != 0
        result.temporaryAudio = includingStyle && sqlite3_column_int(handle, 11) != 0
        return result
    }
    func string(_ index: Int32) -> String? {
        guard sqlite3_column_type(handle, index) != SQLITE_NULL, let pointer = sqlite3_column_text(handle, index) else { return nil }
        return String(decoding: UnsafeBufferPointer(start: pointer, count: Int(sqlite3_column_bytes(handle, index))), as: UTF8.self)
    }
}
