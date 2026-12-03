import AppKit
import Darwin
import UniformTypeIdentifiers

struct TranscriptExportItem: Encodable, Sendable {
    let filename: String
    let text: String
    let modelID: String
    let date: Date

    private enum CodingKeys: String, CodingKey {
        case filename, text, date
        case modelID = "model"
    }

    init(filename: String, text: String, modelID: String, date: Date) {
        let leaf = filename.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init) ?? ""
        let cleaned = leaf.components(separatedBy: .controlCharacters).joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        self.filename = cleaned.isEmpty || cleaned == "." || cleaned == ".." ? "Расшифровка" : cleaned
        self.text = text
        self.modelID = modelID
        self.date = date
    }

    fileprivate var fileStem: String {
        let stem = (filename as NSString).deletingPathExtension
            .replacingOccurrences(of: ":", with: "-")
            .trimmingCharacters(in: .whitespacesAndNewlines.union(CharacterSet(charactersIn: ".")))
        // Leave room for both a collision suffix and the extension on macOS volumes.
        var result = ""
        var byteCount = 0
        for character in stem.precomposedStringWithCanonicalMapping {
            byteCount += character.utf8.count
            if byteCount > 210 { break }
            result.append(character)
        }
        return result.isEmpty ? "Расшифровка" : result
    }
}

enum TranscriptExportFormat: String, CaseIterable, Identifiable, Sendable {
    case text, markdown, json, separateText
    var id: Self { self }

    var title: String {
        switch self {
        case .text: return "Общий текст (.txt)"
        case .markdown: return "Markdown (.md)"
        case .json: return "JSON (.json)"
        case .separateText: return "Отдельные TXT в папку"
        }
    }

    fileprivate var fileExtension: String {
        switch self {
        case .text, .separateText: return "txt"
        case .markdown: return "md"
        case .json: return "json"
        }
    }

    fileprivate var contentType: UTType {
        switch self {
        case .text, .separateText: return .plainText
        case .markdown: return UTType(filenameExtension: "md") ?? .plainText
        case .json: return .json
        }
    }
}

private struct TranscriptExportError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

@MainActor
final class TranscriptExporter {
    private var activePanel: NSSavePanel?

    /// Relative order is kept for every format. Only pass finished jobs.
    func present(items: [TranscriptExportItem], format: TranscriptExportFormat, in window: NSWindow?,
                 completion: ((Result<[URL], Error>?) -> Void)? = nil) {
        if let panel = activePanel {
            panel.makeKeyAndOrderFront(nil)
            return
        }
        guard !items.isEmpty else { completion?(nil); return }
        let panel: NSSavePanel
        if format == .separateText {
            let folders = NSOpenPanel()
            folders.title = "Сохранить отдельные тексты"
            folders.canChooseDirectories = true
            folders.canChooseFiles = false
            folders.allowsMultipleSelection = false
            folders.prompt = "Сохранить сюда"
            panel = folders
        } else {
            panel = NSSavePanel()
            panel.title = items.count == 1 ? "Сохранить расшифровку" : "Экспортировать расшифровки"
            panel.allowedContentTypes = [format.contentType]
            panel.canSelectHiddenExtension = true
            let stem = items.count == 1 ? items[0].fileStem : "Расшифровки Fari"
            panel.nameFieldStringValue = stem + "." + format.fileExtension
        }
        panel.canCreateDirectories = true
        if items.count > 1 {
            panel.message = "Готовых записей в очереди: \(items.count)"
            panel.accessoryView = Self.fileList(items)
            if let folders = panel as? NSOpenPanel { folders.isAccessoryViewDisclosed = true }
        }
        activePanel = panel
        let didChoose: (NSApplication.ModalResponse) -> Void = { [weak self, weak window] response in
            self?.activePanel = nil
            guard response == .OK, let url = panel.url else { completion?(nil); return }
            Task {
                let result = await Task.detached(priority: .userInitiated) {
                    Result { try Self.write(items: items, format: format, to: url) }
                }.value
                if case .failure(let error) = result {
                    let alert = NSAlert(error: error)
                    alert.messageText = "Не удалось экспортировать расшифровки"
                    alert.informativeText = error.localizedDescription
                    if let window { alert.beginSheetModal(for: window, completionHandler: nil) }
                    else { alert.runModal() }
                }
                completion?(result)
            }
        }
        if let window { panel.beginSheetModal(for: window, completionHandler: didChoose) }
        else { panel.begin(completionHandler: didChoose) }
    }

