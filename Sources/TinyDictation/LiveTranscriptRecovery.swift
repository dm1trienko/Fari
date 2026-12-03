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
        var attemptedWrite = false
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

    func restoreAtLaunch() {
        queue.async { [history] in
            // A second Fari instance may share this database with a recording in progress.
            try? history.restoreLiveDrafts { pid, started in Self.startTime(for: pid) == started }
        }
    }

    func begin(id: UUID, modelID: String) {
        session = Session(id: id, modelID: modelID, startedAt: Date())
    }

    func update(_ text: String, id: UUID) {
        guard session?.id == id else { return }
        let text = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, text != session?.latestText else { return }
        session?.latestText = text
        scheduleWrite()
    }

    // The final history transaction clears the snapshot in the same commit as the finished text.
    func finish(id: UUID) {
        guard session?.id == id else { return }
        scheduledWrite?.cancel()
        scheduledWrite = nil
        session = nil
    }

    func cancel(id: UUID) {
        guard let session, session.id == id else { return }
        finish(id: id)
        if session.attemptedWrite {
            queue.async { [history] in try? history.discardLiveDraft(id: id) }
        }
    }

    func interrupt(id: UUID) {
        guard let session, session.id == id else { return }
        finish(id: id)
        guard let text = session.latestText else { return }
        queue.async { [history] in
            try? history.completeLiveDraft(id: id, text: text, modelID: session.modelID, at: session.startedAt)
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
        self.session?.attemptedWrite = true
        queue.async { [weak self, history, ownerPID] in
            let saved = (try? history.saveLiveDraft(id: session.id, text: text,
                                                    modelID: session.modelID, startedAt: session.startedAt,
                                                    ownerPID: ownerPID, ownerStarted: ownerStarted)) != nil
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
