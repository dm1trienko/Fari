import Darwin
import Foundation

@MainActor
final class LiveTranscriptRecovery {
    private struct Session {
        let id: UUID
        let modelID: String
        let startedAt: Date
        var latestText: String?
        var savedText: String?
        var nextWriteAt: TimeInterval = 0
        var writing = false
        let audio: DictationAudio?
        let temporary: Bool
    }

    private let history: TranscriptHistory
    private let queue: DispatchQueue
    private let ownerPID = getpid()
    private let ownerStarted = startTime(for: getpid())
    private let writeInterval: TimeInterval = 0.8
    private var session: Session?
    private var scheduledWrite: Task<Void, Never>?

    init(history: TranscriptHistory, queue: DispatchQueue) {
        self.history = history
        self.queue = queue
    }

    struct Outcome: Sendable {
        let saved: Bool
        let pending: Bool
        let warning: String?
    }

    var latestText: String? { session?.latestText }

    func restoreAtLaunch(completion: @escaping @MainActor (String?) -> Void = { _ in }) {
        queue.async { [history] in
            do {
                // A second Fari instance may share this database with a recording in progress.
                try history.restoreLiveDrafts { pid, started in Self.startTime(for: pid) == started }
                Task { @MainActor in completion(nil) }
            } catch {
                Task { @MainActor in completion(error.localizedDescription) }
            }
        }
    }

    func begin(id: UUID, modelID: String, audio: DictationAudio? = nil, temporary: Bool = false) {
        let startedAt = Date()
        audio?.remember(modelID: modelID, temporary: temporary)
        session = Session(id: id, modelID: modelID, startedAt: startedAt, audio: audio, temporary: temporary)
        // Register the recording even before the first word. The engine may never start.
        if audio != nil, let ownerStarted {
            queue.async { [history, ownerPID] in
                try? history.saveLiveDraft(id: id, text: "", modelID: modelID, startedAt: startedAt,
                                           ownerPID: ownerPID, ownerStarted: ownerStarted, temporary: temporary)
            }
        }
    }

    func update(_ text: String, id: UUID) {
        guard session?.id == id else { return }
        let text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, text != session?.latestText else { return }
        session?.latestText = text
        scheduleWrite()
    }

    /// One finalization path for normal stop, Escape, engine failure, sleep and quit.
    /// The caller closes the capture gate before entering here. All database work is
    /// serialized with the live snapshots and the optional style pass.
    func complete(id: UUID, final: String?, state: DictationState?, needsRetry: Bool,
                  completion: @escaping @MainActor (Outcome) -> Void) {
        guard let session, session.id == id else { return }
        scheduledWrite?.cancel()
        scheduledWrite = nil
        self.session = nil
        let recognized = final?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let text = recognized.isEmpty ? session.latestText ?? "" : recognized
        let stopped = Date()
        queue.async { [history] in
            var hasAudio = false
            var warning: String?
            if let audio = session.audio {
                do { hasAudio = try audio.finish() }
                catch {
                    hasAudio = (try? DictationAudio.repair(id: id, directory: history.recordingsDirectory)) == true
                    warning = hasAudio ? "Сохранилась только часть аудио" : "Не удалось сохранить аудио"
                }
            }
            // A truncated audio prefix cannot supersede a longer partial transcript.
            let incomplete = warning != nil && !text.isEmpty && (needsRetry || recognized.isEmpty)
            let pending = hasAudio && !incomplete && (needsRetry || recognized.isEmpty)
            let saved = hasAudio || !text.isEmpty
            do {
                if saved {
                    try history.completeLiveDraft(id: id, text: text, modelID: session.modelID, at: stopped,
                                                  state: state, pending: pending, temporary: session.temporary && !incomplete)
                    // Never delete the only copy before SQLite has committed the original.
                    if session.temporary && hasAudio && !pending && !incomplete, let url = history.recordingURL(id: id) {
                        do { try FileManager.default.removeItem(at: url) }
                        catch { warning = "Не удалось удалить временный звук" }
                    }
                } else {
                    try history.discardLiveDraft(id: id)
                }
                let result = Outcome(saved: saved, pending: pending, warning: warning)
                Task { @MainActor in completion(result) }
            } catch {
                let result = Outcome(saved: false, pending: false, warning: "Не удалось сохранить в истории")
                Task { @MainActor in completion(result) }
            }
        }
    }

    private func scheduleWrite() {
        guard let session, let ownerStarted, let text = session.latestText,
              text != session.savedText, !session.writing, scheduledWrite == nil else { return }

        let delay = session.nextWriteAt - ProcessInfo.processInfo.systemUptime
        if delay > 0 {
            scheduledWrite = Task { [weak self] in
                try? await Task.sleep(for: .seconds(delay))
                guard !Task.isCancelled, let self else { return }
                self.scheduledWrite = nil
                self.scheduleWrite()
            }
            return
        }

        self.session?.writing = true
        queue.async { [weak self, history, ownerPID] in
            let saved = (try? history.saveLiveDraft(id: session.id, text: text,
                                                    modelID: session.modelID, startedAt: session.startedAt,
                                                    ownerPID: ownerPID, ownerStarted: ownerStarted,
                                                    temporary: session.temporary)) != nil
            Task { @MainActor [weak self] in
                self?.writeFinished(id: session.id, text: text, saved: saved)
            }
        }
    }

    private func writeFinished(id: UUID, text: String, saved: Bool) {
        guard session?.id == id else { return }
        session?.writing = false
        if saved { session?.savedText = text }
        session?.nextWriteAt = ProcessInfo.processInfo.systemUptime + writeInterval
        scheduleWrite()
    }

    private nonisolated static func startTime(for pid: Int32) -> Int64? {
        guard pid > 0 else { return nil }
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size else { return nil }
        return Int64(info.pbi_start_tvsec) * 1_000_000 + Int64(info.pbi_start_tvusec)
    }
}
