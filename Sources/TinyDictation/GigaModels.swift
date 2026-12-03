import Darwin
import Foundation

enum SpeechModel: String, CaseIterable, Hashable {
    case tiny = "tiny"
    case gigaV4 = "gigaam-v4"
    case gigaMultilingual = "gigaam-multilingual-v2"

    var title: String {
        switch self {
        case .tiny: return "tinyASR"
        case .gigaV4: return "GigaAM v4"
        case .gigaMultilingual: return "GigaAM Multilingual v2"
        }
    }

    var detail: String {
        switch self {
        case .tiny: return "Встроенная модель для диктовки и расшифровки файлов."
        case .gigaV4: return "Модель для диктовки и расшифровки файлов. После загрузки работает на этом Mac."
        case .gigaMultilingual: return "Многоязычная модель. После загрузки работает на этом Mac."
        }
    }
}

struct ModelStorageEntry: Identifiable, Equatable {
    let model: SpeechModel
    let directory: URL
    let byteCount: Int64

    var id: SpeechModel { model }
    var formattedSize: String { ByteCountFormatter.string(fromByteCount: byteCount, countStyle: .file) }
}

enum GigaPaths {
    static let root: URL = {
        let files = FileManager.default
        let support = files.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? files.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support", isDirectory: true)
        return support.appendingPathComponent("Fari/Giga", isDirectory: true)
    }()

    #if arch(arm64)
    private static let architecture = "arm64"
    #else
    private static let architecture = "x86_64"
    #endif

    private static let runtimeName = "runtime-\(architecture)"
    private static let resources = Bundle.main.resourceURL ?? Bundle.main.bundleURL
    static let installer = resources.appendingPathComponent("Giga/giga-install.sh")
    static let worker = resources.appendingPathComponent("Runtime/giga_worker.py")
    static let runtime = root.appendingPathComponent(runtimeName, isDirectory: true)
    static let python = runtime.appendingPathComponent("venv/bin/python")
    static let runtimeMarker = runtime.appendingPathComponent("ready.json")

    static func modelDirectory(_ model: SpeechModel, under base: URL = root) -> URL {
        base.appendingPathComponent("models/\(model.rawValue)", isDirectory: true)
    }

    static func modelLock(_ model: SpeechModel, under base: URL = root) -> URL {
        base.appendingPathComponent(".\(model.rawValue).lock")
    }

    static func modelMarker(_ model: SpeechModel) -> URL { modelDirectory(model).appendingPathComponent("ready.json") }

    private struct Manifest: Decodable {
        struct Snapshot: Decodable {
            struct File: Decodable { let name: String; let size: Int }
            let revision: String
            let files: [File]
        }
        struct Runtime: Decodable { let requirements_sha256: String }
        let v4: Snapshot
        let multilingual: Snapshot
        let runtimes: [String: Runtime]

        enum CodingKeys: String, CodingKey {
            case v4 = "gigaam-v4"
            case multilingual = "gigaam-multilingual-v2"
            case runtimes = "_runtime"
        }
    }

    private struct RuntimeMarker: Decodable {
        let schema: Int
        let python: String
        let architecture: String
        let requirements_sha256: String
    }

    private struct ModelMarker: Decodable { let schema: Int; let model: String; let revision: String }

    private static let manifest: Manifest? = {
        let file = resources.appendingPathComponent("Giga/giga-manifest.json")
        guard let data = try? Data(contentsOf: file) else { return nil }
        return try? JSONDecoder().decode(Manifest.self, from: data)
    }()

