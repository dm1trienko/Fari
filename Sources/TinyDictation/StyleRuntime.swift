import CryptoKit
import Darwin
import Foundation

/// The text editor runs in a separate process and receives text only over a private Unix socket.
enum StyleRuntime {
    static var isSupported: Bool { StyleAssets.runtime != nil }
    static var downloadSize: Int64? { StyleAssets.runtime.map { StyleAssets.modelBytes + $0.bytes } }
    static var isInstalled: Bool { StyleAssets()?.isInstalled == true }
    static var installedWeights: URL? {
        guard let assets = StyleAssets(), assets.isInstalled else { return nil }
        return assets.weights
    }


    static func install(progress: @escaping @Sendable (Double) -> Void) async throws {
        try await StyleRuntimeState.shared.install(progress: progress)
    }

    static func generate(system: String, user: String) async throws -> String {
        guard system.utf8.count + user.utf8.count <= 20_000 else { throw StyleRuntimeError.inputLimit }
        return try await StyleRuntimeState.shared.generate(system: system, user: user)
    }

    static func remove() async throws {
        try await StyleRuntimeState.shared.remove()
    }
}

private enum StyleRuntimeError: LocalizedError {
    case unsupported, notInstalled, busy, storage, download, checksum, launch, startupTimeout
    case generationTimeout, request, emptyResult, outputLimit, inputLimit

    var errorDescription: String? {
        switch self {
        case .unsupported: return "Локальная модель Gemma недоступна на этом Mac."
        case .notInstalled: return "Сначала загрузите модель Gemma в настройках Fari."
        case .busy: return "Gemma сейчас занята. Повторите после окончания текущей операции."
        case .storage: return "Не удалось подготовить файлы Gemma. Проверьте свободное место и доступ к папке Fari."
        case .download: return "Загрузка Gemma прервалась. Повторите ее, когда подключение восстановится."
        case .checksum: return "Контрольная сумма файлов Gemma не совпала. Повторите загрузку."
        case .launch: return "Gemma не запустилась. Попробуйте перезапустить Fari или загрузить модель заново."
        case .startupTimeout: return "Gemma слишком долго загружалась. Проверьте, достаточно ли свободной памяти."
        case .generationTimeout: return "Локальная обработка заняла слишком много времени."
        case .request: return "Gemma не смогла обработать этот блок текста."
        case .emptyResult: return "Gemma вернула пустой результат."
        case .outputLimit: return "Ответ Gemma не поместился в допустимую длину."
        case .inputLimit: return "Блок текста или инструкция слишком длинные для Gemma."
        }
    }
}

private struct StyleAssets {
    struct Asset {
        let kind: String
        let bytes: Int64
        let checksum: String
        let url: String
    }

    static let modelBytes: Int64 = 4_977_171_584
    private static let version = "b12774"
    private static let modelName = "gemma-4-E4B-it-Q4_K_M.gguf"
    // Apache-2.0 text weights from the pinned Unsloth GGUF revision of google/gemma-4-E4B-it.
    private static let model = Asset(kind: "weights", bytes: modelBytes,
        checksum: "85a896a047553e842f25297ee5b031d64ff30147d9c4af17b1e4b394cd1fab87",
        url: "https://huggingface.co/unsloth/gemma-4-E4B-it-GGUF/resolve/bfc15c382204943c3a8fff0c750b94ae2364d7a3/" + modelName)

    // Official llama.cpp v1.1.0 names b12774 as its binary release. Both macOS variants target 13.3.
    static let runtime: Asset? = {
        #if arch(arm64)
        let kind = "arm64"
        let bytes: Int64 = 16_889_601
        let checksum = "70311c4751ed3221e63f47769327dd088d7400f76dcfb81c66ec843db165814d"
        #elseif arch(x86_64)
        let kind = "x64"
        let bytes: Int64 = 12_619_002
        let checksum = "0368e3dbdae70065a928c130aa235efc84090bb7817c3267998f00df4e6ed862"
        #else
        return nil
        #endif
        return Asset(kind: kind, bytes: bytes, checksum: checksum,
            url: "https://github.com/ggml-org/llama.cpp/releases/download/\(version)/llama-\(version)-bin-macos-\(kind).tar.gz")
    }()

