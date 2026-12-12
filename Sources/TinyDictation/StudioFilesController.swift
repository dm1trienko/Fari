import AppKit
import UniformTypeIdentifiers

@MainActor
final class StudioFilesController {
    private enum Activity {
        case idle, claiming, recognizing(TranscriptionJob), saving, stopping
    }

    private enum Claim {
        case empty(QueueSnapshot)
        case unavailable(QueueSnapshot)
        case ready(TranscriptionJob, URL, QueueSnapshot)
    }

    private let state: StudioState
    private let store: TranscriptionQueueStore
    private let queue = DispatchQueue(label: "fari.file-queue", qos: .userInitiated)
    private let transcription = FileTranscription()
    private let exporter = TranscriptExporter()
    private var activity = Activity.idle
    private var partial = ""
    private var latestFraction: Double?
    private var unsaved: (job: TranscriptionJob, text: String)?
    private var pendingPause: UUID?
    private var pendingCancellation = Set<UUID>()
    private var requestedRemoval = Set<UUID>()
    private var removalInFlight = false
    private var started = false
    private var suspended = false
    private var stopping = false
    private var shutdownCompletion: (() -> Void)?
    private var filePanel: NSOpenPanel?
    private var timingTask: Task<Void, Never>?
    private var timingRun: UUID?
    var onWillRecognize: ((SpeechModel) -> Void)?

    init(state: StudioState, store: TranscriptionQueueStore = .shared) {
        self.state = state
        self.store = store
        state.onGenerateFileTimecodes = { [weak self] target, speakers in self?.requestTimecodes(target, speakers: speakers) }
        state.onCancelFileTimecodes = { [weak self] id in self?.cancelTimecodes(id) }
    }

    func restore() {
        guard !started else { return }
        reload()
    }

    func reload() {
        guard !stopping else { return }
        started = true
        state.fileQueueError = nil
        if let unsaved, case .idle = activity, !removalInFlight {
            save(unsaved.text, for: unsaved.job)
        } else {
            perform({ try $0.snapshot() }) { [weak self] result in
                guard let self, let snapshot = self.value(result) else { return }
                self.apply(snapshot)
                self.advance(recoverWhilePaused: true)
            }
        }
    }

    func open(_ urls: [URL]) {
        guard !stopping else { return }
        let files = urls.filter(\.isFileURL)
        guard !files.isEmpty else { return }
        started = true
        let model = state.selectedModel
        mutate { try $0.enqueue(files, model: model) }
    }

    func choose(in window: NSWindow?) {
        chooseFiles(replacing: nil, in: window)
    }

    func replaceFile(for id: UUID, in window: NSWindow?) {
        guard !state.removingFileJobs.contains(id) else { return }
        chooseFiles(replacing: id, in: window)
    }

    private func chooseFiles(replacing id: UUID?, in window: NSWindow?) {
        guard !stopping else { return }
        if let filePanel {
            filePanel.makeKeyAndOrderFront(nil)
            return
        }
        let panel = MediaFileImport.panel(replacing: id != nil)
        filePanel = panel
        let selected: (NSApplication.ModalResponse) -> Void = { [weak self, weak panel] response in
            guard let self else { return }
            let urls = panel?.urls ?? []
            self.filePanel = nil
            guard response == .OK, !self.stopping else { return }
            if let id, let url = urls.first {
                self.mutate { try $0.retry(id: id, replacementURL: url) }
            } else {
                self.open(urls)
            }
        }
        if let window, window.attachedSheet == nil {
            panel.beginSheetModal(for: window, completionHandler: selected)
        } else {
            panel.begin(completionHandler: selected)
        }
    }

    func togglePause() {
        guard !stopping else { return }
        let id = UUID()
        let previous = state.fileQueuePaused
        let paused = !previous
        pendingPause = id
        state.fileQueuePaused = paused
        perform({ store in
            try store.setPaused(paused)
            return try store.snapshot()
        }) { [weak self] result in
            guard let self else { return }
            if self.pendingPause == id {
                self.pendingPause = nil
                if case .failure = result { self.state.fileQueuePaused = previous }
            }
            if let snapshot = self.value(result) { self.apply(snapshot) }
            self.advance()
        }
    }

    func retry(_ id: UUID) {
        guard !stopping, !state.removingFileJobs.contains(id) else { return }
        if unsaved?.job.id == id { reload() }
        else { mutate { try $0.retry(id: id) } }
    }

