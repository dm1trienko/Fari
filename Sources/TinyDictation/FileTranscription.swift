import Foundation

/// Starts jobs from the UI; decoding and recognition run on workers separate from live dictation.
@MainActor
final class FileTranscription {
    private let tinyQueue = DispatchQueue(label: "fari.file-transcription.tiny", qos: .userInitiated)
    private let gigaQueue = DispatchQueue(label: "fari.file-transcription.giga", qos: .userInitiated)
    private var active: MediaAudioCancellation?

    func start(file: URL, resources: URL, model: SpeechModel = .tiny,
               progress: @escaping (Double?, String) -> Void,
               result: @escaping (Result<String, Error>) -> Void) {
        cancel()
        let job = MediaAudioCancellation()
        active = job
        progress(nil, "")
        let queue = model == .tiny ? tinyQueue : gigaQueue
        queue.async { [weak self] in
            do {
                let text = try Self.recognize(file: file, resources: resources, model: model,
                                              job: job) { fraction, partial in
                    DispatchQueue.main.async { [weak self] in
                        guard self?.active === job else { return }
                        progress(fraction, partial)
                    }
                }
                DispatchQueue.main.async { [weak self] in
                    guard let self, self.active === job else { return }
                    progress(1, text)
                    guard self.active === job else { return }
                    self.active = nil
                    result(.success(text))
                }
            } catch {
                DispatchQueue.main.async { [weak self] in
                    guard let self, self.active === job else { return }
                    self.active = nil
                    result(.failure(error))
                }
            }
        }
    }

    /// Cancelled and superseded jobs do not deliver later progress or completion callbacks.
    func cancel() {
        active?.cancel()
        active = nil
    }

    /// Do not start a different engine or exit the process until the previous worker has stopped.
    func cancelAndDrain(model: SpeechModel, completion: @escaping () -> Void) {
        cancel()
        let queue = model == .tiny ? tinyQueue : gigaQueue
        queue.async { DispatchQueue.main.async(execute: completion) }
    }

    deinit { active?.cancel() }

    nonisolated static func recognize(file: URL, resources: URL, model: SpeechModel, job: MediaAudioCancellation,
                                      timeline: TranscriptTimeline? = nil, progress: (Double?, String) -> Void) throws -> String {
        let decoder = try MediaAudioDecoder(file: file, cancellation: job)
        try job.check()

        let text: String
        let duration: TimeInterval
        if model == .tiny {
            let session = try TinyModel(resources: resources).start(committedWords: timeline.map { $0.append })
            duration = try stream(decoder, push: session.push, partial: { timeline == nil ? session.transcript.text : "" }, progress: progress)
            text = session.finish()
        } else {
            let output = GigaFileOutput()
            let session = try GigaSession(model: model, mode: .file, timedWords: timeline.map { $0.append },
                                          update: output.update, finished: output.finish)
            defer {
                session.cancel()
                _ = session.waitForExit(timeout: .now() + 2)
            }
            let token = try job.register { session.cancel() }
            defer { job.unregister(token) }
            duration = try stream(decoder, push: session.pushFile, partial: { output.partial }, progress: progress)
            session.finish()
            text = try output.wait(job: job) { progress(decoder.duration == nil ? nil : 0.99, $0) }
        }
        timeline?.setDuration(duration)
        try job.check()
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw FileError.noSpeech }
        return trimmed
    }

    nonisolated private static func stream(_ decoder: MediaAudioDecoder,
                                           push: ([Float]) throws -> Void, partial: () -> String,
                                           progress: (Double?, String) -> Void) throws -> TimeInterval {
        var duration: TimeInterval = 0
        var lastUpdate = ProcessInfo.processInfo.systemUptime
        try decoder.stream { samples, elapsed in
            try push(samples)
            duration = elapsed
            let now = ProcessInfo.processInfo.systemUptime
            if now - lastUpdate >= 0.12 {
                lastUpdate = now
                let fraction = decoder.duration.map { min(elapsed / $0, 0.99) }
                progress(fraction, partial())
            }
        }
        return duration
    }

    private final class GigaFileOutput: @unchecked Sendable {
        private let lock = NSLock()
        private let completion = DispatchSemaphore(value: 0)
        private var text = ""
        private var result: Result<String, Error>?

        var partial: String { lock.withLock { text } }

        func update(_ text: String) { lock.withLock { self.text = text } }

        func finish(_ result: Result<String, Error>) {
            lock.withLock {
                guard self.result == nil else { return }
                self.result = result
                completion.signal()
            }
        }

        func wait(job: MediaAudioCancellation, progress: (String) -> Void) throws -> String {
            while true {
                try job.check()
                if let result = lock.withLock({ result }) { return try result.get() }
                if completion.wait(timeout: .now() + 0.12) == .timedOut { progress(partial) }
            }
        }
    }

    private enum FileError: LocalizedError {
        case noSpeech

        var errorDescription: String? {
            "Не удалось распознать речь. Проверь, слышен ли голос в записи, или попробуй другую модель."
        }
    }
}