    let folder: URL
    let distribution: Asset
    var weights: URL { folder.appendingPathComponent(Self.modelName) }
    var runtimeFolder: URL { folder.appendingPathComponent("llama-\(Self.version)-\(distribution.kind)") }
    var executable: URL { runtimeFolder.appendingPathComponent("llama-server") }
    var marker: URL { folder.appendingPathComponent("installed-\(Self.version)-\(distribution.kind)") }
    private var archive: URL { folder.appendingPathComponent("llama-\(Self.version)-\(distribution.kind).tar.gz") }
    private var lockFile: URL { folder.deletingLastPathComponent().appendingPathComponent(".gemma-4.lock") }
    private var transferLock: URL { folder.deletingLastPathComponent().appendingPathComponent(".gemma-4-transfer.lock") }
    private var stamp: Data { Data("\(Self.model.checksum)\n\(distribution.checksum)\n".utf8) }

    init?() {
        guard let distribution = Self.runtime,
              let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first else { return nil }
        folder = support.appendingPathComponent("Fari/Style/Gemma4-E4B", isDirectory: true)
        self.distribution = distribution
    }

    var isInstalled: Bool {
        Self.size(weights) == Self.modelBytes && FileManager.default.isExecutableFile(atPath: executable.path)
            && FileManager.default.isReadableFile(atPath: runtimeFolder.appendingPathComponent("libllama-server-impl.dylib").path)
            && Self.size(marker) == Int64(stamp.count) && (try? Data(contentsOf: marker)) == stamp
    }

    func lock(exclusive: Bool) throws -> StyleAssetLock {
        let parent = lockFile.deletingLastPathComponent()
        try FileManager.default.createDirectory(at: parent, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        let lock = try StyleAssetLock(url: lockFile, exclusive: exclusive)
        if exclusive {
            // A transfer supervised after its owner exited must finish before modifying its files.
            let transfer = try StyleAssetLock(url: transferLock, exclusive: true)
            withExtendedLifetime(transfer) {}
        }
        return lock
    }

    func install(progress: @escaping @Sendable (Double) -> Void) async throws {
        let files = FileManager.default
        try files.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let total = Self.modelBytes + distribution.bytes
        let modelProgress: @Sendable (Int64) -> Void = { size in
            progress(min(0.99, Double(size) / Double(total)))
        }
        try await download(Self.model, to: weights, timeout: 14_400, progress: modelProgress)
        let offset = Self.modelBytes
        try await download(distribution, to: archive, timeout: 600) { size in
            progress(min(0.99, Double(offset + size) / Double(total)))
        }
        defer { try? files.removeItem(at: archive) }

        let temporary = folder.appendingPathComponent(".runtime-" + UUID().uuidString, isDirectory: true)
        try files.createDirectory(at: temporary, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? files.removeItem(at: temporary) }
        let result = try await StyleProcess.command("/usr/bin/tar", ["-xzf", archive.path, "-C", temporary.path],
                                                    timeout: 60, transferLock: transferLock)
        guard result.status == 0 else { throw StyleRuntimeError.launch }
        try Task.checkCancellation()
        let expanded = temporary.appendingPathComponent("llama-\(Self.version)", isDirectory: true)
        let prepared = temporary.appendingPathComponent("files", isDirectory: true)
        try files.createDirectory(at: prepared, withIntermediateDirectories: false)
        for entry in try files.contentsOfDirectory(at: expanded, includingPropertiesForKeys: nil) {
            let name = entry.lastPathComponent
            if name == "llama-server" || name == "LICENSE" || name.hasSuffix(".dylib") {
                try files.moveItem(at: entry, to: prepared.appendingPathComponent(name))
            }
        }
        guard files.isExecutableFile(atPath: prepared.appendingPathComponent("llama-server").path),
              files.isReadableFile(atPath: prepared.appendingPathComponent("libllama-server-impl.dylib").path) else {
            throw StyleRuntimeError.launch
        }
        if files.fileExists(atPath: runtimeFolder.path) { try files.removeItem(at: runtimeFolder) }
        try files.moveItem(at: prepared, to: runtimeFolder)
        try stamp.write(to: marker, options: .atomic)
        progress(1)
    }

    func remove() throws {
        let files = FileManager.default
        for item in [marker, weights, weights.appendingPathExtension("part"), runtimeFolder, archive, archive.appendingPathExtension("part")] {
            if files.fileExists(atPath: item.path) { try files.removeItem(at: item) }
        }
    }

    private static func size(_ file: URL) -> Int64 {
        let physical = file.resolvingSymlinksInPath()
        let value = try? FileManager.default.attributesOfItem(atPath: physical.path)[.size]
        return (value as? NSNumber)?.int64Value ?? 0
    }

    private static func verified(_ asset: Asset, at file: URL) throws -> Bool {
        guard size(file) == asset.bytes else { return false }
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        var hash = SHA256()
        while let data = try handle.read(upToCount: 1_048_576), !data.isEmpty {
            try Task.checkCancellation()
            hash.update(data: data)
        }
        return hash.finalize().map { String(format: "%02x", $0) }.joined() == asset.checksum
    }

    private func download(_ asset: Asset, to target: URL, timeout: TimeInterval,
                          progress: @escaping @Sendable (Int64) -> Void) async throws {
        let files = FileManager.default
        if try Self.verified(asset, at: target) { progress(asset.bytes); return }
        if files.fileExists(atPath: target.path) { try files.removeItem(at: target) }
        let partial = target.appendingPathExtension("part")
        if Self.size(partial) > asset.bytes { try files.removeItem(at: partial) }
        if Self.size(partial) < asset.bytes {
            let resuming = Self.size(partial) > 0
            let outcome = try await transfer(asset, partial: partial, timeout: timeout, progress: progress)
            if outcome == 33, resuming {
                try files.removeItem(at: partial)
                guard try await transfer(asset, partial: partial, timeout: timeout, progress: progress) == 0 else {
                    throw StyleRuntimeError.download
                }
            } else if outcome != 0 {
                throw StyleRuntimeError.download
            }
        }
        guard try Self.verified(asset, at: partial) else {
            try? files.removeItem(at: partial)
            throw StyleRuntimeError.checksum
        }
        try Task.checkCancellation()
        try files.moveItem(at: partial, to: target)
        progress(asset.bytes)
    }

    private func transfer(_ asset: Asset, partial: URL, timeout: TimeInterval,
                          progress: @escaping @Sendable (Int64) -> Void) async throws -> Int32 {
        let missing = asset.bytes - Self.size(partial)
        if let available = (try? folder.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]))?.volumeAvailableCapacityForImportantUsage,
           available < missing + 200_000_000 {
            throw StyleRuntimeError.storage
        }
        let flags = ["-q", "--fail", "--location", "--silent", "--retry", "3", "--proto", "=https",
                     "--proto-redir", "=https", "--connect-timeout", "30", "--speed-time", "120", "--speed-limit", "32768",
                     "--continue-at", "-", "--output", partial.path, asset.url]
        return try await StyleProcess.command("/usr/bin/curl", flags, timeout: timeout, transferLock: transferLock) {
            progress(Self.size(partial))
        }.status
    }
}

