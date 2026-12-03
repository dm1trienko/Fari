import Foundation

/// Keeps the selected local model warm between utterances. Each worker accepts one bounded audio stream.
@MainActor
final class LiveGigaRecognition {
    private var session: GigaSession?
    private var loadedModel: SpeechModel?
    private var generation = UUID()
    private var isReady = false
    private var ready: ((GigaSession) -> Void)?
    private var update: ((String) -> Void)?
    private var result: ((Result<String, Error>) -> Void)?
    var warmupFailure: ((Error) -> Void)?

    func prepare(model: SpeechModel) throws {
        if loadedModel == model, session != nil { return }
        cancel()
        let token = generation
        session = try GigaSession(model: model, mode: .live, ready: { [weak self] in
            DispatchQueue.main.async {
                guard let self, self.generation == token, let session = self.session else { return }
                self.isReady = true
                let ready = self.ready
                self.ready = nil
                ready?(session)
            }
        }, update: { [weak self] text in
            DispatchQueue.main.async {
                guard let self, self.generation == token else { return }
                self.update?(text)
            }
        }, finished: { [weak self] outcome in
            DispatchQueue.main.async {
                guard let self, self.generation == token else { return }
                let callback = self.result
                self.session = nil
                self.loadedModel = nil
                self.isReady = false
                self.ready = nil
                self.update = nil
                self.result = nil
                if let callback { callback(outcome) }
                else if case .failure(let error) = outcome { self.warmupFailure?(error) }
            }
        })
        loadedModel = model
    }

    func begin(model: SpeechModel, ready: @escaping (GigaSession) -> Void, update: @escaping (String) -> Void,
               result: @escaping (Result<String, Error>) -> Void) throws {
        try prepare(model: model)
        guard let session else { throw RecognitionError.sessionUnavailable }
        self.update = update
        self.result = result
        if isReady { ready(session) }
        else { self.ready = ready }
    }

    func discardWarmModel(_ model: SpeechModel, completion: @escaping @MainActor @Sendable () -> Void) {
        guard loadedModel == model, let previous = session else {
            DispatchQueue.main.async { completion() }
            return
        }
        cancel()
        previous.notifyOnExit(completion)
    }

    func cancelUtterance() {
        if result != nil { cancel() }
    }

    func cancel() {
        generation = UUID()
        let previous = session
        session = nil
        loadedModel = nil
        isReady = false
        ready = nil
        update = nil
        result = nil
        previous?.cancel()
    }
}
