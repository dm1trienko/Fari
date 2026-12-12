import AppKit
import AVFoundation
import SwiftUI
import UniformTypeIdentifiers

struct FileTimecodesTarget: Identifiable {
    let id: UUID
    let filename: String
    let queueID: UUID?
    let mediaURL: URL?
    let store: TranscriptHistory
}

struct FileTimecodeActivity {
    enum Phase { case waiting, running, stopping }
    let target: FileTimecodesTarget
    let speakers: Bool
    var phase: Phase = .waiting
    var progress: Double = 0

    var status: String {
        switch phase {
        case .waiting: return "Таймкоды в очереди"
        case .running:
            if progress <= 0 { return "Создание таймкодов…" }
            return "Таймкоды · \(min(99, Int((progress * 100).rounded())))%"
        case .stopping: return "Остановка таймкодов…"
        }
    }
}

@MainActor
struct TimecodeStatusBar: View {
    @ObservedObject var studio: StudioState
    let activity: FileTimecodeActivity
    let showDetails: Bool

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: "captions.bubble").foregroundStyle(StudioColor.accent)
            VStack(alignment: .leading, spacing: 2) {
                Text(activity.status).font(.callout.weight(.medium).monospacedDigit())
                Text(verbatim: activity.target.filename)
                    .font(.callout).foregroundStyle(StudioColor.secondary)
                    .lineLimit(1).truncationMode(.middle).help(activity.target.filename)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if showDetails {
                Button("Открыть") { studio.showTimecodes(activity.target) }
                    .dictationButton().fixedSize()
                    .accessibilityLabel("Открыть таймкоды файла " + activity.target.filename)
            }
            if let job = activity.target.queueID, activity.phase != .stopping {
                Button("Остановить") { studio.onCancelFileTimecodes(job) }
                    .dictationButton().fixedSize()
                    .accessibilityLabel("Остановить создание таймкодов для " + activity.target.filename)
                    .accessibilityIdentifier("fari.timecodes.stop")
            }
        }
        .padding(.horizontal, 12).padding(.vertical, 8)
        .background(StudioColor.accent.opacity(0.08), in: RoundedRectangle(cornerRadius: 12))
    }
}

@MainActor
struct FileTimecodesView: View {
    @ObservedObject var studio: StudioState
    let target: FileTimecodesTarget
    @StateObject private var document = TimecodesDocument()