    func cancel(_ id: UUID) {
        guard !stopping, !state.removingFileJobs.contains(id) else { return }
        if case .recognizing(let job) = activity, job.id == id {
            stop(job) { try $0.cancel(id: id) }
        } else {
            pendingCancellation.insert(id)
            mutate({ try $0.cancel(id: id) }) { [weak self] in self?.pendingCancellation.remove(id) }
        }
    }

    func remove(_ id: UUID) { remove(Set([id])) }

    func clear() { remove(Set(state.fileQueue.map(\.id))) }

    func remove(_ ids: Set<UUID>) {
        guard !stopping else { return }
        let visible = Set(state.fileQueue.map(\.id))
        let requested = ids.intersection(visible).subtracting(state.removingFileJobs)
        guard !requested.isEmpty else { return }
        requestedRemoval.formUnion(requested)
        state.removingFileJobs.formUnion(requested)
        if let id = state.timingFileID, requested.contains(id) { cancelTimecodes(id) }
        processRemoval()
    }

    @discardableResult
    private func processRemoval(claimedID: UUID? = nil) -> Bool {
        if removalInFlight { return true }
        guard !requestedRemoval.isEmpty else { return false }
        if let id = state.timingFileID, requestedRemoval.contains(id), timingTask != nil { return true }
        let active: TranscriptionJob?
        switch activity {
        case .idle: active = nil
        case .recognizing(let job): active = job
        case .claiming, .saving, .stopping: return true
        }
        let ids = requestedRemoval
        requestedRemoval.removeAll()
        removalInFlight = true
        if let active, ids.contains(active.id) {
            activity = .stopping
            transcription.cancelAndDrain(model: active.model) { [weak self] in
                self?.persistRemoval(ids, stoppedID: active.id)
            }
        } else {
            persistRemoval(ids, stoppedID: claimedID)
        }
        return true
    }

    private func persistRemoval(_ ids: Set<UUID>, stoppedID: UUID?) {
        let unsaved = self.unsaved.flatMap { ids.contains($0.job.id) ? $0 : nil }
        perform({ store -> (QueueRemoval, checkpointed: Bool) in
            var removable = ids
            var checkpointed = false
            if let unsaved {
                do {
                    try store.finish(id: unsaved.job.id, text: unsaved.text)
                    checkpointed = true
                } catch {
                    removable.remove(unsaved.job.id)
                }
            }
            do {
                return (try store.remove(ids: removable, stoppedID: stoppedID), checkpointed)
            } catch {
                if stoppedID != nil { store.releaseWorker() }
                throw error
            }
        }) { [weak self] result in
            guard let self else { return }
            self.removalInFlight = false
            self.state.removingFileJobs.subtract(ids)
            if stoppedID != nil { self.activity = .idle }
            switch result {
            case .success(let (removal, checkpointed)):
                if checkpointed { self.unsaved = nil }
                self.apply(removal.snapshot)
                var messages: [String] = []
                if removal.keptRunning {
                    messages.append("Задание выполняется в другом экземпляре Fari и осталось в очереди.")
                }
                if removal.keptTranscript || (unsaved != nil && !checkpointed) {
                    messages.append("Готовый текст остался в очереди, потому что история недоступна.")
                }
                if !messages.isEmpty || self.unsaved == nil {
                    self.state.fileQueueError = messages.isEmpty ? nil : messages.joined(separator: " ")
                }
            case .failure(let error):
                self.state.fileQueueError = error.localizedDescription
                if stoppedID != nil { self.state.fileBusy = false }
                if self.stopping || self.state.timingFileID != nil || !self.requestedRemoval.isEmpty { self.advance() }
                return
            }
            if !self.processRemoval() { self.advance() }
        }
    }

    func suspend() {
        suspended = true
        if let id = state.timingFileID { cancelTimecodes(id) }
        if case .recognizing(let job) = activity {
            stop(job) { try $0.interrupt(id: job.id) }
        }
    }

    func resume() {
        suspended = false
        advance(recoverWhilePaused: true)
    }

    func shutdown(_ completion: @escaping () -> Void) {
        guard !stopping else { return }
        stopping = true
        shutdownCompletion = completion
        if let id = state.timingFileID { cancelTimecodes(id) }
        if case .recognizing(let job) = activity {
            stop(job) { try $0.interrupt(id: job.id) }
        } else {
            advance()
        }
    }