    static func isInstalled(_ model: SpeechModel, under base: URL = root) -> Bool {
        if model == .tiny { return true }
        guard let manifest, let expectedRuntime = manifest.runtimes[architecture] else { return false }
        let snapshot = model == .gigaV4 ? manifest.v4 : manifest.multilingual
        let runtimeDir = base.appendingPathComponent(runtimeName, isDirectory: true)
        let modelDir = modelDirectory(model, under: base)
        guard let runtime: RuntimeMarker = marker(at: runtimeDir),
              runtime.schema == 1, runtime.python == "3.11.15", runtime.architecture == architecture,
              runtime.requirements_sha256 == expectedRuntime.requirements_sha256,
              FileManager.default.isExecutableFile(atPath: runtimeDir.appendingPathComponent("venv/bin/python").path),
              let installed: ModelMarker = marker(at: modelDir), installed.schema == 1,
              installed.model == model.rawValue, installed.revision == snapshot.revision,
              !snapshot.files.isEmpty else { return false }
        // The installer verifies hashes before publishing ready.json. A later model selection only
        // checks the manifest, marker and file sizes instead of rereading gigabytes of weights.
        return snapshot.files.allSatisfy { expected in
            let file = modelDir.appendingPathComponent(expected.name)
            guard let info = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]) else { return false }
            return info.isRegularFile == true && info.fileSize == expected.size
        }
    }

    private static func marker<T: Decodable>(at directory: URL) -> T? {
        let file = directory.appendingPathComponent("ready.json")
        guard let info = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
              info.isRegularFile == true, let size = info.fileSize, (2...65_536).contains(size),
              let data = try? Data(contentsOf: file) else { return nil }
        return try? JSONDecoder().decode(T.self, from: data)
    }
}

private struct GigaInstallError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

/// Lock files live outside the weights so that removing a model keeps the same lock inode.
final class GigaModelFileLock: Sendable {
    private let descriptor: Int32

    init(_ url: URL, operation: Int32, busyMessage: String) throws {
        let handle = Darwin.open(url.path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0o600)
        guard handle >= 0 else { throw GigaInstallError("Не удалось открыть хранилище моделей GigaAM.") }
        while flock(handle, operation | LOCK_NB) != 0 {
            let code = errno
            if code == EINTR { continue }
            Darwin.close(handle)
            if code == EWOULDBLOCK { throw GigaInstallError(busyMessage) }
            throw GigaInstallError("Не удалось получить доступ к хранилищу моделей GigaAM.")
        }
        descriptor = handle
    }

    deinit { Darwin.close(descriptor) }
}

@MainActor
final class GigaModelManager {
    private let root: URL
    private let installer: URL
    private var running: GigaInstallProcess?

    init(root: URL = GigaPaths.root, installer: URL = GigaPaths.installer) {
        self.root = root
        self.installer = installer
    }

    func installedModels() -> Set<SpeechModel> {
        Set(SpeechModel.allCases.filter { GigaPaths.isInstalled($0, under: root) })
    }

    func storageEntries() -> [ModelStorageEntry] {
        SpeechModel.allCases.compactMap { model in
            guard let directory = storedDirectory(model) else { return nil }
            let keys: Set<URLResourceKey> = [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]
            guard let files = FileManager.default.enumerator(at: directory, includingPropertiesForKeys: Array(keys)) else {
                return nil
            }
            var bytes: Int64 = 0
            for case let file as URL in files {
                guard let info = try? file.resourceValues(forKeys: keys) else { continue }
                if info.isSymbolicLink == true { files.skipDescendants(); continue }
                if info.isRegularFile == true, let size = info.fileSize { bytes += Int64(size) }
            }
            return ModelStorageEntry(model: model, directory: directory, byteCount: bytes)
        }
    }

    func remove(_ model: SpeechModel) throws {
        guard model != .tiny else { throw GigaInstallError("tinyASR встроена в приложение.") }
        guard running == nil else { throw GigaInstallError("Дождись завершения текущей установки.") }
        guard storedDirectory(model) != nil else { throw GigaInstallError("Папка \(model.title) недоступна.") }
        let installLock = try GigaModelFileLock(root.appendingPathComponent(".install.lock"), operation: LOCK_EX,
                                               busyMessage: "Дождись завершения установки GigaAM.")
        let modelLock = try GigaModelFileLock(GigaPaths.modelLock(model, under: root), operation: LOCK_EX,
                                             busyMessage: "Модель \(model.title) сейчас используется.")
        try withExtendedLifetime((installLock, modelLock)) {
            guard let directory = storedDirectory(model) else { throw GigaInstallError("Папка \(model.title) недоступна.") }
            let staged = directory.deletingLastPathComponent().appendingPathComponent(".deleting-\(UUID().uuidString)")
            let files = FileManager.default
            // Renaming clears the installed location atomically. Restore it if deleting the staged files fails.
            try files.moveItem(at: directory, to: staged)
            do { try files.removeItem(at: staged) }
            catch {
                try files.moveItem(at: staged, to: directory)
                throw error
            }
        }
    }