    private var operationID: UUID { target.queueID ?? target.id }
    private var working: Bool { studio.timingFileID == operationID }
    private var problem: String? { studio.timingError[operationID] ?? document.error }

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            VStack(alignment: .leading, spacing: 3) {
                Text("Таймкоды").font(.title2.weight(.semibold)).accessibilityAddTraits(.isHeader)
                Text(verbatim: target.filename).font(.callout).foregroundStyle(.secondary)
                    .lineLimit(1).truncationMode(.middle)
            }
            if !document.segments.isEmpty {
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 0) {
                        ForEach(document.segments.indices, id: \.self) { i in
                            let part = document.segments[i]
                            HStack(alignment: .firstTextBaseline, spacing: 13) {
                                if let url = target.mediaURL {
                                    Button { document.togglePlayback(index: i, segment: part, file: url) } label: {
                                        Image(systemName: document.playingIndex == i && !document.paused ? "pause.fill" : "play.fill")
                                            .frame(width: 20, height: 20)
                                    }
                                    .buttonStyle(.plain).foregroundStyle(.secondary)
                                    .accessibilityLabel(document.playingIndex == i && !document.paused ? "Приостановить фразу" : "Воспроизвести фразу с " + TimecodesDocument.clock(part.start))
                                }
                                Text(TimecodesDocument.clock(part.start) + "–" + TimecodesDocument.clock(part.end))
                                    .font(.caption.monospacedDigit()).foregroundStyle(.secondary).fixedSize()
                                VStack(alignment: .leading, spacing: 3) {
                                    if document.includeSpeakers, let speaker = part.speaker {
                                        Text("Голос \(speaker)").font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                                    }
                                    Text(verbatim: part.text).font(.body).textSelection(.enabled)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .padding(.vertical, 7)
                            if i < document.segments.count - 1 { Divider() }
                        }
                    }
                }
                .frame(minHeight: 100, idealHeight: 245, maxHeight: 300)
                .accessibilityLabel("Фразы с временными отметками")
            } else if document.loading && !working {
                ProgressView().controlSize(.small).accessibilityLabel("Загрузка таймкодов")
            } else if target.queueID != nil && !working {
                Text("Fari еще раз прослушает файл и укажет начало и конец каждой фразы.")
                    .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            } else if !working {
                Text("Для этой расшифровки нет сохраненных таймкодов.").font(.callout).foregroundStyle(.secondary)
            }
            if !document.loading && (document.hasSpeakers || (target.queueID != nil && SpeakerDiarization.supported)) {
                Toggle(document.hasSpeakers ? "Показывать голоса" : "Различать голоса", isOn: $document.includeSpeakers)
                    .toggleStyle(.switch).controlSize(.small).disabled(working)
                    .accessibilityIdentifier("fari.timecodes.speakers")
                if needsSpeakerDownload && !working {
                    let size = ByteCountFormatter.string(fromByteCount: SpeakerDiarization.downloadSize, countStyle: .file)
                    Text("Fari скачает пакет для различения голосов (\(size)). Обработка пройдет на Mac.")
                        .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
            }
            if let activity = studio.timing, working {
                VStack(alignment: .leading, spacing: 7) {
                    HStack {
                        Text(activity.status).font(.callout.weight(.medium).monospacedDigit())
                        Spacer()
                        if activity.speakers { Text("С различением голосов").font(.caption).foregroundStyle(.secondary) }
                    }
                    if activity.phase == .running {
                        ProgressView(value: activity.progress > 0 ? activity.progress : nil, total: 1.0)
                            .progressViewStyle(.linear).accessibilityLabel("Создание таймкодов")
                    } else if activity.phase == .waiting,
                              let current = studio.fileQueue.first(where: { $0.status == .running }) {
                        Text("Сначала завершится расшифровка «" + current.fileName + "».")
                            .font(.callout).foregroundStyle(.secondary).lineLimit(2).truncationMode(.middle)
                    }
                    Text("При остановке готовая расшифровка сохранится.")
                        .font(.callout).foregroundStyle(.secondary)
                }
            } else if let other = studio.timing, target.queueID != nil,
                      document.segments.isEmpty || (document.includeSpeakers && !document.hasSpeakers) {
                TimecodeStatusBar(studio: studio, activity: other, showDetails: false)
                Text("Дождись завершения или останови задачу, чтобы создать таймкоды для этого файла.")
                    .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            if let problem {
                Label(problem, systemImage: "exclamationmark.circle").font(.callout)
                    .foregroundStyle(Color(nsColor: .systemRed)).fixedSize(horizontal: false, vertical: true)
            }
            HStack(spacing: 8) {
                if !working && !document.segments.isEmpty {
                    Menu {
                        Button("Субтитры (.srt)") { document.export(target.filename, srt: true) }
                        Button("Текст с таймкодами (.txt)") { document.export(target.filename, srt: false) }
                    } label: { Label("Экспорт…", systemImage: "square.and.arrow.up") }
                    .fixedSize()
                }
                if working, studio.timing?.phase != .stopping {
                    Button("Продолжить в фоне") { studio.continueTimecodesInBackground() }
                        .dictationButton(prominent: true)
                        .accessibilityIdentifier("fari.timecodes.background")
                } else if target.queueID != nil, studio.timing == nil, !document.loading,
                          document.segments.isEmpty || (document.includeSpeakers && !document.hasSpeakers) {
                    Button(generateTitle) { document.stopPlayback(); studio.onGenerateFileTimecodes(target, document.includeSpeakers) }
                        .dictationButton(prominent: true)
                        .accessibilityIdentifier("fari.timecodes.generate")
                }
                Spacer(minLength: 0)
                Button(working && studio.timing?.phase != .stopping ? "Остановить и закрыть" : "Закрыть") {
                    studio.showTimecodes(nil)
                }
                .dictationButton().keyboardShortcut(.cancelAction)
                .accessibilityIdentifier("fari.timecodes.close")
            }
        }
        .padding(21).frame(width: 475, alignment: .leading)
        .task(id: target.id) {
            if working, let timing = studio.timing { document.includeSpeakers = timing.speakers }
            await document.load(target)
        }
        .onChange(of: studio.timingFileID) { previous, current in
            if previous == operationID && current != operationID { document.refresh(target) }
        }
        .onReceive(DistributedNotificationCenter.default().publisher(for: .fariTranscriptHistoryChanged)) { _ in
            document.refresh(target)
        }
        .onDisappear { document.cancelRead(); document.stopPlayback() }
    }
    private var needsSpeakerDownload: Bool {
        !document.hasSpeakers && document.includeSpeakers && !SpeakerDiarization.available
    }