    func select(_ id: UUID) {
        guard let job = state.fileQueue.first(where: { $0.id == id }) else { return }
        show(job, clearing: state.selectedFileJobID != id)
    }

    func copy(displayedText: String) {
        guard !displayedText.isEmpty else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(displayedText, forType: .string)
    }

    func export(displayedText: String, format: TranscriptExportFormat, in window: NSWindow?) {
        guard !displayedText.isEmpty, let id = state.selectedFileJobID,
              let job = state.fileQueue.first(where: { $0.id == id }) else { return }
        let item = TranscriptExportItem(filename: job.fileName, text: displayedText,
                                        modelID: job.model.rawValue, date: job.enqueuedAt)
        exporter.present(items: [item], format: format, in: window)
    }

    func exportAll(format: TranscriptExportFormat, only selected: Set<UUID>? = nil, in window: NSWindow?) {
        let ready = state.fileQueue.filter { job in
            job.status == .done && (selected?.contains(job.id) ?? true)
        }
        guard !ready.isEmpty else { return }
        export(ready, format: format, in: window)
    }

    private func export(_ jobs: [TranscriptionJob], format: TranscriptExportFormat, in window: NSWindow?) {
        let originals = state.fileStyleOriginalIDs
        perform({ store in
            try jobs.compactMap { job -> TranscriptExportItem? in
                guard let text = try store.transcript(id: job.id, preferStyled: !originals.contains(job.id)),
                      !text.isEmpty else { return nil }
                return TranscriptExportItem(filename: job.fileName, text: text,
                                            modelID: job.model.rawValue, date: job.enqueuedAt)
            }
        }) { [weak self, weak window] result in
            guard let self, let items = self.value(result) else { return }
            self.exporter.present(items: items, format: format, in: window)
        }
    }

    private func requestTimecodes(_ target: FileTimecodesTarget, speakers: Bool) {
        guard !stopping, !suspended, state.timing == nil, let id = target.queueID,
              !state.removingFileJobs.contains(id),
              let job = state.fileQueue.first(where: { $0.id == id }), job.status == .done,
              job.historyID == target.id else { return }
        state.timingError[id] = nil
        state.timing = FileTimecodeActivity(target: target, speakers: speakers)
        advance()
    }

    private func cancelTimecodes(_ id: UUID) {
        guard state.timingFileID == id else { return }
        if let timingTask {
            state.timing?.phase = .stopping
            timingTask.cancel()
        } else {
            state.timing = nil
        }
    }

    private func startTimecodes(_ id: UUID) {
        guard let activity = state.timing, activity.phase == .waiting else { return }
        let run = UUID(), store = self.store, speakers = activity.speakers
        timingRun = run
        state.timing?.phase = .running
        state.fileBusy = true
        if let model = state.fileQueue.first(where: { $0.id == id })?.model { onWillRecognize?(model) }
        let progress: @Sendable (Double) -> Void = { [weak self] value in
            Task { @MainActor [weak self] in
                guard let self, self.timingRun == run, let current = self.state.timing,
                      current.phase == .running, value.isFinite, value > current.progress else { return }
                self.state.timing?.progress = min(1, value)
            }
        }
        timingTask = Task.detached(priority: .userInitiated) { [weak self] in
            var failure: String?
            do {
                try Task.checkCancellation()
                if let input = try store.prepareTimecodes(id: id, identifyingSpeakers: speakers) {
                    let segments = try await Self.generateTimecodes(input, speakers: speakers, progress: progress)
                    try Task.checkCancellation()
                    try store.saveTimecodes(segments, for: input)
                }
            } catch {
                if !Task.isCancelled { failure = error.localizedDescription }
            }
            await self?.finishTimecodes(id, run: run, error: failure, cancelled: Task.isCancelled)
        }
    }

    private nonisolated static func generateTimecodes(_ input: QueueTimecodeInput, speakers: Bool,
                                                       progress: @escaping @Sendable (Double) -> Void) async throws -> [TranscriptSegment] {
        try Task.checkCancellation()
        if speakers {
            try await SpeakerDiarization.prepare { progress(0.15 * $0) }
            try Task.checkCancellation()
            let turns = try await SpeakerDiarization.turns(in: input.file) { progress(0.15 + 0.30 * $0) }
            try Task.checkCancellation()
            let timeline = SpeakerTimeline(turns: turns)
            return try await TimedTranscription.generate(file: input.file, model: input.model,
                                                          speakerForWord: { timeline.speaker(at: $0, end: $1) },
                                                          progress: { progress(0.45 + 0.55 * $0) })
        }
        return try await TimedTranscription.generate(file: input.file, model: input.model, progress: progress)
    }

