import AVFoundation
import Darwin
import Foundation

final class MediaAudioCancellation: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false
    private var actions: [UUID: () -> Void] = [:]

    func check() throws {
        if lock.withLock({ cancelled }) { throw CancellationError() }
    }

    func register(_ action: @escaping () -> Void) throws -> UUID {
        try lock.withLock {
            guard !cancelled else { throw CancellationError() }
            let id = UUID()
            actions[id] = action
            return id
        }
    }

    func unregister(_ id: UUID) { lock.withLock { actions[id] = nil } }

    func cancel() {
        let pending = lock.withLock {
            cancelled = true
            let pending = Array(actions.values)
            actions.removeAll()
            return pending
        }
        for action in pending { action() }
    }
}

/// One local source, with seekable overview reads and a bounded 16 kHz mono stream for recognition.
/// A caller reads it on one serial worker. Cancellation is safe from any thread.
final class MediaAudioDecoder {
    static var bundledHelpers: URL { Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers", isDirectory: true) }
    private static let sampleRate = AudioResampler.sampleRate

    private(set) var duration: Double?
    private let source: Source
    private let cancellation: MediaAudioCancellation
    private let file: URL
    private let securityScoped: Bool

    private enum Source {
        case native(AVAudioFile)
        case external(MediaTools, [MediaTools.Track])
    }

    init(file: URL, cancellation: MediaAudioCancellation, helpersDirectory: URL = MediaAudioDecoder.bundledHelpers) throws {
        try cancellation.check()
        guard file.isFileURL else { throw MediaDecodeError.notLocal }
        let scoped = file.startAccessingSecurityScopedResource()
        do {
            let local = file.resolvingSymlinksInPath()
            let input = try MediaTools.openFile(local)
            defer { try? input.close() }
            let header = try input.read(upToCount: 4096) ?? Data()
            try Self.rejectPlaylist(header)
            if Self.isNativeFormat(header, suffix: local.pathExtension.lowercased()),
               let audio = try? AVAudioFile(forReading: local, commonFormat: .pcmFormatFloat32, interleaved: false),
               (1...2).contains(audio.processingFormat.channelCount),
               (1000...768_000).contains(audio.processingFormat.sampleRate), audio.length > 0 {
                source = .native(audio)
                duration = Double(audio.length) / audio.processingFormat.sampleRate
            } else {
                let tools = try MediaTools(directory: helpersDirectory)
                let tracks = try tools.probe(local, cancellation: cancellation)
                source = .external(tools, tracks)
                duration = tracks.first?.duration
            }
        } catch {
            if scoped { file.stopAccessingSecurityScopedResource() }
            throw error
        }
        self.file = file
        self.securityScoped = scoped
        self.cancellation = cancellation
    }

    deinit { if securityScoped { file.stopAccessingSecurityScopedResource() } }

    private static func rejectPlaylist(_ prefix: Data) throws {
        guard !prefix.isEmpty else { throw MediaDecodeError.empty }
        guard let header = String(data: prefix, encoding: .utf8) else { return }
        let text = header.trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "\u{FEFF}")))
        if text.hasPrefix("#EXTM3U") || text.hasPrefix("ffconcat version") || text.contains("<MPD ") {
            throw MediaDecodeError.playlist
        }
    }

    private static func isNativeFormat(_ header: Data, suffix: String) -> Bool {
        guard header.count >= 12 else { return false }
        let container = String(decoding: header.prefix(4), as: UTF8.self)
        let subtype = String(decoding: header[8..<12], as: UTF8.self)
        // A path extension can make Core Audio guess a compressed format for unrelated bytes.
        switch suffix {
        case "wav", "wave": return ["RIFF", "RF64", "BW64"].contains(container) && subtype == "WAVE"
        case "aiff", "aif", "aifc": return container == "FORM" && ["AIFF", "AIFC"].contains(subtype)
        case "caf": return container == "caff"
        case "flac": return container == "fLaC"
        case "au", "snd": return container == ".snd"
        default: return false
        }
    }

    /// `elapsed` is the duration of the samples delivered in this read, measured from its starting time.
    func stream(startTime: Double = 0, duration limit: Double? = nil,
                consume: ([Float], Double) throws -> Void) throws {
        try cancellation.check()
        guard startTime.isFinite, startTime >= 0, limit.map({ $0.isFinite && $0 > 0 }) ?? true else {
            throw MediaDecodeError.unreadable
        }
        switch source {
        case .native(let audio):
            try streamNative(audio, startTime: startTime, limit: limit, consume: consume)
        case .external(let tools, let tracks):
            try streamExternal(tools, tracks: tracks, startTime: startTime, limit: limit, consume: consume)
        }
    }

    private func streamNative(_ audio: AVAudioFile, startTime: Double, limit: Double?,
                              consume: ([Float], Double) throws -> Void) throws {
        let format = audio.processingFormat
        let length = audio.length
        let sampleRate = format.sampleRate
        let start = min(Double(length), startTime * sampleRate)
        let end = limit.map { min(Double(length), start + $0 * sampleRate) } ?? Double(length)
        audio.framePosition = start < Double(length) ? AVAudioFramePosition(start) : length
        let endFrame = end.rounded(.up) < Double(length) ? AVAudioFramePosition(end.rounded(.up)) : length
        let capacity: AVAudioFrameCount = 8192
        let stereo = format.channelCount == 2
        guard let monoFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sampleRate,
                                            channels: 1, interleaved: false),
              let resampler = AudioResampler(input: monoFormat),
              let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity),
              let mono = AVAudioPCMBuffer(pcmFormat: monoFormat, frameCapacity: capacity) else {
            throw MediaDecodeError.unreadable
        }

        var frames = 0
        while audio.framePosition < endFrame {
            try cancellation.check()
            do { try audio.read(into: buffer, frameCount: AVAudioFrameCount(min(Int64(capacity), endFrame - audio.framePosition))) }
            catch { throw MediaDecodeError.unreadable }
            if buffer.frameLength == 0 { break }
            if stereo, let channels = buffer.floatChannelData, let output = mono.floatChannelData?[0] {
                mono.frameLength = buffer.frameLength
                for i in 0..<Int(buffer.frameLength) { output[i] = 0.5 * (channels[0][i] + channels[1][i]) }
            }
            let samples = resampler.samples(from: stereo ? mono : buffer)
            if !samples.isEmpty {
                frames += samples.count
                try consume(samples, Double(frames) / Self.sampleRate)
            }
        }
        try cancellation.check()
        let tail = resampler.finish()
        if !tail.isEmpty {
            frames += tail.count
            try consume(tail, Double(frames) / Self.sampleRate)
        }
        if frames == 0 && limit == nil { throw MediaDecodeError.empty }
    }

    private func streamExternal(_ tools: MediaTools, tracks: [MediaTools.Track], startTime: Double, limit: Double?,
                                consume: ([Float], Double) throws -> Void) throws {
        var lastFailure = MediaDecodeError.empty
        for track in tracks {
            duration = track.duration
            var emitted = false
            do {
                try tools.decode(file, track: track.index, startTime: startTime, limit: limit, cancellation: cancellation) { samples, elapsed in
                    emitted = true
                    try consume(samples, elapsed)
                }
                if emitted || limit != nil { return }
            } catch let error as MediaDecodeError {
                // Before emission the engines haven't consumed any part of this track yet.
                if emitted { throw error }
                lastFailure = error
            }
        }
        throw lastFailure
    }
}

