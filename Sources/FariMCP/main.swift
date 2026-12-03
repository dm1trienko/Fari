import CoreFoundation
import Darwin
import Foundation
import MachO

private typealias Object = [String: Any]

private enum RPCID: Hashable {
    case number(Int64), string(String)

    init?(_ value: Any?) {
        if let text = value as? String { self = .string(text) }
        else if let n = value as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID(),
                n.decimalValue == Decimal(n.int64Value) { self = .number(n.int64Value) }
        else { return nil }
    }

    var value: Any {
        switch self { case .number(let n): return n; case .string(let s): return s }
    }
}

private struct Failure: LocalizedError {
    var errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

private let modelIDs = ["tiny", "gigaam-v4", "gigaam-multilingual-v2"]
private let toolDefinitions: [Object] = [
    ["name": "list_models", "description": "List Fari speech models and their installed and selected status.",
     "inputSchema": ["type": "object", "properties": [:], "additionalProperties": false]],
    ["name": "transcribe_file", "description": "Transcribe speech from one local audio or video file offline using an installed Fari model. The microphone is never opened. Omit model to use Fari’s selected model.",
     "inputSchema": ["type": "object", "properties": [
        "path": ["type": "string", "description": "Absolute path to a local audio or video file on this Mac."],
        "model": ["type": "string", "enum": modelIDs]
     ], "required": ["path"], "additionalProperties": false]]
]

private func bundledCLI() -> URL {
    var size: UInt32 = 0
    _ = _NSGetExecutablePath(nil, &size)
    var bytes = [CChar](repeating: 0, count: Int(size))
    _ = _NSGetExecutablePath(&bytes, &size)
    return URL(fileURLWithPath: String(cString: bytes)).resolvingSymlinksInPath()
        .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("MacOS/TinyDictation")
}

// Each tool invocation owns exactly one CLI child and drains both pipes while the model runs.
private final class Invocation: @unchecked Sendable {
    let name: String
    let arguments: [String]
    private let lock = NSLock()
    private let child = Process()
    private var cancelled = false
    private var cancelTime: TimeInterval?
    private var pid: pid_t = 0

    init(name: String, arguments: [String]) { self.name = name; self.arguments = arguments }
    var wasCancelled: Bool { lock.withLock { cancelled } }

    func cancel() {
        lock.withLock {
            guard !cancelled else { return }
            cancelled = true
            cancelTime = ProcessInfo.processInfo.systemUptime
            if pid > 0 { _ = kill(pid, SIGTERM) }
        }
    }

    private func signalHardIfNeeded() {
        lock.withLock {
            if let cancelTime, pid > 0, ProcessInfo.processInfo.systemUptime - cancelTime >= 4 {
                // Foundation normally creates a fresh process group. Never signal the client's group.
                _ = kill(getpgid(pid) == pid ? -pid : pid, SIGKILL)
            }
        }
    }

