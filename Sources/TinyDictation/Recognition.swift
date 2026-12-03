import CTinyASR
import Foundation

struct RecognitionWord: Decodable, Sendable {
    let text: String
    let join: Bool?
    let start: TimeInterval?
    let end: TimeInterval?
}

struct Transcript: Equatable {
    var committed = ""
    var partial = ""

    var text: String { [committed, partial].filter { !$0.isEmpty }.joined(separator: " ") }

    mutating func receive(_ json: UnsafePointer<CChar>?, committedWords: (([RecognitionWord]) -> Void)? = nil) {
        guard let json, let events = try? JSONDecoder().decode([Event].self, from: Data(String(cString: json).utf8)) else { return }
        for event in events {
            switch event.type {
            case "commit":
                let words = event.words ?? []
                Self.append(words, to: &committed)
                committedWords?(words)
                partial = ""
            case "partial":
                partial = ""
                Self.append(event.open ?? [], to: &partial)
                Self.append(event.tail ?? [], to: &partial)
            default:
                break
            }
        }
    }

    private static func append(_ words: [RecognitionWord], to text: inout String) {
        for word in words where !word.text.isEmpty {
            if !text.isEmpty && word.join != true { text.append(" ") }
            text.append(word.text)
        }
    }

    private struct Event: Decodable {
        let type: String
        let words: [RecognitionWord]?
        let open: [RecognitionWord]?
        let tail: [RecognitionWord]?
    }
}

enum RecognitionError: LocalizedError {
    case missingAssets
    case invalidAssets(String)
    case sessionUnavailable

    var errorDescription: String? {
        switch self {
        case .missingAssets: return "В приложении отсутствуют файлы модели tinyASR."
        case .invalidAssets(let detail): return "Не удалось загрузить модель tinyASR. \(detail)"
        case .sessionUnavailable: return "Не удалось начать распознавание."
        }
    }
}

final class TinyModel {
    private let pointer: OpaquePointer

    init(resources: URL) throws {
        let modelURL = resources.appendingPathComponent("en-ru-uk.tzf")
        let vadURL = resources.appendingPathComponent("silero_vad.onnx")
        guard let model = try? Data(contentsOf: modelURL, options: .mappedIfSafe),
              let vad = try? Data(contentsOf: vadURL, options: .mappedIfSafe) else {
            throw RecognitionError.missingAssets
        }
        var error = [CChar](repeating: 0, count: 512)
        let loaded = model.withUnsafeBytes { modelBytes in
            vad.withUnsafeBytes { vadBytes in
                tinyasr_load(modelBytes.bindMemory(to: UInt8.self).baseAddress, modelBytes.count,
                             vadBytes.bindMemory(to: UInt8.self).baseAddress, vadBytes.count, &error, error.count)
            }
        }
        guard let loaded else { throw RecognitionError.invalidAssets(String(cString: error)) }
        pointer = loaded
        var performanceCores: Int32 = 0
        var size = MemoryLayout.size(ofValue: performanceCores)
        sysctlbyname("hw.perflevel0.physicalcpu", &performanceCores, &size, nil, 0)
        tinyasr_set_threads(pointer, UInt32(min(max(performanceCores, 1), 4)))
    }

    deinit { tinyasr_free(pointer) }

    func start(committedWords: (([RecognitionWord]) -> Void)? = nil) throws -> TinySession {
        // A nil allowlist lets the decoder choose from all languages in the loaded model.
        guard let session = tinyasr_session_new(pointer, nil, nil, nil, 0) else {
            throw RecognitionError.sessionUnavailable
        }
        return TinySession(pointer: session, model: self, committedWords: committedWords)
    }
}

final class TinySession {
    // At 16 kHz this gives tinyASR 200 ms of context before audio that starts mid-frame.
    // Without the context the model can drop words when speech begins at the first sample.
    private static let leadingSilence = [Float](repeating: 0, count: 3_200)
    static let timestampOffset = Double(leadingSilence.count) / 16_000
    private let committedWords: (([RecognitionWord]) -> Void)?
    private let pointer: OpaquePointer
    private let model: TinyModel
    private var hasInput = false
    private(set) var transcript = Transcript()

    init(pointer: OpaquePointer, model: TinyModel, committedWords: (([RecognitionWord]) -> Void)? = nil) {
        self.committedWords = committedWords
        self.pointer = pointer
        self.model = model
    }

    deinit { tinyasr_session_free(pointer) }

    func push(_ pcm: [Float]) {
        guard !pcm.isEmpty else { return }
        let input = hasInput ? pcm : Self.leadingSilence + pcm
        hasInput = true
        input.withUnsafeBufferPointer { samples in
            transcript.receive(tinyasr_session_push(pointer, samples.baseAddress, samples.count), committedWords: committedWords)
        }
    }

    func finish() -> String {
        let lastLiveText = transcript.text
        transcript.receive(tinyasr_session_finish(pointer), committedWords: committedWords)
        return transcript.text.isEmpty ? lastLiveText : transcript.text
    }
}

final class RecognitionWorker {
    private let queue = DispatchQueue(label: "tinydictation.recognition", qos: .userInitiated)
    private var model: TinyModel?
    private var current: (id: UUID, session: TinySession)?
    private var pending: [Float] = []
    private var previous = Transcript()

    func prepare(resources: URL, result: @escaping (Error?) -> Void) {
        queue.async {
            do {
                self.model = try TinyModel(resources: resources)
                DispatchQueue.main.async { result(nil) }
            } catch {
                DispatchQueue.main.async { result(error) }
            }
        }
    }

    func begin(_ id: UUID, ready: @escaping (Result<Void, Error>) -> Void) {
        queue.async {
            do {
                guard let model = self.model else { throw RecognitionError.sessionUnavailable }
                self.current = (id, try model.start())
                self.pending.removeAll(keepingCapacity: true)
                self.previous = Transcript()
                DispatchQueue.main.async { ready(.success(())) }
            } catch {
                DispatchQueue.main.async { ready(.failure(error)) }
            }
        }
    }

    // The PCM delivery queue applies backpressure while a long cold-start recording is replayed.
    func pushBuffered(_ pcm: [Float], id: UUID, update: @escaping (Transcript) -> Void) {
        queue.sync {
            guard let current = self.current, current.id == id else { return }
            self.pending.append(contentsOf: pcm)
            guard self.pending.count >= 640 else { return }
            current.session.push(self.pending)
            self.pending.removeAll(keepingCapacity: true)
            let transcript = current.session.transcript
            guard self.previous != transcript else { return }
            self.previous = transcript
            DispatchQueue.main.async { update(transcript) }
        }
    }

    func finish(_ id: UUID, result: @escaping (String) -> Void) {
        queue.async {
            guard let current = self.current, current.id == id else {
                DispatchQueue.main.async { result("") }
                return
            }
            if !self.pending.isEmpty { current.session.push(self.pending) }
            self.pending.removeAll(keepingCapacity: true)
            let text = current.session.finish().trimmingCharacters(in: .whitespacesAndNewlines)
            self.current = nil
            DispatchQueue.main.async { result(text) }
        }
    }

    func cancel(_ id: UUID) {
        queue.async {
            guard self.current?.id == id else { return }
            self.current = nil
            self.pending.removeAll(keepingCapacity: true)
        }
    }
}
