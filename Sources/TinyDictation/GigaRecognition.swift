import Darwin
import Foundation

/// A single worker owns one utterance or imported recording. Callbacks arrive in order on a
/// private serial queue. The caller can cancel from any thread, including while a file is feeding.
final class GigaSession {
    enum Mode: String { case live, file }
    private let worker: GigaWorkerTransport

    convenience init(model: SpeechModel, mode: Mode = .live,
                     ready: @escaping () -> Void = {}, timedWords: (([RecognitionWord]) -> Void)? = nil,
                     update: @escaping (String) -> Void, finished: @escaping (Result<String, Error>) -> Void) throws {
        guard model != .tiny, FileManager.default.fileExists(atPath: GigaPaths.root.path) else {
            throw GigaWorkerError("Установи модель и среду Giga в настройках Fari.")
        }
        let modelLock = try GigaModelFileLock(GigaPaths.modelLock(model), operation: LOCK_SH,
                                             busyMessage: "Файлы модели \(model.title) сейчас удаляются.")
        guard GigaPaths.isInstalled(model) else {
            throw GigaWorkerError("Установи модель и среду Giga в настройках Fari.")
        }
        let files = FileManager.default
        guard files.isExecutableFile(atPath: GigaPaths.python.path), files.isReadableFile(atPath: GigaPaths.worker.path) else {
            throw GigaWorkerError("Не удалось найти среду Giga. Проверь установку в настройках Fari.")
        }
        self.init(executable: GigaPaths.python,
                  arguments: ["-u", GigaPaths.worker.path, "--model-dir", GigaPaths.modelDirectory(model).path,
                              "--mode", mode.rawValue, "--language", "auto", "--owner-pid", String(getpid())] + (timedWords == nil ? [] : ["--word-timestamps"]),
                  modelLock: modelLock,
                  ready: ready, timedWords: timedWords,
                  update: update, finished: finished)
    }

    init(executable: URL, arguments: [String], modelLock: GigaModelFileLock? = nil,
         ready: @escaping () -> Void = {}, timedWords: (([RecognitionWord]) -> Void)? = nil, update: @escaping (String) -> Void,
         finished: @escaping (Result<String, Error>) -> Void) {
        worker = GigaWorkerTransport(executable: executable, arguments: arguments, modelLock: modelLock,
                                     ready: ready, timedWords: timedWords, update: update, finished: finished)
        worker.start()
    }

    /// Background producers apply backpressure to preserve the entire recording.
    func pushFile(_ samples: [Float]) throws { try worker.offerFile(samples) }

    /// Flushes all accepted audio before sending EOF. The result arrives through the finished callback.
    func finish() { worker.finishInput() }
    func cancel() { worker.cancel() }
    func waitForExit(timeout: DispatchTime) -> Bool { worker.waitForExit(timeout: timeout) }
    func notifyOnExit(_ completion: @escaping @MainActor @Sendable () -> Void) {
        worker.notifyOnExit(completion)
    }
    deinit { worker.cancel() }
}

private struct GigaWorkerError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

private final class GigaWorkerTransport: @unchecked Sendable {
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let diagnostics = Pipe()
    private let processQueue = DispatchQueue(label: "fari.giga.process", qos: .userInitiated)
    private let callbacks = DispatchQueue(label: "fari.giga.events", qos: .userInitiated)
    private let readers = DispatchGroup()
    private let processLifetime = DispatchGroup()
    // Accessed only on processQueue.
    private var recordedExit = false
    private var watchdog: DispatchSourceTimer?
    private var modelLock: GigaModelFileLock?

    // All mutable fields below belong to the condition. IO and client callbacks run without its lock.
    private let lock = NSCondition()
    private var packets: [[Float]] = []
    private var readIndex = 0
    private var sampleCount = 0
    private var writing = false
    private var closingInput = false
    private var inputDrained = false
    private var outcome: Result<String, Error>?
    private var finalText: String?
    private var ready = false
    private var lastActivity = ProcessInfo.processInfo.systemUptime
    private var stderrTail = Data()
    private var childExited = false
    private var pendingPartial: String?
    private var scheduledPartial = false
    private let timedWords: (([RecognitionWord]) -> Void)?
    private var readyCallback: (() -> Void)?
    private var update: ((String) -> Void)?
    private var finished: ((Result<String, Error>) -> Void)?

