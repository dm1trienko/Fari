import Foundation

// Linked against the app's actual models, storage, WAV writer and checksummer.
@main struct Exchange {
    static func id(_ value: Int) -> UUID {
        UUID(uuidString: String(format: "8fa64dc0-1f12-4aa3-926f-%012x", value))!
    }
    static let frames = 48_000
    static let lead = 1.0 / Double(frames)
    static let times = [0.0, lead, 1.0 / 3, 0.123456789, 1.0]

    static func require(_ value: Bool, _ why: String) throws {
        if !value { throw RecorderFailure("Swift: " + why) }
    }

    static func fixture(_ old: Bool) -> RecorderSession {
        var mic = RecorderSource.mic("fixture.mic", name: "Микрофон")
        mic.id = id(old ? 12 : 10)
        mic.gain = 1.25
        mic.effects = .voice
        mic.effects.bass = 0.5
        mic.effects.treble = -0.25
        mic.effects.order = [.tone, .highPass, .compression, .noiseReduction]
        var app = RecorderSource.app("fixture.app", name: "Приложение")
        app.id = id(11)
        app.outputUIDs = ["fixture.headphones", "fixture.speakers"]
        app.excludeIDs = ["fixture.excluded"]
        app.redirect = true
        let date = Date(timeIntervalSince1970: old ? 1_690_000_123 : 1_790_000_123.456789)
        var item = RecorderSession(id: id(old ? 4 : 3), title: old ? "Старая запись" : "Разговор",
            date: date, mode: old ? .voice : .conversation, folderID: id(old ? 1 : 2),
            duration: 1, tracks: (old ? [mic] : [mic, app]).map {
                RecorderTrack(source: $0, file: $0.filename, bytes: 96_080, duration: 1, waveform: [0, 0.03125, 0.015625])
            }, quality: .wav)
        if old { return item }
        item.model = "gigaam-v4"
        item.pending = RecorderPreparation(convert: false, model: "gigaam-multilingual-v2", speakers: true, smartName: false)
        item.pinned = true
        item.suggestedTitle = "Встреча в среду"
        item.notes = "Строка 1\nЗвук / музыка 🎵"
        item.bookmarks = [RecorderBookmark(id: id(20), time: 0.123456789, title: "Точка входа")]
        item.events = [RecorderEvent(id: id(21), time: 0.25, sourceID: app.id, message: "Подключен вход")]
        item.phrases = [
            RecorderPhrase(id: id(30), sourceID: mic.id, start: lead, end: 0.5, text: "Ёмкость системы", speaker: 2),
            RecorderPhrase(id: id(31), sourceID: app.id, start: 1.0 / 3, end: 0.9, text: "Одновременная речь")
        ]
        return item
    }

    static func writeAudio(_ track: RecorderTrack, _ index: Int, _ directory: URL) throws {
        let handle = try RecorderWriterDirectory(directory, create: false)
        let file = try RecorderWriterWAV(id: track.id, directory: handle)
        let samples: [Int16] = (0..<frames).map { Int16(($0 * 37 + index * 89) % 2048 - 1024) }
        try file.write(samples[...], at: 0)
        try file.checkpoint()
    }

    static func writeLinks(_ row: RecorderSession, _ root: URL) throws {
        let links = times.map { row.link(at: $0) }.joined(separator: "\n")
        try Data(links.utf8).write(to: root.appendingPathExtension("swift.links"))
    }

    static func create(_ store: RecorderStore) async throws {
        var tree = RecorderTree()
        try tree.set(RecorderFolder(id: id(1), name: "Учеба"))
        try tree.set(RecorderFolder(id: id(2), name: "Встречи", parentID: id(1)))
        try await store.setFolders(tree)
        for old in [false, true] {
            var row = fixture(old)
            let directory = try await store.create(row)
            for i in row.tracks.indices {
                let track = row.tracks[i]
                try writeAudio(track, i, directory)
                if !old { row.tracks[i].sha256 = try RecorderAudioFile(track.url(in: directory)).checksum() }
            }
            row.finished = true
            try await store.save(row)
            await store.release(row.id)
            if !old { try writeLinks(row, store.root) }
        }
    }