    private var generateTitle: String {
        if document.segments.isEmpty { return needsSpeakerDownload ? "Скачать и создать таймкоды" : "Создать таймкоды" }
        return needsSpeakerDownload ? "Скачать и различить голоса" : "Различить голоса"
    }
}

@MainActor
private final class TimecodesDocument: ObservableObject {
    @Published var includeSpeakers = false
    @Published private(set) var hasSpeakers = false
    @Published private(set) var segments: [TranscriptSegment] = []
    @Published private(set) var loading = true
    @Published private(set) var error: String?
    @Published private(set) var playingIndex: Int?
    @Published private(set) var paused = false
    private var positioned = false
    private var player: AVPlayer?
    private var playRequest: Task<Void, Never>?
    private var playbackID = UUID()
    private var scopedFile: URL?
    private var endObserver: NSObjectProtocol?
    private var statusObserver: NSKeyValueObservation?
    private var read: Task<Void, Never>?
    private var token = UUID()

    func load(_ target: FileTimecodesTarget) async {
        let id = UUID()
        token = id
        do {
            let found = try await Task.detached(priority: .userInitiated) { try target.store.timecodes(id: target.id) }.value
            guard token == id, !Task.isCancelled else { return }
            let labeled = found.contains { $0.speaker != nil }
            if labeled && !hasSpeakers { includeSpeakers = true }
            hasSpeakers = labeled
            segments = found
            error = nil
        } catch {
            guard token == id, !Task.isCancelled else { return }
            self.error = error.localizedDescription
        }
        loading = false
    }

    func refresh(_ target: FileTimecodesTarget) {
        read?.cancel()
        read = Task { await load(target) }
    }

    func cancelRead() {
        token = UUID()
        read?.cancel()
    }

    func togglePlayback(index: Int, segment: TranscriptSegment, file: URL) {
        if playingIndex == index {
            paused.toggle()
            if positioned {
                if paused { player?.pause() } else { player?.play() }
            }
            return
        }
        stopPlayback()
        let token = playbackID
        error = nil
        if file.startAccessingSecurityScopedResource() { scopedFile = file }
        guard FileManager.default.isReadableFile(atPath: file.path) else {
            stopPlayback()
            error = "Исходный файл недоступен. Проверь его расположение и доступ к нему."
            return
        }
        playingIndex = index
        playRequest = Task { [weak self] in
            do {
                let asset = AVURLAsset(url: file)
                let playable = try await asset.load(.isPlayable)
                let tracks = try await asset.loadTracks(withMediaType: .audio)
                guard let self, self.playbackID == token, !Task.isCancelled else { return }
                guard playable, !tracks.isEmpty else {
                    self.stopPlayback()
                    self.error = "macOS не может воспроизвести этот формат. Таймкоды можно экспортировать."
                    return
                }
                let item = AVPlayerItem(asset: asset)
                item.forwardPlaybackEndTime = CMTime(seconds: segment.end, preferredTimescale: 1000)
                let player = AVPlayer(playerItem: item)
                self.player = player
                self.endObserver = NotificationCenter.default.addObserver(forName: AVPlayerItem.didPlayToEndTimeNotification,
                                                                          object: item, queue: .main) { [weak self] _ in
                    Task { @MainActor in if self?.playbackID == token { self?.stopPlayback() } }
                }
                self.statusObserver = item.observe(\.status, options: [.initial, .new]) { [weak self] item, _ in
                    guard item.status == .failed else { return }
                    Task { @MainActor in
                        guard let self, self.playbackID == token else { return }
                        self.stopPlayback()
                        self.error = "Не удалось воспроизвести фрагмент исходного файла."
                    }
                }
                let seek = await player.seek(to: CMTime(seconds: segment.start, preferredTimescale: 1000),
                                             toleranceBefore: .zero, toleranceAfter: .zero)
                guard self.playbackID == token, !Task.isCancelled else { return }
                guard seek else {
                    self.stopPlayback()
                    self.error = "Не удалось перейти к выбранной фразе."
                    return
                }
                self.positioned = true
                if !self.paused { player.play() }
            } catch {
                guard let self, self.playbackID == token, !Task.isCancelled else { return }
                self.stopPlayback()
                self.error = "Не удалось открыть исходный файл для воспроизведения."
            }
        }
    }