    init(executable: URL, arguments: [String], modelLock: GigaModelFileLock?, ready: @escaping () -> Void,
         timedWords: (([RecognitionWord]) -> Void)?,
         update: @escaping (String) -> Void,
         finished: @escaping (Result<String, Error>) -> Void) {
        process.executableURL = executable
        process.arguments = arguments
        process.standardInput = input
        process.standardOutput = output
        process.standardError = diagnostics
        var environment = ProcessInfo.processInfo.environment
        environment.removeValue(forKey: "PYTHONHOME")
        environment.removeValue(forKey: "PYTHONPATH")
        environment["HF_HUB_OFFLINE"] = "1"
        process.environment = environment
        self.modelLock = modelLock
        self.timedWords = timedWords
        self.readyCallback = ready
        self.update = update
        self.finished = finished
        processLifetime.enter()
    }

    func start() {
        processQueue.async { [self] in
            guard lock.withLock({ outcome == nil }) else { recordExit(); return }
            // Suppress SIGPIPE on this descriptor alone if Python exits while its stdin is in use.
            let fd = input.fileHandleForWriting.fileDescriptor
            let flags = fcntl(fd, F_GETFL)
            guard fcntl(fd, F_SETNOSIGPIPE, 1) == 0, flags >= 0, fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0 else {
                recordExit()
                complete(.failure(GigaWorkerError("Не удалось открыть аудиоканал Giga.")))
                return
            }
            process.terminationHandler = { [weak self] _ in
                guard let self else { return }
                self.processQueue.async {
                    self.recordExit()
                    self.lock.withLock { self.childExited = true }
                    // A fast exit may precede the final stdout read.
                    self.readers.notify(queue: self.processQueue) { self.processExited() }
                }
            }
            do { try process.run() }
            catch {
                recordExit()
                complete(.failure(GigaWorkerError("Не удалось запустить Giga. " + error.localizedDescription)))
                return
            }
            let pool = DispatchQueue.global(qos: .userInitiated)
            pool.async(group: readers) { self.readOutput() }
            pool.async(group: readers) { self.readDiagnostics() }
            pool.async { self.writeAudio() }
            let timer = DispatchSource.makeTimerSource(queue: processQueue)
            timer.schedule(deadline: .now() + 5, repeating: 5)
            timer.setEventHandler { [weak self] in self?.checkProgress() }
            watchdog = timer
            timer.resume()
        }
    }

    func waitForExit(timeout: DispatchTime) -> Bool { processLifetime.wait(timeout: timeout) == .success }

    func notifyOnExit(_ completion: @escaping @MainActor @Sendable () -> Void) {
        processLifetime.notify(queue: .main) { MainActor.assumeIsolated { completion() } }
    }

    private func recordExit() {
        guard !recordedExit else { return }
        recordedExit = true
        modelLock = nil
        processLifetime.leave()
    }

    func offerFile(_ samples: [Float]) throws {
        // Keep file producers at most four seconds ahead, even when handed an unusually large buffer.
        let limit = 64_000
        var offset = 0
        while offset < samples.count {
            let count = min(limit, samples.count - offset)
            let packet = count == samples.count ? samples : Array(samples[offset..<(offset + count)])
            lock.lock()
            while outcome == nil && !closingInput && sampleCount + count > limit { lock.wait() }
            if let outcome {
                lock.unlock()
                if case .failure(let error) = outcome { throw error }
                throw GigaWorkerError("Giga уже завершила обработку записи.")
            }
            if closingInput { lock.unlock(); throw GigaWorkerError("Подача звука в Giga уже завершена.") }
            enqueueLocked(packet)
            lock.unlock()
            offset += count
        }
    }

    private func enqueueLocked(_ packet: [Float]) {
        packets.append(packet)
        sampleCount += packet.count
        lock.broadcast()
    }

    func finishInput() {
        lock.withLock {
            closingInput = true
            lock.broadcast()
        }
    }

    func cancel() { complete(.failure(CancellationError())) }