    private func storedDirectory(_ model: SpeechModel) -> URL? {
        guard model != .tiny else { return nil }
        let directory = GigaPaths.modelDirectory(model, under: root)
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isSymbolicLinkKey]
        for component in [root, directory.deletingLastPathComponent(), directory] {
            guard let info = try? component.resourceValues(forKeys: keys),
                  info.isDirectory == true, info.isSymbolicLink == false else { return nil }
        }
        return directory
    }

    func install(_ model: SpeechModel, progress: @escaping (String) -> Void,
                 completion: @escaping (Result<Void, Error>) -> Void) {
        guard !GigaPaths.isInstalled(model, under: root) else { completion(.success(())); return }
        guard running == nil else {
            completion(.failure(GigaInstallError("Дождитесь завершения текущей установки.")))
            return
        }
        guard FileManager.default.isReadableFile(atPath: installer.path) else {
            completion(.failure(GigaInstallError("В приложении отсутствует установщик GigaAM.")))
            return
        }
        let task = GigaInstallProcess(installer: installer, root: root, model: model)
        running = task
        progress("Подготовка установки…")
        let root = self.root
        DispatchQueue.global(qos: .utility).async { [weak self] in
            let result = Result<Void, Error> {
                try task.run { message in
                    DispatchQueue.main.async { [weak self] in
                        guard self?.running === task, !task.isCancelled else { return }
                        progress(message)
                    }
                }
                guard GigaPaths.isInstalled(model, under: root) else {
                    throw GigaInstallError("Установщик завершился, но файлы модели еще не готовы. Повторите установку.")
                }
            }
            DispatchQueue.main.async { [weak self] in
                if self?.running === task { self?.running = nil }
                completion(result)
            }
        }
    }

    func cancel() { running?.cancel() }
    deinit { running?.cancel() }
}

// A dedicated process group lets cancellation stop the installer and its downloader together.
private final class GigaInstallProcess: @unchecked Sendable {
    private let installer: URL
    private let root: URL
    private let model: SpeechModel
    private let lock = NSLock()
    private var pid: pid_t = 0
    private var cancelled = false

    init(installer: URL, root: URL, model: SpeechModel) {
        self.installer = installer
        self.root = root
        self.model = model
    }

    var isCancelled: Bool { lock.withLock { cancelled } }

    func cancel() {
        let active = lock.withLock {
            cancelled = true
            return pid
        }
        if active > 0 { terminate(active) }
    }