private final class StyleAssetLock {
    private let descriptor: Int32

    init(url: URL, exclusive: Bool) throws {
        let fd = open(url.path, O_WRONLY | O_CLOEXEC | O_CREAT | O_NOFOLLOW, 0o600)
        guard fd >= 0 else { throw StyleRuntimeError.storage }
        guard flock(fd, (exclusive ? LOCK_EX : LOCK_SH) | LOCK_NB) == 0 else {
            close(fd)
            throw StyleRuntimeError.busy
        }
        descriptor = fd
    }

    deinit { close(descriptor) }
}

private enum StyleProcess {
    static func make(_ executable: String, _ arguments: [String], transferLock: URL? = nil) throws -> Process {
        let helper = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/fari-media")
        guard FileManager.default.isExecutableFile(atPath: helper.path) else { throw StyleRuntimeError.launch }
        let process = Process()
        process.executableURL = helper
        process.arguments = [String(getpid()), executable] + arguments
        var environment = ["PATH": "/usr/bin:/bin:/usr/sbin:/sbin"]
        if let transferLock { environment["FARI_STYLE_TRANSFER_LOCK"] = transferLock.path }
        process.environment = environment
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        return process
    }

    static func command(_ executable: String, _ arguments: [String], input: Data? = nil,
                        capturesOutput: Bool = false, timeout: TimeInterval, transferLock: URL? = nil,
                        progress: (() -> Void)? = nil)
        async throws -> (status: Int32, output: Data) {
        try Task.checkCancellation()
        let process = try make(executable, arguments, transferLock: transferLock)
        let stdin = input.map { _ in Pipe() }
        let stdout = capturesOutput ? Pipe() : nil
        if let stdin { process.standardInput = stdin }
        if let stdout { process.standardOutput = stdout }
        try process.run()
        try? stdin?.fileHandleForReading.close()
        try? stdout?.fileHandleForWriting.close()
        let output = stdout.map { pipe in
            Task.detached { try pipe.fileHandleForReading.readToEnd() ?? Data() }
        }
        var writer = stdin?.fileHandleForWriting
        defer { try? writer?.close() }
        do {
            if let fd = writer?.fileDescriptor {
                guard fcntl(fd, F_SETNOSIGPIPE, 1) != -1, fcntl(fd, F_SETFL, O_NONBLOCK) != -1 else {
                    throw StyleRuntimeError.request
                }
            }
            var written = 0
            let deadline = ProcessInfo.processInfo.systemUptime + timeout
            while process.isRunning {
                try Task.checkCancellation()
                guard ProcessInfo.processInfo.systemUptime < deadline else { throw StyleRuntimeError.generationTimeout }
                if let input, let pending = writer {
                    written = try writeReady(input, startingAt: written, to: pending.fileDescriptor)
                    if written == input.count {
                        try pending.close()
                        writer = nil
                    }
                }
                progress?()
                try await Task.sleep(for: .milliseconds(writer == nil ? 120 : 20))
            }
            try Task.checkCancellation()
            return (process.terminationStatus, try await output?.value ?? Data())
        } catch {
            await stop(process)
            throw error
        }
    }