    static func read(_ store: RecorderStore, rename: Bool) async throws {
        var shelf = try await store.load()
        try require(shelf.sessions.map(\.id) == [id(3), id(4)] && shelf.notices.isEmpty, "catalog \(shelf.notices)")
        let folder = rename ? "Учеба / Встречи" : "Материалы / Встречи"
        try require(!shelf.foldersReadOnly && shelf.tree.path(id(2)) == folder && shelf.tree.contains(id(1), id(2)), "folders")
        for (index, row) in shelf.sessions.enumerated() {
            var expected = fixture(index == 1)
            expected.finished = true
            if !rename {
                expected.title += " · Проверено"
                expected.manuallyNamed = true
            }
            try require(abs(expected.date.timeIntervalSince(row.date)) < 0.000001, "submillisecond date")
            expected.date = row.date
            guard let directory = await store.folder(for: row.id) else { throw RecorderFailure("Missing directory") }
            for (i, track) in row.tracks.enumerated() {
                let file = track.url(in: directory)
                let bytes = try Data(contentsOf: file)
                try require(bytes.count == 96_080 && bytes.prefix(80) == RecorderWriterWAV.header(frames: Int64(frames)), "WAV")
                let digest = try RecorderAudioFile(file).checksum(expected: track.sha256)
                if index == 0 { expected.tracks[i].sha256 = digest }
            }
            try require(row == expected, "fields, routing, digest or phrases")
            if index != 0 { continue }
            let phrases = try RecorderCodec.decode([RecorderPhrase].self,
                from: Data(contentsOf: directory.appendingPathComponent("transcript.json")))
            let text = try String(contentsOf: directory.appendingPathComponent("transcript.txt"), encoding: .utf8)
            try require(phrases == row.phrases && text == row.transcript, "transcript sidecars")
            let links = try String(contentsOf: store.root.appendingPathExtension("dotnet.links"), encoding: .utf8)
                .split(separator: "\n")
            try require(links.count == times.count, "link count")
            for (link, time) in zip(links, times) {
                guard let url = URL(string: String(link)), let parsed = RecorderSession.parseLink(url) else {
                    throw RecorderFailure("Invalid .NET link: \(link)")
                }
                try require(parsed.id == row.id && abs(parsed.time - time) < 1e-14, "link time \(link)")
            }
        }
        if rename {
            try shelf.tree.set(RecorderFolder(id: id(1), name: "Материалы"))
            try await store.setFolders(shelf.tree)
            for var row in shelf.sessions {
                row.title += " · Проверено"
                row.manuallyNamed = true
                try await store.save(row)
            }
            try writeLinks(shelf.sessions[0], store.root)
        }
    }

    static func main() async {
        do {
            let args = CommandLine.arguments
            try require(args.count == 3 && ["create", "rename", "verify"].contains(args[1]), "arguments")
            let root = URL(fileURLWithPath: args[2], isDirectory: false)
            let scratch = root.deletingLastPathComponent()
            try require(["mac", "windows"].contains(root.lastPathComponent) &&
                scratch.lastPathComponent.hasPrefix("fari-interop.") &&
                FileManager.default.fileExists(atPath: scratch.appendingPathComponent(".fixture").path), "isolated root required")
            if args[1] == "create" {
                try require(!FileManager.default.fileExists(atPath: root.path), "new fixture required")
            } else {
                let info = try FileManager.default.attributesOfItem(atPath: root.path)
                try require(info[.type] as? FileAttributeType == .typeDirectory, "fixture is not a directory")
            }
            let store = RecorderStore(location: RecorderLocation(root: root, pointer: scratch.appendingPathComponent("unused")))
            if args[1] == "create" { try await create(store) }
            else { try await read(store, rename: args[1] == "rename") }
        } catch {
            FileHandle.standardError.write(Data((error.localizedDescription + "\n").utf8))
            exit(1)
        }
    }
}