    private func nextPacket() -> [Float]? {
        lock.lock()
        defer { lock.unlock() }
        writing = false
        while outcome == nil && !closingInput && sampleCount == 0 { lock.wait() }
        guard outcome == nil, readIndex < packets.count else { return nil }
        let packet = packets[readIndex]
        packets[readIndex] = []
        readIndex += 1
        if readIndex == packets.count {
            packets.removeAll(keepingCapacity: true)
            readIndex = 0
        } else if readIndex >= 256 {
            packets.removeFirst(readIndex)
            readIndex = 0
        }
        sampleCount -= packet.count
        writing = true
        lock.broadcast()
        return packet
    }

    private func writeAudio() {
        let handle = input.fileHandleForWriting
        defer { try? handle.close() }
        while let packet = nextPacket() {
            let pcm: [Int16] = packet.map {
                guard $0.isFinite else { return 0 }
                return Int16(max(-32768, min(32767, ($0 * 32768).rounded()))).littleEndian
            }
            let succeeded = pcm.withUnsafeBytes { bytes in
                guard let base = bytes.baseAddress else { return true }
                var offset = 0
                while offset < bytes.count {
                    let written = Darwin.write(handle.fileDescriptor, base.advanced(by: offset), bytes.count - offset)
                    if written < 0 && errno == EINTR { continue }
                    if written < 0 && errno == EAGAIN {
                        guard waitForIO(handle.fileDescriptor, events: Int16(POLLOUT)) else { return false }
                        continue
                    }
                    guard written > 0 else { return false }
                    offset += written
                    lock.withLock { lastActivity = ProcessInfo.processInfo.systemUptime }
                }
                return true
            }
            if !succeeded {
                // A worker can close stdin at the same time as it emits its specific error on stdout.
                processQueue.asyncAfter(deadline: .now() + 0.3) { [weak self] in
                    self?.complete(.failure(GigaWorkerError("Прервалась передача звука в Giga.")))
                }
                return
            }
        }
        lock.withLock { inputDrained = closingInput && outcome == nil }
    }

    private func readOutput() {
        var pending = Data()
        consume(output.fileHandleForReading) { bytes in
            var start = bytes.startIndex
            while start < bytes.endIndex {
                let newline = bytes[start...].firstIndex(of: 10)
                let end = newline ?? bytes.endIndex
                guard pending.count + end - start <= 16_777_216 else {
                    self.complete(.failure(GigaWorkerError("Слишком длинный ответ Giga.")))
                    pending.removeAll()
                    return false
                }
                pending.append(bytes[start..<end])
                guard let newline else { break }
                if !pending.isEmpty { self.receive(pending); pending.removeAll(keepingCapacity: true) }
                start = newline + 1
            }
            return true
        }
        if !pending.isEmpty { receive(pending) }
    }

    private func readDiagnostics() {
        consume(diagnostics.fileHandleForReading) { bytes in
            self.lock.withLock {
                self.stderrTail.append(bytes)
                if self.stderrTail.count > 4096 { self.stderrTail.removeFirst(self.stderrTail.count - 4096) }
            }
            return true
        }
    }

    private func consume(_ handle: FileHandle, body: (Data) -> Bool) {
        defer { try? handle.close() }
        var buffer = [UInt8](repeating: 0, count: 16_384)
        while waitForIO(handle.fileDescriptor, events: Int16(POLLIN)) {
            let count = buffer.withUnsafeMutableBytes { Darwin.read(handle.fileDescriptor, $0.baseAddress, $0.count) }
            if count < 0 && errno == EINTR { continue }
            guard count > 0, body(Data(buffer.prefix(count))) else { return }
        }
    }

    private func waitForIO(_ fd: Int32, events: Int16) -> Bool {
        var descriptor = pollfd(fd: fd, events: events, revents: 0)
        while lock.withLock({ outcome == nil }) {
            let count = poll(&descriptor, 1, 200)
            if count > 0 { return true }
            if count < 0 && errno != EINTR { return false }
            // A subprocess of Python can inherit a pipe even after the recognition worker has exited.
            if count == 0 && lock.withLock({ childExited }) { return false }
        }
        return false
    }