private enum MediaDecodeError: LocalizedError {
    case notLocal, unreadable, playlist, noAudio, empty, protected, decoderUnavailable

    var errorDescription: String? {
        switch self {
        case .notLocal: return "Выбери локальный аудио- или видеофайл."
        case .unreadable: return "Не удалось прочитать аудио в файле. Проверь, что запись открывается и воспроизводится."
        case .playlist: return "Fari открывает сохраненные записи. Скачай аудио или видео из плейлиста и выбери файл."
        case .noAudio: return "В этом файле нет аудиодорожки."
        case .empty: return "В файле нет звуковых данных."
        case .protected: return "Аудиодорожка защищена или зашифрована. Выбери доступную для воспроизведения копию."
        case .decoderUnavailable: return "В приложении отсутствует декодер аудио и видео. Переустанови Fari."
        }
    }

    static func decodeFailure(_ diagnostic: String) -> Self {
        let message = diagnostic.lowercased()
        if message.contains("encrypt") || message.contains("decrypt") || message.contains("drm") { return .protected }
        if message.contains("not on whitelist") || message.contains("unsafe file name") { return .playlist }
        return .unreadable
    }
}

private struct MediaTools {
    private let guardTool: URL
    private let probeTool: URL
    private let decodeTool: URL
    private static let input = ["-protocol_whitelist", "fd", "-i", "fd:"]

