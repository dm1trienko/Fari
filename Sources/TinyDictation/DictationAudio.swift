import Darwin
import Foundation

/// Private 16 kHz mono PCM archive. The UUID is shared with the history row.
/// A live writer holds an exclusive flock. Recovery skips busy files (EWOULDBLOCK).
final class DictationAudio: @unchecked Sendable {
    private static let headerBytes: Int64 = 44
    private static let sampleRate = 16_000
    private static let maxBytes = (Int64(UInt32.max) - 36) & ~1
    private let queue = DispatchQueue(label: "fari.history.wav", qos: .utility)
    private let lock = NSLock()
    private var accepting = true
    private var queuedSamples = 0
    private var overloaded = false
    private var onFailure: (@Sendable () -> Void)?

    // Only the writer queue touches these after init. No file operations in append().
    private let path: URL
    private var fd: Int32
    private var byteCount: Int64 = 0
    private var writeError: Error?
    private var checkpointPending = false

    static func url(id: UUID, directory: URL) -> URL {
        directory.appendingPathComponent(id.uuidString.lowercased() + ".wav")
    }

    // Before the first SQLite commit a crash can leave only the WAV. Store just the
    // recording policy and engine on its inode before accepting the first packet.
    struct RecoveryInfo: Codable {
        let modelID: String
        let temporary: Bool
    }

    private static let attribute = "local.eremey.fari.recovery"

    func remember(modelID: String, temporary: Bool) {
        let info = RecoveryInfo(modelID: modelID, temporary: temporary)
        guard let data = try? JSONEncoder().encode(info) else { return }
        _ = data.withUnsafeBytes { fsetxattr(fd, Self.attribute, $0.baseAddress, $0.count, 0, 0) }
    }

    static func recoveryInfo(at url: URL) -> RecoveryInfo? {
        var bytes = [UInt8](repeating: 0, count: 512)
        let size = bytes.withUnsafeMutableBytes {
            getxattr(url.path, attribute, $0.baseAddress, $0.count, 0, XATTR_NOFOLLOW)
        }
        guard size > 0 else { return nil }
        return try? JSONDecoder().decode(RecoveryInfo.self, from: Data(bytes.prefix(size)))
    }

    init(id: UUID, directory: URL, onFailure: @escaping @Sendable () -> Void = {}) throws {
        self.onFailure = onFailure
        path = Self.url(id: id, directory: directory)
        guard directory.isFileURL else { throw POSIXError(.EINVAL) }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        let parent = try Self.openDirectory(directory)
        defer { Darwin.close(parent) }
        // O_EXLOCK takes the flock atomically with creation. A second instance cannot
        // mistake an uninitialized or partially written archive for an abandoned one.
        let file = openat(parent, path.lastPathComponent,
                          O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW | O_EXLOCK | O_NONBLOCK, 0o600)
        guard file >= 0 else { throw Self.ioError() }
        do {
            try Self.writeHeader(fd: file, bytes: 0)
        } catch {
            unlinkat(parent, path.lastPathComponent, 0)
            Darwin.close(file)
            throw error
        }
        fd = file
    }

    deinit { if fd >= 0 { Darwin.close(fd) } }

    func append(_ pcm: [Float]) {
        guard !pcm.isEmpty else { return }
        lock.withLock {
            guard accepting else { return }
            // Keep at most eight seconds queued even if the disk stalls. A gap must
            // never splice later words into the middle of an apparently intact WAV.
            guard pcm.count <= Self.sampleRate * 8 - queuedSamples else {
                overloaded = true
                accepting = false
                reportFailureLocked()
                return
            }
            queuedSamples += pcm.count
            queue.async {
                defer { self.lock.withLock { self.queuedSamples -= pcm.count } }
                guard self.writeError == nil else { return }
                do {
                    guard Int64(pcm.count) * 2 <= Self.maxBytes - self.byteCount else { throw POSIXError(.EFBIG) }
                    let samples = pcm.map { sample -> Int16 in
                        guard sample.isFinite else { return 0 }
                        return Int16(max(-32768, min(32767, (sample * 32768).rounded()))).littleEndian
                    }
                    try samples.withUnsafeBytes {
                        try Self.writeAll($0, fd: self.fd, offset: Self.headerBytes + self.byteCount)
                    }
                    self.byteCount += Int64(samples.count) * 2
                    self.scheduleCheckpoint()
                } catch {
                    self.writeError = error
                    self.lock.withLock {
                        self.accepting = false
                        self.reportFailureLocked()
                    }
                }
            }
        }
    }

    // A stalled disk queue must not delay the overload notice or block the tap.
    private func reportFailureLocked() {
        guard let callback = onFailure else { return }
        onFailure = nil
        DispatchQueue.global(qos: .userInitiated).async(execute: callback)
    }