    func stopPlayback() {
        playbackID = UUID()
        playRequest?.cancel()
        playRequest = nil
        if let endObserver { NotificationCenter.default.removeObserver(endObserver) }
        endObserver = nil
        statusObserver = nil
        player?.pause()
        player?.replaceCurrentItem(with: nil)
        player = nil
        positioned = false
        playingIndex = nil
        paused = false
        scopedFile?.stopAccessingSecurityScopedResource()
        scopedFile = nil
    }

    func export(_ filename: String, srt: Bool) {
        let panel = NSSavePanel()
        let ext = srt ? "srt" : "txt"
        panel.allowedContentTypes = [UTType(filenameExtension: ext) ?? .plainText]
        panel.canCreateDirectories = true
        panel.title = srt ? "Сохранить субтитры" : "Сохранить текст с таймкодами"
        panel.nameFieldStringValue = URL(fileURLWithPath: filename).deletingPathExtension().lastPathComponent + "." + ext
        let parts = segments
        let withSpeakers = includeSpeakers
        let didChoose: (NSApplication.ModalResponse) -> Void = { [weak self] response in
            guard response == .OK, let url = panel.url else { return }
            Task {
                do {
                    try await Task.detached(priority: .userInitiated) {
                        try Self.render(parts, srt: srt, withSpeakers: withSpeakers).write(to: url, atomically: true, encoding: .utf8)
                    }.value
                } catch { self?.error = error.localizedDescription }
            }
        }
        if let window = NSApp.keyWindow { panel.beginSheetModal(for: window, completionHandler: didChoose) }
        else { panel.begin(completionHandler: didChoose) }
    }

    nonisolated static func clock(_ time: Double) -> String {
        guard let seconds = Int64(exactly: time.rounded(.down)), seconds >= 0 else { return "—" }
        let minutes = seconds / 60
        if minutes >= 60 { return String(format: "%lld:%02lld:%02lld", minutes / 60, minutes % 60, seconds % 60) }
        return String(format: "%02lld:%02lld", minutes, seconds % 60)
    }

    private nonisolated static func srtClock(_ milliseconds: Int64) -> String {
        let seconds = milliseconds / 1000
        return String(format: "%02lld:%02lld:%02lld,%03lld", seconds / 3600, seconds / 60 % 60, seconds % 60, milliseconds % 1000)
    }

    nonisolated static func render(_ segments: [TranscriptSegment], srt: Bool, withSpeakers: Bool) throws -> String {
        try segments.enumerated().map { index, part in
            let text = withSpeakers ? (part.speaker.map { "Голос \($0): " } ?? "") + part.text : part.text
            if srt {
                guard let start = Int64(exactly: (part.start * 1000).rounded()),
                      let finish = Int64(exactly: (part.end * 1000).rounded()),
                      start >= 0, start < Int64.max, finish >= start else {
                    throw NSError(domain: "Fari.Subtitles", code: 1, userInfo: [
                        NSLocalizedDescriptionKey: "В записи есть временная отметка за пределами формата SRT."
                    ])
                }
                let end = max(start + 1, finish)
                return "\(index + 1)\n\(srtClock(start)) --> \(srtClock(end))\n\(text)"
            }
            return "[\(clock(part.start))–\(clock(part.end))] \(text)"
        }.joined(separator: srt ? "\n\n" : "\n") + "\n"
    }
}