    private func finishTimecodes(_ id: UUID, run: UUID, error: String?, cancelled: Bool) {
        guard timingRun == run else { return }
        timingTask = nil
        timingRun = nil
        state.timingError[id] = cancelled ? nil : error
        state.timing = nil
        state.fileBusy = false
        advance()
    }

    private func advance(recoverWhilePaused: Bool = false) {
        guard case .idle = activity, timingTask == nil else { return }
        if processRemoval() { return }
        if stopping {
            state.fileBusy = false
            guard let completion = shutdownCompletion else { return }
            shutdownCompletion = nil
            perform({ $0.releaseWorker() }) { _ in completion() }
            return
        }

        if let id = state.timingFileID, !suspended {
            startTimecodes(id)
            return
        }

        guard started, !suspended, pendingPause == nil, pendingCancellation.isEmpty, unsaved == nil,
              recoverWhilePaused || !state.fileQueuePaused,
              recoverWhilePaused || state.fileQueue.contains(where: { $0.status == .waiting || $0.status == .running }) else {
            state.fileBusy = false
            return
        }
        activity = .claiming
        perform({ store -> Claim in
            do {
                guard let job = try store.claimNext() else { return .empty(try store.snapshot()) }
                let url: URL
                do {
                    url = try store.resolveFile(for: job)
                } catch {
                    try store.fail(id: job.id, message: error.localizedDescription)
                    return .unavailable(try store.snapshot())
                }
                return .ready(job, url, try store.snapshot())
            } catch {
                store.releaseWorker()
                throw error
            }
        }) { [weak self] result in
            guard let self else { return }
            switch result {
            case .success(.ready(let job, let url, let snapshot)):
                self.state.fileProgress = nil
                self.latestFraction = nil
                self.partial = ""
                self.apply(snapshot)
                if self.requestedRemoval.contains(job.id) {
                    self.activity = .idle
                    self.processRemoval(claimedID: job.id)
                    return
                } else if self.pendingCancellation.contains(job.id) {
                    self.activity = .idle
                } else if self.suspended || self.stopping || self.state.fileQueuePaused {
                    self.stop(job, drain: false) { try $0.interrupt(id: job.id) }
                    return
                } else {
                    self.start(job, from: url)
                    return
                }
            case .success(.empty(let snapshot)):
                self.apply(snapshot)
                self.activity = .idle
                self.state.fileBusy = false
                if self.stopping || self.state.timingFileID != nil || !self.requestedRemoval.isEmpty { self.advance() }
                return
            case .success(.unavailable(let snapshot)):
                self.apply(snapshot)
                self.activity = .idle
            case .failure(let error):
                self.failedStep(error)
                return
            }
            self.advance()
        }
    }

    private func start(_ job: TranscriptionJob, from url: URL) {
        activity = .recognizing(job)
        state.fileBusy = true
        guard let resources = Bundle.main.resourceURL else {
            recordFailure(job, message: "Не удалось открыть ресурсы приложения.")
            return
        }
        onWillRecognize?(job.model)
        transcription.start(file: url, resources: resources, model: job.model) { [weak self] fraction, text in
            guard let self, case .recognizing(let active) = self.activity, active.id == job.id else { return }
            let visible = self.state.selectedFileJobID == job.id
            let progress = fraction.flatMap { $0.isFinite ? min(1, max(0, $0)) : nil }
            let previous = self.state.fileProgress
            self.latestFraction = progress
            self.partial = text
            // Outside the active file the table shows only whole percentages.
            if visible ? previous != progress : previous.map({ Int($0 * 100) }) != progress.map({ Int($0 * 100) }) {
                self.state.fileProgress = progress
            }
            if visible && self.state.fileText != text { self.state.fileText = text }
        } result: { [weak self] result in
            guard let self, case .recognizing(let active) = self.activity, active.id == job.id else { return }
            switch result {
            case .success(let text): self.save(text, for: job)
            case .failure(let error): self.recordFailure(job, message: error.localizedDescription)
            }
        }
    }

