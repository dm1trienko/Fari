import CryptoKit
import Darwin
import Foundation

struct SpeakerTurn: Codable, Equatable, Sendable {
    let start: Double
    let end: Double
    let speaker: Int
}

enum SpeakerDiarization {
    static let supported = true
    static var available: Bool {
        present(in: installation) && !FileManager.default.fileExists(atPath: invalidMarker(in: installation).path)
    }
    static var downloadSize: Int64 { assets.reduce(0) { $0 + Int64($1.size) } }

    private static let rate = 16_000
    private static let maximumFrames: Int = {
        // RIFF stores the byte count in UInt32. Sherpa processes the complete file;
        // budget for decoded float PCM, working copies and 512 MiB of runtime data.
        let riffFrames = (UInt64(UInt32.max) - 36) / 2
        let budget = ProcessInfo.processInfo.physicalMemory / 4
        let runtimeOverhead = UInt64(512 * 1_024 * 1_024)
        let audioBudget = budget > runtimeOverhead ? budget - runtimeOverhead : 0
        return Int(min(riffFrames, audioBudget / 16))
    }()
    private static let worker = DispatchQueue(label: "app.fari.speaker-diarization", qos: .utility)
    private static let cliName = "sherpa-onnx-offline-speaker-diarization"
    private static let runtimeBundle = "sherpa-onnx-v2.0.3-osx-universal2-shared-no-tts"
    private static let segmentationBundle = "sherpa-onnx-pyannote-segmentation-3-0"
    private static let segmentationModel = "pyannote.int8.onnx"
    private static let embeddingModel = "camplus.onnx"

    private static var installation: URL {
        let files = FileManager.default
        let support = files.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? files.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support", isDirectory: true)
        return support.appendingPathComponent("Fari/Speaker Diarization/2.0.3", isDirectory: true)
    }

    private static let assets = [
        Asset(link: "v2.0.3/\(runtimeBundle).tar.bz2", name: "sherpa.tar.bz2", size: 43_399_439,
              sha256: "9fa9f41b28b961a32ff538ae640dd54f7e92c3c2942d1a41728f36153e747ce5"),
        Asset(link: "speaker-segmentation-models/\(segmentationBundle).tar.bz2", name: "pyannote.tar.bz2", size: 6_958_444,
              sha256: "24615ee884c897d9d2ba09bb4d30da6bb1b15e685065962db5b02e76e4996488"),
        Asset(link: "speaker-recongition-models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx",
              name: embeddingModel, size: 28_281_165,
              sha256: "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b")
    ]
    private static let components = [
        Component(path: "bin/\(cliName)", size: 1_037_424,
                  sha256: "18f5eaff793c81a6ae8a17c622495dcc7ba94fcb9b7eaaf93a0b1e04ae4cefa4"),
        Component(path: "lib/libonnxruntime.dylib", size: 61_117_136,
                  sha256: "0181c2458590a90540a64ec218a78c9a4879f55747349253e54fa97d0d8de7eb"),
        Component(path: segmentationModel, size: 1_540_506,
                  sha256: "d582f4b4c6b48205de7e0643c57df0df5615a3c176189be3fc461e9d18827b5d"),
        Component(path: embeddingModel, size: 28_281_165,
                  sha256: "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b")
    ]

    static func prepare(progress: @escaping @Sendable (Double) -> Void = { _ in }) async throws {
        try await prepare(in: installation, progress: progress)
    }

    static func turns(in file: URL, progress: @escaping @Sendable (Double) -> Void = { _ in }) async throws -> [SpeakerTurn] {
        try await turns(in: file, using: installation, progress: progress)
    }

