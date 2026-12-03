import Darwin
import Foundation

/// Delivers accepted audio in order, even while the recognizer is starting or consuming a backlog.
/// The audio tap only enqueues bounded memory. Disk work and sink backpressure have separate queues.
final class LivePCMBuffer: @unchecked Sendable {
    enum Failure: LocalizedError {
        case storage, backlog, recognizer

        var errorDescription: String? {
            switch self {
            case .storage: return "Не удалось сохранить звук во временном буфере."
            case .backlog: return "Временный аудиобуфер не успевает сохранить звук."
            case .recognizer: return "Движок не смог принять накопленный звук."
            }
        }
    }

    private struct Sink {
        let push: ([Float]) throws -> Void
        let finish: () -> Void
    }

    private enum Next {
        case memory(Sink, [Float])
        case disk(Sink, PCMSpool, Int64, Int)
        case finish(Sink)
        case idle
    }

    private let lock = NSLock()
    private let diskQueue = DispatchQueue(label: "fari.live-pcm.disk", qos: .userInitiated)
    private let sinkQueue = DispatchQueue(label: "fari.live-pcm.sink", qos: .userInitiated)
    private let onFailure: () -> Void
    private let directory: URL
    private let maximumQueuedSamples: Int

    private var inbox: [[Float]] = []
    private var queuedSamples = 0
    private var spool: PCMSpool?
    private var writtenSamples: Int64 = 0
    private var readSamples: Int64 = 0
    private var writerRunning = false
    private var readerRunning = false
    private var canWrite = true
    private var canRead = true
    private var receivedAudio = false
    private var finishRequested = false
    private var closed = false
    private var problem: Failure?
    private var sink: Sink?

    // Four seconds of ingress protect the tap during brief disk stalls. Total recording length
    // is limited by available storage, not by this in-memory backlog.
    init(maximumQueuedSamples: Int = 64_000, directory: URL = FileManager.default.temporaryDirectory,
         onFailure: @escaping () -> Void = {}) {
        precondition(maximumQueuedSamples > 0)
        self.maximumQueuedSamples = maximumQueuedSamples
        self.directory = directory
        self.onFailure = onFailure
    }

    var failure: Failure? { lock.withLock { problem } }

    func append(_ pcm: [Float]) {
        guard !pcm.isEmpty else { return }
        lock.withLock {
            guard !closed, !finishRequested, problem == nil else { return }
            guard pcm.count <= maximumQueuedSamples - queuedSamples else {
                reportLocked(.backlog)
                return
            }
            receivedAudio = true
            inbox.append(pcm)
            queuedSamples += pcm.count
            scheduleLocked()
        }
    }

    func attach(push: @escaping ([Float]) throws -> Void, finish: @escaping () -> Void) {
        lock.withLock {
            guard !closed, sink == nil else { return }
            sink = Sink(push: push, finish: finish)
            scheduleLocked()
        }
    }

    /// The cutoff is synchronous. Draining and the sink's EOF happen on the sink queue.
    @discardableResult
    func finish() -> Bool {
        lock.withLock {
            guard !closed, !finishRequested else { return receivedAudio }
            finishRequested = true
            if !receivedAudio { closeLocked() }
            else { scheduleLocked() }
            return receivedAudio
        }
    }

    func cancel() {
        lock.withLock {
            receivedAudio = false
            closeLocked()
        }
    }

    private var shouldSpill: Bool {
        canWrite && !inbox.isEmpty && (sink == nil || queuedSamples >= min(16_000, maximumQueuedSamples))
    }

    private func scheduleLocked() {
        guard !closed else { return }
        if !writerRunning, shouldSpill {
            writerRunning = true
            diskQueue.async { self.writeAudio() }
        }
        let canReadNow = readSamples < writtenSamples ||
            ((!writerRunning || !canRead) && (!inbox.isEmpty || finishRequested))
        if !readerRunning, sink != nil, canReadNow {
            readerRunning = true
            sinkQueue.async { self.deliverAudio() }
        }
    }

    private func writeAudio() {
        defer {
            lock.withLock {
                writerRunning = false
                scheduleLocked()
            }
        }
        while let (batch, existing) = lock.withLock({ takeWriteBatchLocked() }) {
            var pending = batch[...]
            do {
                let file = try existing ?? PCMSpool(directory: directory)
                while let packet = pending.first {
                    guard let offset = lock.withLock({ () -> Int64? in
                        guard !closed, canWrite else { return nil }
                        return writtenSamples
                    }) else { return }
                    try file.write(packet, at: offset)
                    lock.withLock {
                        guard !closed, canWrite else { return }
                        spool = file
                        writtenSamples += Int64(packet.count)
                        queuedSamples -= packet.count
                        scheduleLocked()
                    }
                    pending = pending.dropFirst()
                }
            } catch {
                lock.withLock {
                    if !closed, canWrite {
                        // Only committed writes advance the readable length. Keep the unwritten
                        // prefix in RAM so a disk failure can still yield a partial transcript.
                        inbox.insert(contentsOf: pending, at: 0)
                        canWrite = false
                        reportLocked(.storage)
                    }
                }
                return
            }
        }
    }