    private func terminate(_ active: pid_t) {
        signalGroup(active, signal: SIGTERM)
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 2) { [weak self] in
            self?.signalGroup(active, signal: SIGKILL)
        }
    }

    private func signalGroup(_ active: pid_t, signal: Int32) {
        lock.withLock {
            if pid == active { _ = kill(-active, signal) }
        }
    }

    func run(progress: (String) -> Void) throws {
        guard !isCancelled else { throw CancellationError() }
        var fds = [Int32](repeating: -1, count: 2)
        guard pipe(&fds) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        let input = FileHandle(fileDescriptor: fds[0], closeOnDealloc: true)
        let output = FileHandle(fileDescriptor: fds[1], closeOnDealloc: true)
        let child = try launch(output: output.fileDescriptor)
        try? output.close()
        let alreadyCancelled = lock.withLock {
            pid = child
            return cancelled
        }
        if alreadyCancelled { terminate(child) }
        var report = InstallReport()
        var buffer = [UInt8](repeating: 0, count: 8192)
        while true {
            // FileHandle.read(upToCount:) can wait for a full buffer on a pipe. One POSIX read
            // returns as soon as the installer flushes a progress line.
            let count = buffer.withUnsafeMutableBytes { Darwin.read(input.fileDescriptor, $0.baseAddress, $0.count) }
            if count > 0 { report.accept(Data(buffer.prefix(count)), progress: progress) }
            else if count == 0 { break }
            else if errno != EINTR { signalGroup(child, signal: SIGKILL); break }
        }
        report.finish(progress: progress)
        var status: Int32 = 0
        var waited: pid_t
        repeat { waited = waitpid(child, &status, 0) } while waited < 0 && errno == EINTR
        let stopped = lock.withLock {
            if cancelled { _ = kill(-child, SIGKILL) }
            pid = 0
            return cancelled
        }
        if stopped { throw CancellationError() }
        guard waited == child, status == 0 else {
            throw GigaInstallError(report.errorText ?? report.lastDiagnostic ?? "Установка GigaAM не удалась. Повторите попытку.")
        }
    }

    private func launch(output: Int32) throws -> pid_t {
        func check(_ code: Int32) throws {
            if code != 0 { throw POSIXError(POSIXErrorCode(rawValue: code) ?? .EIO) }
        }
        var attributes: posix_spawnattr_t?
        try check(posix_spawnattr_init(&attributes))
        defer { posix_spawnattr_destroy(&attributes) }
        try check(posix_spawnattr_setflags(&attributes, Int16(bitPattern: UInt16(POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_CLOEXEC_DEFAULT))))
        try check(posix_spawnattr_setpgroup(&attributes, 0))
        var actions: posix_spawn_file_actions_t?
        try check(posix_spawn_file_actions_init(&actions))
        defer { posix_spawn_file_actions_destroy(&actions) }
        try check(posix_spawn_file_actions_addopen(&actions, STDIN_FILENO, "/dev/null", O_RDONLY, 0))
        try check(posix_spawn_file_actions_adddup2(&actions, output, STDOUT_FILENO))
        try check(posix_spawn_file_actions_adddup2(&actions, output, STDERR_FILENO))
        let strings = ["/bin/bash", installer.path, model.rawValue, root.path]
        var argv = strings.map { strdup($0) } + [nil]
        defer { for pointer in argv { free(pointer) } }
        let files = FileManager.default
        let environment = ["HOME=\(files.homeDirectoryForCurrentUser.path)", "TMPDIR=\(files.temporaryDirectory.path)",
                           "PATH=/usr/bin:/bin:/usr/sbin:/sbin", "LANG=en_US.UTF-8", "LC_ALL=en_US.UTF-8"]
        var envp = environment.map { strdup($0) } + [nil]
        defer { for pointer in envp { free(pointer) } }
        var child: pid_t = 0
        try check(posix_spawn(&child, "/bin/bash", &actions, &attributes, &argv, &envp))
        return child
    }
}

private struct InstallReport {
    private struct Entry: Decodable {
        let message: String
        let fraction: Double?
        let error: Bool?
    }

    private var line = Data()
    private var oversized = false
    private var lastProgress: String?
    var errorText: String?
    var lastDiagnostic: String?

    mutating func accept(_ chunk: Data, progress: (String) -> Void) {
        for byte in chunk {
            if byte == 10 || byte == 13 { finish(progress: progress) }
            else if line.count < 8192 { line.append(byte) }
            else { oversized = true }
        }
    }

    mutating func finish(progress: (String) -> Void) {
        defer { line.removeAll(keepingCapacity: true); oversized = false }
        guard !oversized, !line.isEmpty else { return }
        if let entry = try? JSONDecoder().decode(Entry.self, from: line) {
            var message = String(entry.message.trimmingCharacters(in: .whitespacesAndNewlines).prefix(400))
            guard !message.isEmpty else { return }
            if entry.error == true { errorText = message; return }
            if let fraction = entry.fraction, fraction.isFinite, (0...1).contains(fraction) {
                message += " · \(Int((fraction * 100).rounded()))%"
            }
            guard message != lastProgress else { return }
            lastProgress = message
            progress(message)
        } else if let raw = String(data: line, encoding: .utf8) {
            let message = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if !message.isEmpty { lastDiagnostic = String(message.prefix(300)) }
        }
    }
}