    // The path overloads also allow an isolated installation and smoke test without user data.
    static func prepare(in destination: URL, progress: @escaping @Sendable (Double) -> Void) async throws {
        try Task.checkCancellation()
        if present(in: destination) {
            let valid = try await blocking { cancellation in
                try validInstallation(destination, cancellation: cancellation)
            }
            if valid {
                try? FileManager.default.removeItem(at: invalidMarker(in: destination))
                progress(1)
                return
            }
        }

        let files = FileManager.default
        let root = destination.deletingLastPathComponent()
        let privacy: [FileAttributeKey: Any] = [.posixPermissions: 0o700]
        try files.createDirectory(at: root, withIntermediateDirectories: true, attributes: privacy)
        let stage = root.appendingPathComponent(".install-\(UUID().uuidString)", isDirectory: true)
        try files.createDirectory(at: stage, withIntermediateDirectories: false, attributes: privacy)
        defer { try? files.removeItem(at: stage) }
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpShouldSetCookies = false
        configuration.timeoutIntervalForRequest = 45
        configuration.timeoutIntervalForResource = 600
        let session = URLSession(configuration: configuration)
        defer { session.invalidateAndCancel() }

        var received = 0
        progress(0)
        for asset in assets {
            try Task.checkCancellation()
            let completedBytes = received
            try await asset.download(with: session, to: stage) { bytes in
                progress(Double(completedBytes + bytes) / Double(downloadSize) * 0.94)
            }
            received += asset.size
        }
        try await blocking { cancellation in
            try cancellation.check()
            try unpack(stage, cancellation: cancellation)
            guard try validInstallation(stage, cancellation: cancellation) else { throw Failure.integrity }
            try cancellation.check()
            try commit(stage, to: destination)
        }
        progress(1)
    }

    static func turns(in file: URL, using directory: URL,
                      progress: @escaping @Sendable (Double) -> Void) async throws -> [SpeakerTurn] {
        try await blocking { cancellation in
            guard present(in: directory) else { throw Failure.notInstalled }
            guard try validInstallation(directory, cancellation: cancellation) else {
                try? Data().write(to: invalidMarker(in: directory), options: .atomic)
                throw Failure.integrity
            }
            let samples = try temporaryFile()
            let output = try temporaryFile()
            defer { try? samples.close(); try? output.close() }
            let duration = try writeWave(file, output: samples, cancellation: cancellation, progress: progress)

            let executable = directory.appendingPathComponent("bin/\(cliName)")
            let guardTool = MediaAudioDecoder.bundledHelpers.appendingPathComponent("fari-media")
            let arguments = [String(getpid()), executable.path, "--segmentation.pyannote-model=\(directory.appendingPathComponent(segmentationModel).path)",
                             "--embedding.model=\(directory.appendingPathComponent(embeddingModel).path)",
                             "--segmentation.num-threads=2", "--embedding.num-threads=2", "--clustering.cluster-threshold=0.5",
                             "--min-duration-on=0.3", "--min-duration-off=0.5", "/dev/fd/0"]
            progress(0.55)
            try run(guardTool, arguments: arguments, input: samples, output: output, cancellation: cancellation)
            try output.seek(toOffset: 0)
            let limit = 4 * 1024 * 1024
            let text = try output.read(upToCount: limit + 1) ?? Data()
            guard text.count <= limit else { throw Failure.runtime }
            let result = parse(String(decoding: text, as: UTF8.self), duration: duration)
            progress(1)
            return result
        }
    }

    private static func writeWave(_ input: URL, output: FileHandle, cancellation: MediaAudioCancellation,
                                  progress: @escaping @Sendable (Double) -> Void) throws -> Double {
        let decoder = try MediaAudioDecoder(file: input, cancellation: cancellation)
        if let duration = decoder.duration, duration > Double(maximumFrames) / Double(rate) { throw Failure.tooLong }
        try output.write(contentsOf: waveHeader(0))
        var frames = 0
        progress(0)
        try decoder.stream { samples, elapsed in
            try cancellation.check()
            guard samples.count <= maximumFrames - frames else { throw Failure.tooLong }
            let pcm = samples.map { sample -> Int16 in
                guard sample.isFinite else { return 0 }
                return Int16((max(-1, min(1, sample)) * 32767).rounded()).littleEndian
            }
            try pcm.withUnsafeBytes { try output.write(contentsOf: Data($0)) }
            frames += pcm.count
            if let duration = decoder.duration, duration > 0 { progress(0.5 * min(1, elapsed / duration)) }
        }
        guard frames > 0 else { throw Failure.runtime }
        try output.seek(toOffset: 0)
        try output.write(contentsOf: waveHeader(frames))
        try output.seek(toOffset: 0)
        return Double(frames) / Double(rate)
    }

    private static func waveHeader(_ frames: Int) -> Data {
        var header = Data("RIFF".utf8)
        func append<T: FixedWidthInteger>(_ number: T) {
            var value = number.littleEndian
            Swift.withUnsafeBytes(of: &value) { header.append(contentsOf: $0) }
        }
        append(UInt32(36 + frames * 2))
        header.append(contentsOf: "WAVEfmt ".utf8)
        append(UInt32(16))
        append(UInt16(1))
        append(UInt16(1))
        append(UInt32(rate))
        append(UInt32(rate * 2))
        append(UInt16(2))
        append(UInt16(16))
        header.append(contentsOf: "data".utf8)
        append(UInt32(frames * 2))
        return header
    }