    func run() throws -> Object {
        let output = Pipe(), errors = Pipe()
        let lifeline = name == "transcribe_file" ? Pipe() : nil
        child.executableURL = bundledCLI()
        child.arguments = arguments
        var environment = ProcessInfo.processInfo.environment
        environment["FARI_TRANSCRIPTION_SOURCE"] = "mcp"
        if let lifeline {
            // Only the helper owns the writer. Closing it signals disconnect even if the helper is killed.
            let fd = lifeline.fileHandleForWriting.fileDescriptor
            let flags = fcntl(fd, F_GETFD)
            guard flags >= 0, fcntl(fd, F_SETFD, flags | FD_CLOEXEC) == 0 else {
                throw Failure("Could not open the Fari cancellation channel.")
            }
            environment["FARI_MCP_LIFELINE"] = "1"
            child.standardInput = lifeline.fileHandleForReading
        } else {
            child.standardInput = FileHandle.nullDevice
        }
        child.environment = environment
        child.standardOutput = output
        child.standardError = errors
        try lock.withLock {
            guard !cancelled else { throw CancellationError() }
            try child.run()
            pid = child.processIdentifier
        }
        defer { lock.withLock { pid = 0 } }
        defer { try? lifeline?.fileHandleForWriting.close() }
        try? lifeline?.fileHandleForReading.close()
        try? output.fileHandleForWriting.close()
        try? errors.fileHandleForWriting.close()
        var fds = [pollfd(fd: output.fileHandleForReading.fileDescriptor, events: Int16(POLLIN), revents: 0),
                   pollfd(fd: errors.fileHandleForReading.fileDescriptor, events: Int16(POLLIN), revents: 0)]
        var contents = Data(), diagnostic = Data()
        let capacity = 32 * 1024 * 1024
        var oversized = false
        var buffer = [UInt8](repeating: 0, count: 16_384)
        while fds.contains(where: { $0.fd >= 0 }) {
            signalHardIfNeeded()
            let events = poll(&fds, 2, 200)
            if events < 0 && errno == EINTR { continue }
            if events < 0 || (events == 0 && !child.isRunning) { break }
            for i in fds.indices where fds[i].fd >= 0 && fds[i].revents != 0 {
                let size = buffer.withUnsafeMutableBytes { Darwin.read(fds[i].fd, $0.baseAddress, $0.count) }
                if size < 0 && errno == EINTR { continue }
                if size <= 0 { fds[i].fd = -1; continue }
                if i == 0 {
                    if contents.count + size > capacity { oversized = true }
                    else if !oversized { contents.append(contentsOf: buffer.prefix(size)) }
                } else {
                    diagnostic.append(contentsOf: buffer.prefix(size))
                    if diagnostic.count > 8192 { diagnostic.removeFirst(diagnostic.count - 8192) }
                }
            }
        }
        while child.isRunning { signalHardIfNeeded(); Thread.sleep(forTimeInterval: 0.05) }
        child.waitUntilExit()
        if wasCancelled { throw CancellationError() }
        guard child.terminationStatus == 0 else {
            let message = String(decoding: diagnostic, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            throw Failure(message.isEmpty ? "Fari could not complete this operation." : String(message.suffix(2048)))
        }
        guard !oversized else { throw Failure("The transcript exceeds the MCP output limit. Split the recording or export its transcript in Fari.") }
        guard let value = try JSONSerialization.jsonObject(with: contents) as? Object else { throw Failure("Invalid JSON from Fari.") }
        if name == "transcribe_file" {
            guard value["text"] is String, value["model"] is String else { throw Failure("Fari returned an invalid transcript.") }
        } else if !(value["models"] is [Object]) { throw Failure("Fari returned an invalid model list.") }
        return value
    }
}

private final class Server: @unchecked Sendable {
    private let state = NSLock(), writer = NSLock()
    private let workers = DispatchGroup()
    private var active: [RPCID: Invocation] = [:]
    private var stopping = false
    private var negotiatedVersion: String?
    private let versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"]

    private func send(_ payload: Object) {
        guard var data = try? JSONSerialization.data(withJSONObject: payload) else { return }
        data.append(10)
        writer.withLock { try? FileHandle.standardOutput.write(contentsOf: data) }
    }
    private func result(_ id: RPCID, _ value: Object) { send(["jsonrpc": "2.0", "id": id.value, "result": value]) }
    func error(_ id: RPCID?, _ code: Int, _ message: String) {
        send(["jsonrpc": "2.0", "id": id?.value ?? NSNull(), "error": ["code": code, "message": message]])
    }
    private func toolError(_ id: RPCID, _ message: String) {
        result(id, ["content": [["type": "text", "text": message]], "isError": true])
    }

    func receive(_ data: Data) {
        let value: Any
        do { value = try JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed]) }
        catch { self.error(nil, -32700, "Parse error"); return }
        guard let request = value as? Object, request["jsonrpc"] as? String == "2.0",
              let method = request["method"] as? String else { error(nil, -32600, "Invalid Request"); return }
        let id = RPCID(request["id"])
        if request["id"] != nil && id == nil { error(nil, -32600, "Invalid request ID"); return }
        let params = request["params"] as? Object ?? [:]
        guard let id else {
            if method == "notifications/cancelled", let target = RPCID(params["requestId"]) {
                state.withLock { active[target] }?.cancel()
            }
            return
        }
        if let given = request["params"], !(given is Object) { error(id, -32602, "Invalid params"); return }
        switch method {
        case "initialize":
            guard negotiatedVersion == nil, let requested = params["protocolVersion"] as? String else {
                error(id, -32602, "Expected one initialize request with protocolVersion"); return
            }
            let version = versions.contains(requested) ? requested : versions[0]
            negotiatedVersion = version
            result(id, ["protocolVersion": version, "capabilities": ["tools": [String: Any]()],
                        "serverInfo": ["name": "fari", "version": "1.0"]])
        case "ping": result(id, [:])
        default:
            guard let version = negotiatedVersion else { error(id, -32002, "Initialize Fari first"); return }
            if method == "tools/list" { result(id, ["tools": toolDefinitions]); return }
            guard method == "tools/call" else { error(id, -32601, "Method not found"); return }
            call(id, params, version: version)
        }
    }