    private static func writeReady(_ data: Data, startingAt offset: Int, to descriptor: Int32) throws -> Int {
        guard offset < data.count else { return offset }
        let count = data.withUnsafeBytes { bytes in
            Darwin.write(descriptor, bytes.baseAddress! + offset, bytes.count - offset)
        }
        guard count < 0 else { return offset + count }
        if [EAGAIN, EINTR].contains(errno) { return offset }
        throw StyleRuntimeError.request
    }

    static func stop(_ process: Process) async {
        guard process.isRunning else { return }
        process.terminate()
        await Task.detached {
            for _ in 0..<20 {
                if !process.isRunning { return }
                try? await Task.sleep(for: .milliseconds(100))
            }
            if process.isRunning { _ = kill(process.processIdentifier, SIGKILL) }
            process.waitUntilExit()
        }.value
    }
}

private final class StyleServer {
    let id = UUID()
    private let process: Process
    private let scratch: URL
    private let socket: URL
    private let access: StyleAssetLock
    var isRunning: Bool { process.isRunning }

    init(assets: StyleAssets) throws {
        access = try assets.lock(exclusive: false)
        guard assets.isInstalled else { throw StyleRuntimeError.notInstalled }
        // Darwin Unix sockets accept at most 103 path bytes; use a short owner-only directory.
        var template = Array("/tmp/fari-style.XXXXXX".utf8CString)
        let directory = template.withUnsafeMutableBufferPointer { bytes in
            mkdtemp(bytes.baseAddress!).map { String(cString: $0) }
        }
        guard let directory else { throw StyleRuntimeError.storage }
        scratch = URL(fileURLWithPath: directory, isDirectory: true)
        socket = scratch.appendingPathComponent("editor.sock")
        var options = ["--model", assets.weights.path,
                       "--offline", "--host", socket.path, "--ctx-size", "8192", "--parallel", "1",
                       "--timeout", "180", "--no-webui", "--log-disable", "--reasoning", "off",
                       "--chat-template-kwargs", "{\"enable_thinking\":false}"]
        #if arch(x86_64)
        options += ["--n-gpu-layers", "0"]
        #endif
        do {
            process = try StyleProcess.make(assets.executable.path, options)
            try process.run()
        }
        catch {
            try? FileManager.default.removeItem(at: scratch)
            throw StyleRuntimeError.launch
        }
    }

    func ready() async throws {
        let deadline = ProcessInfo.processInfo.systemUptime + 90
        while ProcessInfo.processInfo.systemUptime < deadline {
            try Task.checkCancellation()
            guard process.isRunning else { throw StyleRuntimeError.launch }
            if FileManager.default.fileExists(atPath: socket.path) {
                let result = try await request("/health", deadline: 2)
                if result.status == 0 { return }
            }
            try await Task.sleep(for: .milliseconds(250))
        }
        throw StyleRuntimeError.startupTimeout
    }