    private static func parse(_ output: String, duration: Double) -> [SpeakerTurn] {
        var names: [Int: Int] = [:]
        return output.split(whereSeparator: \.isNewline).compactMap { line in
            let words = line.split(whereSeparator: \.isWhitespace)
            guard words.count >= 4, words[1] == "--", let start = Double(words[0]), let end = Double(words[2]),
                  start.isFinite, end.isFinite, start >= 0, min(duration, end) > start,
                  words[3].hasPrefix("speaker_"), let id = Int(words[3].dropFirst(8)), id >= 0 else { return nil }
            let ordinal = names[id] ?? (names.count + 1)
            names[id] = ordinal
            return SpeakerTurn(start: start, end: min(duration, end), speaker: ordinal)
        }
    }

    private static func temporaryFile() throws -> FileHandle {
        // The CLI needs a seekable WAV. Unlink it immediately so even a crash leaves no recording on disk.
        let template = FileManager.default.temporaryDirectory.appendingPathComponent("fari-speakers.XXXXXX").path
        var path = Array(template.utf8CString)
        let fd = mkstemp(&path)
        guard fd >= 0 else { throw Failure.storage }
        guard unlink(path) == 0, fcntl(fd, F_SETFD, FD_CLOEXEC) == 0 else { close(fd); throw Failure.storage }
        return FileHandle(fileDescriptor: fd, closeOnDealloc: true)
    }

    private static func present(in directory: URL) -> Bool {
        FileManager.default.isExecutableFile(atPath: directory.appendingPathComponent("bin/\(cliName)").path)
            && components.allSatisfy { $0.isPresent(in: directory) }
    }

    private static func invalidMarker(in directory: URL) -> URL {
        directory.appendingPathComponent(".verification-failed")
    }

    private static func validInstallation(_ directory: URL, cancellation: MediaAudioCancellation) throws -> Bool {
        for component in components {
            try cancellation.check()
            let source = directory.appendingPathComponent(component.path)
            guard component.isPresent(in: directory),
                  try digest(source, cancellation: cancellation) == component.sha256 else { return false }
        }
        return true
    }

    private static func unpack(_ stage: URL, cancellation: MediaAudioCancellation) throws {
        let files = FileManager.default
        for directory in ["bin", "lib"] {
            try files.createDirectory(at: stage.appendingPathComponent(directory), withIntermediateDirectories: false,
                                      attributes: [.posixPermissions: 0o700])
        }
        let entries = [
            ("sherpa.tar.bz2", "\(runtimeBundle)/bin/\(cliName)", "bin/\(cliName)", 0o700),
            ("sherpa.tar.bz2", "\(runtimeBundle)/lib/libonnxruntime.dylib", "lib/libonnxruntime.dylib", 0o600),
            ("pyannote.tar.bz2", "\(segmentationBundle)/model.int8.onnx", segmentationModel, 0o600),
            ("pyannote.tar.bz2", "\(segmentationBundle)/LICENSE", "LICENSE-pyannote.txt", 0o600)
        ]
        for (archive, entry, path, mode) in entries {
            try cancellation.check()
            let destination = stage.appendingPathComponent(path)
            guard files.createFile(atPath: destination.path, contents: nil, attributes: [.posixPermissions: mode]) else {
                throw Failure.storage
            }
            let output = try FileHandle(forWritingTo: destination)
            defer { try? output.close() }
            try run(URL(fileURLWithPath: "/usr/bin/tar"), arguments: ["-xOf", stage.appendingPathComponent(archive).path, entry],
                    output: output, cancellation: cancellation)
        }
        for archive in ["sherpa.tar.bz2", "pyannote.tar.bz2"] {
            try files.removeItem(at: stage.appendingPathComponent(archive))
        }
    }

    private static func commit(_ stage: URL, to destination: URL) throws {
        if renamex_np(stage.path, destination.path, UInt32(RENAME_EXCL)) == 0 { return }
        guard errno == EEXIST, renamex_np(stage.path, destination.path, UInt32(RENAME_SWAP)) == 0 else {
            throw Failure.storage
        }
    }