    private func receive(_ line: Data) {
        guard let event = try? JSONSerialization.jsonObject(with: line) as? [String: Any] else {
            complete(.failure(GigaWorkerError("Не удалось прочитать ответ Giga.")))
            return
        }
        if let message = event["error"] as? String {
            complete(.failure(Self.diagnostic(message)))
            return
        }
        if event["words"] != nil {
            struct WordPacket: Decodable { let words: [RecognitionWord] }
            guard let timedWords, let packet = try? JSONDecoder().decode(WordPacket.self, from: line) else {
                complete(.failure(GigaWorkerError("Не удалось прочитать временные границы слов Giga.")))
                return
            }
            lock.withLock {
                guard outcome == nil else { return }
                lastActivity = ProcessInfo.processInfo.systemUptime
                callbacks.async { timedWords(packet.words) }
            }
            return
        }
        guard event["ready"] as? Bool == true || event["partial"] is String || event["final"] is String else {
            complete(.failure(GigaWorkerError("Неизвестный ответ от среды Giga. Проверь ее версию.")))
            return
        }
        lock.lock()
        defer { lock.unlock() }
        guard outcome == nil else { return }
        lastActivity = ProcessInfo.processInfo.systemUptime
        if event["ready"] as? Bool == true {
            ready = true
            if let readyCallback {
                self.readyCallback = nil
                callbacks.async { readyCallback() }
            }
        }
        else if let text = event["partial"] as? String, finalText == nil {
            pendingPartial = text
            if !scheduledPartial {
                scheduledPartial = true
                callbacks.async { [self] in
                    let event = lock.withLock { () -> (String, (String) -> Void)? in
                        scheduledPartial = false
                        guard let partial = pendingPartial, let update else { return nil }
                        pendingPartial = nil
                        return (partial, update)
                    }
                    if let (partial, deliver) = event { deliver(partial) }
                }
            }
        } else if let text = event["final"] as? String {
            finalText = text.trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }

    private static func diagnostic(_ text: String) -> GigaWorkerError {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let lower = trimmed.lowercased()
        if ["out of memory", "cannot allocate", "not enough memory", "bad_alloc", "memoryerror"].contains(where: lower.contains) {
            return GigaWorkerError("Для этой модели Giga не хватает памяти. Освободи память и попробуй снова.")
        }
        return GigaWorkerError(trimmed.isEmpty ? "Не удалось выполнить распознавание Giga." : String(trimmed.suffix(900)))
    }

    private func processExited() {
        let (text, detail, drained) = lock.withLock { (finalText, String(decoding: stderrTail, as: UTF8.self), inputDrained) }
        if process.terminationReason == .exit, process.terminationStatus == 0, let text, drained {
            complete(.success(text))
        } else if process.terminationReason == .uncaughtSignal, process.terminationStatus == SIGKILL {
            complete(.failure(GigaWorkerError("macOS завершила процесс Giga. Возможно, модели не хватило оперативной памяти.")))
        } else if !detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            complete(.failure(Self.diagnostic(detail)))
        } else {
            complete(.failure(GigaWorkerError("Giga завершилась без расшифровки (код " + String(process.terminationStatus) + ").")))
        }
    }

    private func checkProgress() {
        let stalled = lock.withLock { () -> Bool in
            guard outcome == nil, !ready || closingInput || writing || sampleCount > 0 else { return false }
            let timeout: TimeInterval = ready ? 600 : 180
            return ProcessInfo.processInfo.systemUptime - lastActivity > timeout
        }
        if stalled { complete(.failure(GigaWorkerError("Модель Giga слишком долго не отвечает. Проверь доступную память и повтори запись."))) }
    }

    private func complete(_ result: Result<String, Error>) {
        lock.lock()
        guard outcome == nil else { lock.unlock(); return }
        outcome = result
        packets.removeAll()
        readIndex = 0
        sampleCount = 0
        let completion = finished
        finished = nil
        readyCallback = nil
        if case .failure = result {
            pendingPartial = nil
            update = nil
        }
        lock.broadcast()
        callbacks.async { [self] in
            lock.withLock { update = nil }
            completion?(result)
        }
        lock.unlock()

        processQueue.async { [self] in
            watchdog?.cancel()
            watchdog = nil
            guard process.isRunning else { return }
            process.terminate()
            processQueue.asyncAfter(deadline: .now() + 1) { [self] in
                if process.isRunning { Darwin.kill(process.processIdentifier, SIGKILL) }
            }
        }
    }
}