    func generate(system: String, user: String) async throws -> String {
        struct Message: Codable {
            let role: String
            let content: String
        }
        struct Request: Encodable {
            let messages: [Message]
            let max_tokens = 1_024
            let temperature = 0.1
            let stream = false
        }
        struct Response: Decodable {
            struct Choice: Decodable {
                let finish_reason: String?
                let message: Message
            }
            let choices: [Choice]
        }
        let data = try JSONEncoder().encode(Request(messages: [Message(role: "system", content: system), Message(role: "user", content: user)]))
        let result = try await request("/v1/chat/completions", body: data, deadline: 180)
        guard result.status == 0 else { throw result.status == 28 ? StyleRuntimeError.generationTimeout : StyleRuntimeError.request }
        guard let response = try? JSONDecoder().decode(Response.self, from: result.output), let choice = response.choices.first else {
            throw StyleRuntimeError.request
        }
        if choice.finish_reason == "length" { throw StyleRuntimeError.outputLimit }
        let text = choice.message.content.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { throw StyleRuntimeError.emptyResult }
        return text
    }

    func stop() async {
        await StyleProcess.stop(process)
        try? FileManager.default.removeItem(at: scratch)
    }

    private func request(_ path: String, body: Data? = nil, deadline: Int) async throws -> (status: Int32, output: Data) {
        var args = ["-q", "--fail", "--silent", "--noproxy", "*", "--unix-socket", socket.path,
                    "--connect-timeout", "1", "--max-time", String(deadline), "--max-filesize", "262144"]
        if body != nil { args += ["--header", "Content-Type: application/json", "--data-binary", "@-"] }
        args.append("http://localhost" + path)
        return try await StyleProcess.command("/usr/bin/curl", args, input: body, capturesOutput: true, timeout: Double(deadline + 2))
    }
}

private actor StyleRuntimeState {
    static let shared = StyleRuntimeState()
    private var server: StyleServer?
    private var idleTask: Task<Void, Never>?
    private var working = false

    func install(progress: @escaping @Sendable (Double) -> Void) async throws {
        guard let assets = StyleAssets() else { throw StyleRuntimeError.unsupported }
        if assets.isInstalled { progress(1); return }
        guard !working else { throw StyleRuntimeError.busy }
        working = true
        defer { working = false }
        await stopServer()
        let access = try assets.lock(exclusive: true)
        defer { withExtendedLifetime(access) {} }
        do { try await assets.install(progress: progress) }
        catch StyleRuntimeError.generationTimeout { throw StyleRuntimeError.download }
    }

    func generate(system: String, user: String) async throws -> String {
        guard let assets = StyleAssets() else { throw StyleRuntimeError.unsupported }
        guard assets.isInstalled else { throw StyleRuntimeError.notInstalled }
        guard !working else { throw StyleRuntimeError.busy }
        working = true
        defer { working = false }
        idleTask?.cancel()
        idleTask = nil
        do {
            let selected: StyleServer
            if let server, server.isRunning {
                selected = server
            } else {
                await stopServer()
                let started = try StyleServer(assets: assets)
                server = started
                try await started.ready()
                selected = started
            }
            let result = try await selected.generate(system: system, user: user)
            try Task.checkCancellation()
            let id = selected.id
            idleTask = Task { [weak self] in
                do { try await Task.sleep(for: .seconds(90)) }
                catch { return }
                await self?.unloadIfIdle(id)
            }
            return result
        } catch {
            await stopServer()
            throw error
        }
    }

    func remove() async throws {
        guard let assets = StyleAssets() else { throw StyleRuntimeError.unsupported }
        guard !working else { throw StyleRuntimeError.busy }
        working = true
        defer { working = false }
        await stopServer()
        let access = try assets.lock(exclusive: true)
        defer { withExtendedLifetime(access) {} }
        try assets.remove()
    }

    private func unloadIfIdle(_ id: UUID) async {
        guard !working, server?.id == id else { return }
        // This runs inside the idle task itself, so don't cancel the caller before cleanup.
        idleTask = nil
        working = true
        await stopServer()
        working = false
    }

    private func stopServer() async {
        idleTask?.cancel()
        idleTask = nil
        if let old = server {
            server = nil
            await old.stop()
        }
    }
}