    private static func run(_ executable: URL, arguments: [String], input: FileHandle = .nullDevice,
                            output: FileHandle, cancellation: MediaAudioCancellation) throws {
        let process = Process()
        process.executableURL = executable
        process.arguments = arguments
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        process.environment = ["PATH": "/usr/bin:/bin", "LC_ALL": "C"]
        try cancellation.check()
        do { try process.run() } catch { throw Failure.runtime }
        let registration: UUID
        do { registration = try cancellation.register { if process.isRunning { process.terminate() } } }
        catch {
            if process.isRunning { process.terminate() }
            process.waitUntilExit()
            throw error
        }
        defer { cancellation.unregister(registration) }
        process.waitUntilExit()
        try cancellation.check()
        guard process.terminationStatus == 0 else { throw Failure.runtime }
    }

    private static func digest(_ input: URL, cancellation: MediaAudioCancellation) throws -> String {
        var sum = SHA256()
        let file = try FileHandle(forReadingFrom: input)
        defer { try? file.close() }
        while let block = try file.read(upToCount: 1024 * 1024), !block.isEmpty {
            try cancellation.check()
            sum.update(data: block)
        }
        return sum.finalize().map { String(format: "%02x", $0) }.joined()
    }

    private static func blocking<T: Sendable>(_ action: @escaping @Sendable (MediaAudioCancellation) throws -> T) async throws -> T {
        let cancellation = MediaAudioCancellation()
        return try await withTaskCancellationHandler(operation: {
            try await withCheckedThrowingContinuation { continuation in
                worker.async {
                    do {
                        try cancellation.check()
                        continuation.resume(returning: try action(cancellation))
                    } catch { continuation.resume(throwing: error) }
                }
            }
        }, onCancel: { cancellation.cancel() })
    }

    private enum Failure: LocalizedError {
        case notInstalled, download, integrity, storage, tooLong, runtime

        var errorDescription: String? {
            switch self {
            case .notInstalled: return "Сначала загрузи модуль разделения голосов."
            case .download: return "Не удалось загрузить модуль разделения голосов с GitHub. Проверь подключение и повтори."
            case .integrity: return "Не удалось подтвердить целостность модуля разделения голосов. Загрузи его заново."
            case .storage: return "Не удалось создать временные файлы для разделения голосов. Проверь место на диске."
            case .tooLong: return "На этом Mac разделение голосов доступно для записей до \(maximumFrames / rate / 60) мин."
            case .runtime: return "Не удалось разделить голоса в этой записи."
            }
        }
    }

    private struct Asset: Sendable {
        let link: String
        let name: String
        let size: Int
        let sha256: String

        func download(with session: URLSession, to directory: URL, progress: @escaping @Sendable (Int) -> Void) async throws {
            let link = URL(string: "https://github.com/k2-fsa/sherpa-onnx/releases/download/\(link)")!
            let temporary: URL
            let response: URLResponse
            do {
                (temporary, response) = try await session.download(from: link, delegate: DownloadProgress(size: size, progress: progress))
            } catch {
                try Task.checkCancellation()
                throw Failure.download
            }
            defer { try? FileManager.default.removeItem(at: temporary) }
            guard let http = response as? HTTPURLResponse, http.statusCode == 200 else { throw Failure.download }
            let destination = directory.appendingPathComponent(name)
            try FileManager.default.moveItem(at: temporary, to: destination)
            let expected = Component(path: name, size: size, sha256: sha256)
            let verified = try await blocking { cancellation in
                try expected.isPresent(in: directory) && digest(destination, cancellation: cancellation) == expected.sha256
            }
            guard verified else { throw Failure.integrity }
            progress(size)
        }
    }

    private struct Component: Sendable {
        let path: String
        let size: Int
        let sha256: String

        func isPresent(in directory: URL) -> Bool {
            guard let attributes = try? directory.appendingPathComponent(path)
                .resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]) else { return false }
            return attributes.isRegularFile == true && attributes.isSymbolicLink != true && attributes.fileSize == size
        }
    }

    private final class DownloadProgress: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
        let size: Int
        let progress: @Sendable (Int) -> Void

        init(size: Int, progress: @escaping @Sendable (Int) -> Void) {
            self.size = size
            self.progress = progress
        }

        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {}

        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                        totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
            guard totalBytesWritten <= Int64(size) else { downloadTask.cancel(); return }
            progress(Int(totalBytesWritten))
        }
    }
}