    private static func fileList(_ items: [TranscriptExportItem]) -> NSView {
        let names = NSTextView.scrollableTextView()
        let visibleRows = min(4, items.count)
        names.frame = NSRect(x: 0, y: 0, width: 380, height: visibleRows * 19 + 10)
        names.hasVerticalScroller = items.count > visibleRows
        names.autohidesScrollers = true
        names.drawsBackground = false
        if let text = names.documentView as? NSTextView {
            text.isEditable = false
            text.isSelectable = true
            text.isRichText = false
            text.drawsBackground = false
            text.font = .systemFont(ofSize: 12)
            text.textColor = .secondaryLabelColor
            text.textContainerInset = NSSize(width: 2, height: 3)
            text.string = items.enumerated().map { "\($0.offset + 1). \($0.element.filename)" }.joined(separator: "\n")
            text.setAccessibilityLabel("Записи в порядке экспорта")
        }
        return names
    }

    nonisolated static func write(items: [TranscriptExportItem], format: TranscriptExportFormat, to url: URL) throws -> [URL] {
        guard !items.isEmpty else { throw TranscriptExportError("В очереди пока нет готовых расшифровок.") }
        guard url.isFileURL else { throw TranscriptExportError("Выбери файл или папку на Mac.") }
        let granted = url.startAccessingSecurityScopedResource()
        defer { if granted { url.stopAccessingSecurityScopedResource() } }
        if format == .separateText { return try writeSeparate(items, to: url) }

        let data: Data
        if format == .json {
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
            data = try encoder.encode(items)
        } else if format == .text && items.count == 1 {
            data = Data(items[0].text.utf8)
        } else {
            let sections = items.map { item -> String in
                if format == .markdown {
                    let heading = item.filename.reduce(into: "") { escaped, character in
                        if "\\`*_[]<>#|&".contains(character) { escaped.append("\\") }
                        escaped.append(character)
                    }
                    return "## " + heading + "\n\n" + item.text
                }
                return item.filename + "\n\n" + item.text
            }
            data = Data(sections.joined(separator: "\n\n").utf8)
        }
        try data.write(to: url, options: .atomic)
        return [url]
    }

    private nonisolated static func writeSeparate(_ items: [TranscriptExportItem], to folder: URL) throws -> [URL] {
        guard try folder.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true else {
            throw TranscriptExportError("Для отдельных TXT выбери папку.")
        }
        let files = FileManager.default
        let staging = folder.appendingPathComponent(".fari-export-" + UUID().uuidString, isDirectory: true)
        try files.createDirectory(at: staging, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? files.removeItem(at: staging) }

        var staged: [(URL, String)] = []
        for (index, item) in items.enumerated() {
            let file = staging.appendingPathComponent(String(index))
            try Data(item.text.utf8).write(to: file)
            staged.append((file, item.fileStem))
        }

        // Publish each complete file with an exclusive rename. Concurrent exports and
        // pre-existing names are both handled by the filesystem, including case folds.
        var published: [(url: URL, identity: FileIdentity)] = []
        var nextSuffix: [String: Int] = [:]
        do {
            for (file, stem) in staged {
                let identity = try FileIdentity(file)
                var n = nextSuffix[stem] ?? 1
                while true {
                    let filename = n == 1 ? stem + ".txt" : stem + " (" + String(n) + ").txt"
                    let target = folder.appendingPathComponent(filename)
                    if renamex_np(file.path, target.path, UInt32(RENAME_EXCL)) == 0 {
                        published.append((target, identity))
                        nextSuffix[stem] = n + 1
                        break
                    }
                    let code = errno
                    guard code == EEXIST else {
                        throw NSError(domain: NSPOSIXErrorDomain, code: Int(code),
                                      userInfo: [NSFilePathErrorKey: target.path])
                    }
                    n += 1
                }
            }
        } catch {
            // Keep a later replacement or edit made by another process during rollback.
            for (url, identity) in published where (try? FileIdentity(url)) == identity {
                try? files.removeItem(at: url)
            }
            throw error
        }
        return published.map(\.url)
    }
}

private struct FileIdentity: Equatable {
    let device: dev_t
    let inode: ino_t
    let bytes: off_t
    let seconds: Int
    let nanoseconds: Int

    init(_ url: URL) throws {
        var info = stat()
        guard lstat(url.path, &info) == 0 else {
            throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno), userInfo: [NSFilePathErrorKey: url.path])
        }
        device = info.st_dev
        inode = info.st_ino
        bytes = info.st_size
        seconds = info.st_mtimespec.tv_sec
        nanoseconds = info.st_mtimespec.tv_nsec
    }
}