    private func takeWriteBatchLocked() -> ([[Float]], PCMSpool?)? {
        guard !closed, shouldSpill else { return nil }
        let batch = inbox
        inbox = []
        return (batch, spool)
    }

    private func deliverAudio() {
        while true {
            switch lock.withLock({ nextLocked() }) {
            case .idle:
                return
            case .finish(let sink):
                sink.finish()
                return
            case .memory(let sink, let samples):
                if !deliver(samples, to: sink) { return }
            case .disk(let sink, let file, let offset, let count):
                do {
                    let samples = try file.read(at: offset, count: count)
                    lock.withLock { readSamples += Int64(samples.count) }
                    if !deliver(samples, to: sink) { return }
                } catch {
                    lock.withLock {
                        guard !closed else { return }
                        // A read failure creates a gap. Do not send newer audio after that gap.
                        canRead = false
                        canWrite = false
                        readSamples = writtenSamples
                        inbox = []
                        queuedSamples = 0
                        reportLocked(.storage)
                    }
                }
            }
        }
    }

    private func nextLocked() -> Next {
        guard !closed, let sink else {
            readerRunning = false
            return .idle
        }
        if canRead, let spool, writtenSamples > readSamples {
            return .disk(sink, spool, readSamples, Int(min(8_000, writtenSamples - readSamples)))
        }
        if !writerRunning || !canRead {
            if spool != nil {
                // Once the last stored samples have drained, close the anonymous file.
                spool = nil
                writtenSamples = 0
                readSamples = 0
            }
            if let packet = inbox.first {
                inbox.removeFirst()
                queuedSamples -= packet.count
                return .memory(sink, packet)
            }
            if finishRequested {
                closeLocked()
                return .finish(sink)
            }
        }
        readerRunning = false
        return .idle
    }

    private func deliver(_ samples: [Float], to sink: Sink) -> Bool {
        guard lock.withLock({ !closed }) else { return false }
        do {
            try sink.push(samples)
            return true
        } catch {
            lock.withLock {
                guard !closed else { return }
                reportLocked(.recognizer)
                receivedAudio = false
                closeLocked()
            }
            return false
        }
    }

    private func reportLocked(_ failure: Failure) {
        guard problem == nil else { return }
        problem = failure
        DispatchQueue.main.async(execute: onFailure)
    }

    private func closeLocked() {
        closed = true
        inbox = []
        queuedSamples = 0
        sink = nil
        spool = nil
    }
}

private final class PCMSpool {
    private static let cleanup = DispatchQueue(label: "fari.live-pcm.cleanup", qos: .utility)
    private let fd: Int32

    init(directory: URL) throws {
        var path = Array(directory.appendingPathComponent("fari-dictation.XXXXXX").path.utf8CString)
        let descriptor = mkostemp(&path, O_CLOEXEC)
        guard descriptor >= 0 else { throw LivePCMBuffer.Failure.storage }
        // mkostemp uses mode 0600. The anonymous inode lives only until the last open descriptor closes.
        guard unlink(&path) == 0 else {
            Darwin.close(descriptor)
            try? FileManager.default.removeItem(atPath: String(cString: path))
            throw LivePCMBuffer.Failure.storage
        }
        fd = descriptor
    }

    deinit {
        let descriptor = fd
        Self.cleanup.async { Darwin.close(descriptor) }
    }

    func write(_ samples: [Float], at offset: Int64) throws {
        try samples.withUnsafeBytes { bytes in
            guard let base = bytes.baseAddress else { return }
            try transfer(bytes.count, at: offset) { written, remaining, position in
                Darwin.pwrite(fd, base.advanced(by: written), remaining, position)
            }
        }
    }

    func read(at offset: Int64, count: Int) throws -> [Float] {
        var samples = [Float](repeating: 0, count: count)
        try samples.withUnsafeMutableBytes { bytes in
            guard let base = bytes.baseAddress else { return }
            try transfer(bytes.count, at: offset) { read, remaining, position in
                Darwin.pread(fd, base.advanced(by: read), remaining, position)
            }
        }
        return samples
    }

    private func transfer(_ count: Int, at samples: Int64, io: (Int, Int, off_t) -> Int) throws {
        let start = samples * Int64(MemoryLayout<Float>.stride)
        var transferred = 0
        while transferred < count {
            let bytes = io(transferred, count - transferred, start + Int64(transferred))
            if bytes > 0 { transferred += bytes }
            else if bytes != -1 || errno != EINTR { throw LivePCMBuffer.Failure.storage }
        }
    }
}