    struct Track {
        let index: Int
        let duration: Double?
    }

    private struct Probe: Decodable {
        struct SideData: Decodable { let side_data_type: String }
        struct Packet: Decodable {
            let stream_index: Int
            let side_data_list: [SideData]?
        }
        struct Stream: Decodable {
            struct Disposition: Decodable { let `default`: Int? }
            let index: Int
            let duration: String?
            let disposition: Disposition?
            let side_data_list: [SideData]?
        }
        struct Format: Decodable { let duration: String? }
        let streams: [Stream]
        let format: Format?
        let packets: [Packet]?

        var protectedStreams: Set<Int> {
            let header = streams.compactMap { Self.encrypted($0.side_data_list) ? $0.index : nil }
            let packets = (packets ?? []).compactMap { Self.encrypted($0.side_data_list) ? $0.stream_index : nil }
            return Set(header + packets)
        }

        private static func encrypted(_ sideData: [SideData]?) -> Bool {
            sideData?.contains { $0.side_data_type.lowercased().hasPrefix("encryption") } == true
        }
    }

    init(directory: URL) throws {
        guardTool = directory.appendingPathComponent("fari-media")
        probeTool = directory.appendingPathComponent("ffprobe")
        decodeTool = directory.appendingPathComponent("ffmpeg")
        guard [guardTool, probeTool, decodeTool].allSatisfy({ FileManager.default.isExecutableFile(atPath: $0.path) }) else {
            throw MediaDecodeError.decoderUnavailable
        }
    }