    private func save(_ text: String, for job: TranscriptionJob) {
        activity = .saving
        perform({ store in
            try store.finish(id: job.id, text: text)
            return try store.snapshot()
        }) { [weak self] result in
            guard let self else { return }
            switch result {
            case .success(let snapshot):
                self.unsaved = nil
                self.apply(snapshot)
                self.activity = .idle
                self.advance()
            case .failure(let error):
                self.unsaved = (job, text)
                self.failedStep(error, prefix: "Текст готов. Сохранить результат в очереди не удалось.")
            }
        }
    }

    private func recordFailure(_ job: TranscriptionJob, message: String) {
        activity = .saving
        persistAndAdvance { try $0.fail(id: job.id, message: message) }
    }

    private func stop(_ job: TranscriptionJob, drain: Bool = true,
                      using operation: @escaping (TranscriptionQueueStore) throws -> Void) {
        activity = .stopping
        if drain {
            transcription.cancelAndDrain(model: job.model) { [weak self] in self?.persistAndAdvance(operation) }
        } else {
            persistAndAdvance(operation)
        }
    }

    private func persistAndAdvance(_ work: @escaping (TranscriptionQueueStore) throws -> Void) {
        perform({ store in
            do {
                try work(store)
                return try store.snapshot()
            } catch {
                store.releaseWorker()
                throw error
            }
        }) { [weak self] result in
            guard let self else { return }
            switch result {
            case .success(let snapshot):
                self.apply(snapshot)
                self.activity = .idle
                self.advance()
            case .failure(let error):
                self.failedStep(error)
            }
        }
    }

    private func failedStep(_ error: Error, prefix: String? = nil) {
        state.fileQueueError = prefix ?? error.localizedDescription
        state.fileBusy = false
        activity = .idle
        if stopping || state.timingFileID != nil || !requestedRemoval.isEmpty { advance() }
    }

    private func mutate(_ work: @escaping (TranscriptionQueueStore) throws -> Void, after: (() -> Void)? = nil) {
        perform({ store in
            try work(store)
            return try store.snapshot()
        }) { [weak self] result in
            after?()
            guard let self, let snapshot = self.value(result) else { return }
            self.apply(snapshot)
            self.advance()
        }
    }

    private func apply(_ snapshot: QueueSnapshot) {
        let previous = state.fileQueue.first { $0.id == state.selectedFileJobID }
        if state.fileQueue != snapshot.jobs { state.fileQueue = snapshot.jobs }
        if pendingPause == nil { state.fileQueuePaused = snapshot.paused }
        let next = snapshot.jobs.first { $0.id == state.selectedFileJobID }
            ?? snapshot.jobs.first { $0.status == .running || $0.status == .waiting }
            ?? snapshot.jobs.last
        if previous != next { show(next, clearing: previous?.id != next?.id) }
    }

    private func show(_ job: TranscriptionJob?, clearing: Bool) {
        state.selectedFileJobID = job?.id
        state.fileError = job?.errorMessage
        if clearing { state.fileText = "" }
        guard let job else { return }
        if let unsaved, unsaved.job.id == job.id { state.fileText = unsaved.text }
        else if job.status == .running {
            if state.fileProgress != latestFraction { state.fileProgress = latestFraction }
            state.fileText = partial
        }
        else if job.status == .done {
            perform({ try $0.transcript(id: job.id) }) { [weak self] result in
                guard let self, self.state.selectedFileJobID == job.id,
                      self.state.fileQueue.contains(where: { $0.id == job.id && $0.status == .done }) else { return }
                switch result {
                case .success(let text): self.state.fileText = text ?? ""
                case .failure(let error): self.state.fileError = error.localizedDescription
                }
            }
        } else {
            state.fileText = ""
        }
    }

    private func perform<Value>(_ work: @escaping (TranscriptionQueueStore) throws -> Value,
                                then: @escaping (Result<Value, Error>) -> Void) {
        let store = self.store
        queue.async {
            let result = Result { try work(store) }
            DispatchQueue.main.async { then(result) }
        }
    }

    private func value<Value>(_ result: Result<Value, Error>) -> Value? {
        switch result {
        case .success(let value):
            if unsaved == nil { state.fileQueueError = nil }
            return value
        case .failure(let error):
            state.fileQueueError = error.localizedDescription
            return nil
        }
    }
}