    private func call(_ id: RPCID, _ params: Object, version: String) {
        guard let name = params["name"] as? String,
              params["arguments"] == nil || params["arguments"] is Object else {
            error(id, -32602, "Expected a tool name and an arguments object"); return
        }
        let args = params["arguments"] as? Object ?? [:]
        var command: [String]
        switch name {
        case "list_models":
            guard args.isEmpty else { toolError(id, "list_models takes no arguments."); return }
            command = ["--list-models"]
        case "transcribe_file":
            guard args.keys.allSatisfy({ $0 == "path" || $0 == "model" }), let path = args["path"] as? String,
                  path.hasPrefix("/"), !path.utf8.contains(0) else { toolError(id, "Supply an absolute local file path in 'path'."); return }
            let file = URL(fileURLWithPath: path).resolvingSymlinksInPath()
            guard (try? file.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true,
                  FileManager.default.isReadableFile(atPath: file.path) else { toolError(id, "The media file does not exist or is unreadable."); return }
            command = ["--transcribe", path]
            if let value = args["model"] {
                guard let model = value as? String, modelIDs.contains(model) else { toolError(id, "Use an installed model ID from list_models."); return }
                command += ["--model", model]
            }
        default: error(id, -32602, "Unknown tool"); return
        }
        let job = Invocation(name: name, arguments: command)
        let accepted: Bool = state.withLock {
            guard !stopping, active.count < 2, active[id] == nil, !active.values.contains(where: { $0.name == name }) else { return false }
            active[id] = job
            workers.enter()
            return true
        }
        guard accepted else { toolError(id, "Another Fari request is in progress. Retry when it finishes."); return }
        DispatchQueue.global(qos: .userInitiated).async {
            let output: Result<Object, Error> = Result { try job.run() }
            let deliver = self.state.withLock {
                self.active.removeValue(forKey: id)
                return !self.stopping && !job.wasCancelled
            }
            if deliver {
                switch output {
                case .success(let value):
                    let json = (try? JSONSerialization.data(withJSONObject: value, options: [.sortedKeys])) ?? Data()
                    var reply: Object = ["content": [["type": "text", "text": String(decoding: json, as: UTF8.self)]]]
                    if version >= "2025-06-18" { reply["structuredContent"] = value }
                    self.result(id, reply)
                case .failure(let failure): self.toolError(id, failure.localizedDescription)
                }
            }
            self.workers.leave()
        }
    }

    func shutdown() {
        let jobs = state.withLock {
            stopping = true
            return Array(active.values)
        }
        jobs.forEach { $0.cancel() }
        _ = workers.wait(timeout: .now() + 6)
    }
}

private let server = Server()
private let signalQueue = DispatchQueue(label: "fari.mcp.shutdown")
private let signals = [SIGTERM, SIGINT, SIGHUP].map { number in
    signal(number, SIG_IGN)
    let source = DispatchSource.makeSignalSource(signal: number, queue: signalQueue)
    source.setEventHandler { server.shutdown(); _exit(0) }
    source.resume()
    return source
}
signal(SIGPIPE, SIG_IGN)
private var line = Data(), dropping = false
private var input = [UInt8](repeating: 0, count: 8192)
while true {
    let count = input.withUnsafeMutableBytes { Darwin.read(STDIN_FILENO, $0.baseAddress, $0.count) }
    if count < 0 && errno == EINTR { continue }
    if count <= 0 { break }
    for byte in input.prefix(count) {
        if byte == 10 {
            if dropping { server.error(nil, -32700, "Message too large") }
            else if !line.isEmpty { server.receive(line) }
            dropping = false; line.removeAll(keepingCapacity: true)
        } else if !dropping {
            if line.count < 1_048_576 { line.append(byte) } else { dropping = true }
        }
    }
}
server.shutdown()