    static func openFile(_ file: URL) throws -> FileHandle {
        let descriptor = open(file.path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard descriptor >= 0 else { throw MediaDecodeError.notLocal }
        var info = stat()
        guard fstat(descriptor, &info) == 0, (info.st_mode & S_IFMT) == S_IFREG else {
            close(descriptor)
            throw MediaDecodeError.notLocal
        }
        return FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
    }

    func probe(_ file: URL, cancellation: MediaAudioCancellation) throws -> [Track] {
        var json = Data()
        let entries = ["stream=index,duration", "stream_disposition=default", "stream_side_data=side_data_type",
                       "format=duration", "packet=stream_index", "packet_side_data=side_data_type"].joined(separator: ":")
        let status = try run(probeTool, file: file, cancellation: cancellation,
                             arguments: ["-v", "error", "-select_streams", "a", "-show_entries", entries,
                                         "-read_intervals", "%+#32", "-of", "json"] + Self.input) { bytes in
            guard json.count + bytes.count <= 1_048_576 else { throw MediaDecodeError.unreadable }
            json.append(bytes)
        }
        guard status.code == 0 else { throw MediaDecodeError.decodeFailure(status.diagnostic) }
        guard let probe = try? JSONDecoder().decode(Probe.self, from: json) else { throw MediaDecodeError.unreadable }
        guard !probe.streams.isEmpty else { throw MediaDecodeError.noAudio }
        let protected = probe.protectedStreams
        let playable = probe.streams.filter { !protected.contains($0.index) }
        guard !playable.isEmpty else { throw MediaDecodeError.protected }
        return playable.sorted {
            let firstIsDefault = $0.disposition?.default == 1
            let secondIsDefault = $1.disposition?.default == 1
            return firstIsDefault == secondIsDefault ? $0.index < $1.index : firstIsDefault
        }.map { Track(index: $0.index, duration: Self.seconds($0.duration) ?? Self.seconds(probe.format?.duration)) }
    }

    func decode(_ file: URL, track: Int, startTime: Double, limit: Double?, cancellation: MediaAudioCancellation,
                consume: ([Float], Double) throws -> Void) throws {
        var arguments = ["-v", "error", "-nostdin", "-nostats"]
        if startTime > 0 { arguments += ["-ss", String(startTime)] }
        arguments += Self.input
        if let limit { arguments += ["-t", String(limit)] }
        arguments += ["-map", "0:\(track)", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1"]
        var remainder = Data()
        var emitted = 0
        let status = try run(decodeTool, file: file, cancellation: cancellation, arguments: arguments) { bytes in
            remainder.append(bytes)
            let count = remainder.count / MemoryLayout<Float>.size
            guard count > 0 else { return }
            let samples = remainder.withUnsafeBytes { buffer in
                (0..<count).map { i in
                    let bits = buffer.loadUnaligned(fromByteOffset: i * MemoryLayout<Float>.size, as: UInt32.self)
                    let sample = Float(bitPattern: UInt32(littleEndian: bits))
                    return sample.isFinite ? sample : 0
                }
            }
            remainder = Data(remainder.suffix(remainder.count % MemoryLayout<Float>.size))
            emitted += count
            try consume(samples, Double(emitted) / AudioResampler.sampleRate)
        }
        if status.code != 0 || !remainder.isEmpty || (emitted == 0 && !status.diagnostic.isEmpty) {
            throw MediaDecodeError.decodeFailure(status.diagnostic)
        }
    }

    private static func seconds(_ value: String?) -> Double? {
        guard let value, let number = Double(value), number.isFinite, number > 0 else { return nil }
        return number
    }

    private func run(_ tool: URL, file: URL, cancellation: MediaAudioCancellation, arguments: [String],
                     consume: (Data) throws -> Void) throws -> (code: Int32, diagnostic: String) {
        let input = try Self.openFile(file)
        defer { try? input.close() }
        let output = Pipe()
        let diagnostics = Pipe()
        let task = MediaToolProcess(guardTool: guardTool, tool: tool, arguments: arguments, input: input,
                                    output: output, diagnostics: diagnostics)
        let token = try cancellation.register { task.stop() }
        defer { cancellation.unregister(token) }
        try task.start(cancellation: cancellation)
        try? output.fileHandleForWriting.close()
        try? diagnostics.fileHandleForWriting.close()
        let diagnosticReader = MediaDiagnosticReader(diagnostics.fileHandleForReading)
        defer { try? output.fileHandleForReading.close() }
        let read = Result<Void, Error> {
            while let bytes = try output.fileHandleForReading.read(upToCount: 32_768), !bytes.isEmpty {
                try cancellation.check()
                try consume(bytes)
            }
        }
        if case .failure = read { task.stop() }
        let code = task.waitForExit()
        let diagnostic = diagnosticReader.waitForEOF()
        try cancellation.check()
        try read.get()
        return (code, diagnostic)
    }
}

private final class MediaToolProcess: @unchecked Sendable {
    private let process = Process()
    private let lock = NSLock()

    init(guardTool: URL, tool: URL, arguments: [String], input: FileHandle, output: Pipe, diagnostics: Pipe) {
        process.executableURL = guardTool
        process.arguments = [String(getpid()), tool.path] + arguments
        process.standardInput = input
        process.standardOutput = output
        process.standardError = diagnostics
        process.environment = ["PATH": "/usr/bin:/bin", "LC_ALL": "C"]
    }

    func start(cancellation: MediaAudioCancellation) throws {
        try lock.withLock {
            try cancellation.check()
            do { try process.run() }
            catch { throw MediaDecodeError.decoderUnavailable }
        }
    }

    func stop() {
        // The guard kills and reaps its child group before reporting that it stopped.
        lock.withLock { if process.isRunning { process.terminate() } }
    }

    func waitForExit() -> Int32 {
        process.waitUntilExit()
        return process.terminationStatus
    }
}

private final class MediaDiagnosticReader: @unchecked Sendable {
    private let done = DispatchGroup()
    private var tail = Data()

    init(_ pipe: FileHandle) {
        done.enter()
        DispatchQueue.global(qos: .utility).async { [self] in
            defer {
                try? pipe.close()
                done.leave()
            }
            while let bytes = try? pipe.read(upToCount: 4096), !bytes.isEmpty {
                tail.append(bytes)
                if tail.count > 8192 { tail.removeFirst(tail.count - 8192) }
            }
        }
    }

    func waitForEOF() -> String {
        done.wait()
        return String(decoding: tail, as: UTF8.self)
    }
}