    private func scheduleCheckpoint() {
        guard !checkpointPending else { return }
        checkpointPending = true
        queue.asyncAfter(deadline: .now() + 1) { [weak self] in
            guard let self, self.fd >= 0 else { return }
            self.checkpointPending = false
            do {
                try Self.writeHeader(fd: self.fd, bytes: self.byteCount)
                try Self.sync(self.fd)
            } catch {
                // Continue saving samples and retry at the next checkpoint or finish.
                self.lock.withLock { self.reportFailureLocked() }
            }
        }
    }

    /// Drain all accepted packets. Invoke off the main thread after stopping capture.
    /// A failed write leaves a playable prefix whenever possible. repair() can retry.
    @discardableResult
    func finish() throws -> Bool {
        lock.withLock { accepting = false }
        return try queue.sync {
            guard fd >= 0 else { throw POSIXError(.EBADF) }
            defer { Darwin.close(fd); fd = -1 }
            let saved = try Self.finalize(fd: fd, path: path)
            if let writeError { throw writeError }
            if overloaded { throw POSIXError(.ENOBUFS) }
            return saved
        }
    }

    /// A crash may leave an older header or half a sample. The file length is authoritative.
    /// Missing and empty files return false. A live file throws EWOULDBLOCK and is left alone.
    static func repair(id: UUID, directory: URL) throws -> Bool {
        guard directory.isFileURL else { throw POSIXError(.EINVAL) }
        let path = url(id: id, directory: directory)
        let parent: Int32
        do { parent = try openDirectory(directory) }
        catch let e as POSIXError where e.code == .ENOENT { return false }
        defer { Darwin.close(parent) }
        let file = openat(parent, path.lastPathComponent, O_RDWR | O_CLOEXEC | O_NOFOLLOW | O_EXLOCK | O_NONBLOCK)
        if file < 0 && errno == ENOENT { return false }
        guard file >= 0 else { throw ioError() }
        defer { Darwin.close(file) }
        return try finalize(fd: file, path: path)
    }

    private static func openDirectory(_ directory: URL) throws -> Int32 {
        let parent = Darwin.open(directory.path, O_RDONLY | O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW)
        guard parent >= 0 else { throw ioError() }
        var info = stat()
        guard fstat(parent, &info) == 0, info.st_uid == geteuid(),
              info.st_mode & 0o777 == 0o700 || fchmod(parent, 0o700) == 0 else {
            Darwin.close(parent)
            throw POSIXError(.EACCES)
        }
        return parent
    }

    private static func finalize(fd: Int32, path: URL) throws -> Bool {
        var info = stat()
        guard fstat(fd, &info) == 0 else { throw ioError() }
        guard info.st_mode & S_IFMT == S_IFREG, info.st_uid == geteuid(), info.st_nlink == 1 else {
            throw POSIXError(.EACCES)
        }
        if info.st_mode & 0o777 != 0o600, fchmod(fd, 0o600) != 0 { throw ioError() }
        let bytes = max(0, info.st_size - headerBytes) & ~1
        guard bytes > 0 else {
            guard unlink(path.path) == 0 || errno == ENOENT else { throw ioError() }
            return false
        }
        guard bytes <= maxBytes else { throw POSIXError(.EFBIG) }
        if info.st_size != headerBytes + bytes, ftruncate(fd, headerBytes + bytes) != 0 { throw ioError() }
        try writeHeader(fd: fd, bytes: bytes)
        try sync(fd)
        return true
    }

    private static func sync(_ fd: Int32) throws {
        // Some file systems do not implement a drive-cache flush. Still ask the OS
        // to persist the data in that case, and surface actual I/O failures.
        if fcntl(fd, F_FULLFSYNC) == 0 { return }
        guard errno == EINVAL || errno == ENOTSUP || errno == ENOTTY else { throw ioError() }
        guard fsync(fd) == 0 else { throw ioError() }
    }

    private static func writeHeader(fd: Int32, bytes: Int64) throws {
        var header = Data()
        func put<T: FixedWidthInteger>(_ n: T) {
            withUnsafeBytes(of: n.littleEndian) { header.append(contentsOf: $0) }
        }
        header.append(contentsOf: "RIFF".utf8)
        put(UInt32(bytes + 36))
        header.append(contentsOf: "WAVEfmt ".utf8)
        put(UInt32(16))
        put(UInt16(1)) // linear PCM
        put(UInt16(1)) // mono
        put(UInt32(sampleRate))
        put(UInt32(sampleRate * 2))
        put(UInt16(2))
        put(UInt16(16))
        header.append(contentsOf: "data".utf8)
        put(UInt32(bytes))
        try header.withUnsafeBytes { try writeAll($0, fd: fd, offset: 0) }
    }

    private static func writeAll(_ buffer: UnsafeRawBufferPointer, fd: Int32, offset: Int64) throws {
        guard let start = buffer.baseAddress else { return }
        var done = 0
        while done < buffer.count {
            let n = pwrite(fd, start.advanced(by: done), buffer.count - done, offset + Int64(done))
            if n < 0 && errno == EINTR { continue }
            guard n > 0 else { throw n == 0 ? POSIXError(.EIO) : ioError() }
            done += n
        }
    }

    private static func ioError() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
}
