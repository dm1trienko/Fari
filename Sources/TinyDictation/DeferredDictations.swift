import Combine
import Foundation

/// History is the durable queue. Live capture takes priority over background decoding.
@MainActor
final class DeferredDictations: ObservableObject {
    @Published private(set) var activeID: UUID?
    @Published private(set) var progress: Double?
    @Published private(set) var errorID: UUID?
    @Published private(set) var errorMessage: String?

    var canStart: () -> Bool = { true }
    var onWillStart: () -> Void = {}
    var onFinish: () -> Void = {}

    private let store: TranscriptHistory
    // A replacement job must not allocate a model while the cancelled one is still draining.
    private let worker = DispatchQueue(label: "fari.dictations.deferred", qos: .utility)
    private var scheduled: Task<Void, Never>?
    private var needsScan = false
    private var current: MediaAudioCancellation?
    private var failed = Set<UUID>()

    init(store: TranscriptHistory = .shared) { self.store = store }

    deinit {
        scheduled?.cancel()
        current?.cancel()
    }

    /// Coalesce startup, history and memory-pressure notifications. A failed item stays
    /// available for a manual retry, without repeatedly starting a failing model.
    func schedule() {
        needsScan = true
        guard scheduled == nil, current == nil else { return }
        scheduled = Task { [weak self, store] in
            do { try await Task.sleep(for: .seconds(5)) } catch { return }
            guard let self, !Task.isCancelled else { return }
            guard self.canStart() else {
                self.scheduled = nil
                self.schedule()
                return
            }
            self.needsScan = false
            let pending = await Task.detached(priority: .utility) { [failed = self.failed] in
                try store.pendingDictations().first { !failed.contains($0.id) }
            }.result
            guard !Task.isCancelled else { return }
            self.scheduled = nil
            switch pending {
            case .success(let entry):
                guard let entry else {
                    // A recording may have been committed while the query was running.
                    if self.needsScan { self.schedule() }
                    return
                }
                guard self.canStart() else { self.schedule(); return }
                guard let model = SpeechModel(rawValue: entry.modelID) else {
                    self.report("Выбери другую модель для расшифровки.", id: entry.id)
                    self.failed.insert(entry.id)
                    self.schedule()
                    return
                }
                self.start(id: entry.id, model: model)
            case .failure(let error):
                self.report(error.localizedDescription, id: nil)
            }
        }
    }

    func retry(id: UUID, model: SpeechModel) {
        guard current == nil, canStart() else {
            if activeID != id {
                report("Сейчас распознавание недоступно. Попробуй чуть позже.", id: id)
            }
            return
        }
        scheduled?.cancel()
        scheduled = nil
        start(id: id, model: model)
    }

    func suspend() {
        scheduled?.cancel()
        scheduled = nil
        current?.cancel()
        current = nil
        activeID = nil
        progress = nil
    }

    private func start(id: UUID, model: SpeechModel) {
        guard let file = store.recordingURL(id: id), let resources = Bundle.main.resourceURL else {
            failed.insert(id)
            report("Не удалось открыть сохраненную запись.", id: id)
            schedule()
            return
        }
        if errorID == id || errorID == nil { report(nil, id: nil) }
        let job = MediaAudioCancellation()
        current = job
        activeID = id
        progress = nil
        onWillStart()
        worker.async { [weak self, store] in
            let result = Result {
                try job.check()
                let text = try FileTranscription.recognize(file: file, resources: resources, model: model,
                                                           job: job) { [weak self] fraction, _ in
                    guard let fraction, fraction.isFinite else { return }
                    DispatchQueue.main.async { [weak self] in
                        guard let self, self.current === job else { return }
                        self.progress = max(self.progress ?? 0, min(1, fraction))
                    }
                }
                try job.check()
                // Updating the existing row means deleting it during recognition wins.
                try store.finishDeferred(id: id, text: text, modelID: model.rawValue)
            }
            DispatchQueue.main.async { [weak self] in
                guard let self, self.current === job else { return }
                switch result {
                case .success: self.failed.remove(id)
                case .failure(let error):
                    self.failed.insert(id)
                    self.report(error.localizedDescription, id: id)
                }
                self.current = nil
                self.activeID = nil
                self.progress = nil
                self.onFinish()
                self.schedule()
            }
        }
    }

    private func report(_ message: String?, id: UUID?) {
        errorID = id
        errorMessage = message
    }
}
