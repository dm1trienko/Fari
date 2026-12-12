import AppKit
import AVFoundation
import SwiftUI
import UniformTypeIdentifiers

@MainActor
struct DictationPlayback: View {
    let url: URL
    let timestamp: Date
    @StateObject private var player = RecordingPlayer()

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 10) {
                Button { player.toggle() } label: {
                    Image(systemName: player.playing ? "pause.circle.fill" : "play.circle.fill")
                        .font(.system(size: 27)).foregroundStyle(StudioColor.accent)
                }
                .buttonStyle(.plain)
                .accessibilityLabel(player.playing ? "Приостановить" : "Слушать запись")
                .disabled(player.duration <= 0)
                Text(Self.time(player.position)).monospacedDigit()
                Slider(value: Binding(get: { player.position }, set: { player.seek($0) }),
                       in: 0...max(0.01, player.duration))
                    .accessibilityLabel("Позиция в записи").accessibilityValue(Self.time(player.position))
                    .controlSize(.small).disabled(player.duration <= 0)
                Text(Self.time(player.duration)).monospacedDigit()
                Button { player.export(url, timestamp: timestamp) } label: {
                    Image(systemName: "square.and.arrow.down").font(.system(size: 15))
                        .frame(width: 24, height: 24)
                }
                .buttonStyle(.plain).help("Сохранить звук как WAV…")
                .accessibilityLabel("Сохранить звук как WAV")
            }
            .font(.caption).foregroundStyle(StudioColor.secondary)
            if let error = player.error {
                Text(error).font(.caption).foregroundStyle(StudioColor.error)
            }
        }
        .onAppear { player.open(url) }
        .onDisappear { player.close() }
    }

    private static func time(_ seconds: Double) -> String {
        let t = Int(max(0, seconds))
        return t < 3600 ? String(format: "%d:%02d", t / 60, t % 60)
                         : String(format: "%d:%02d:%02d", t / 3600, (t / 60) % 60, t % 60)
    }
}

@MainActor
private final class RecordingPlayer: ObservableObject {
    @Published private(set) var playing = false
    @Published private(set) var duration: Double = 0
    @Published private(set) var position: Double = 0
    @Published private(set) var error: String?
    private var audio: AVAudioPlayer?
    private var timer: Timer?

    func open(_ url: URL) {
        close()
        error = nil
        do {
            let item = try AVAudioPlayer(contentsOf: url)
            guard item.duration.isFinite && item.duration > 0 else { throw CocoaError(.fileReadCorruptFile) }
            duration = item.duration
            audio = item
        } catch { self.error = "Не удалось открыть аудио." }
    }

    func close() {
        timer?.invalidate()
        audio?.stop()
        audio = nil
        position = 0
        duration = 0
        playing = false
    }

    func toggle() {
        guard let audio else { return }
        if playing {
            timer?.invalidate()
            audio.pause()
            playing = false
            return
        }
        if position >= duration { seek(0) }
        guard audio.play() else { error = "Не удалось начать воспроизведение."; return }
        error = nil
        playing = true
        timer = Timer.scheduledTimer(withTimeInterval: 0.18, repeats: true) { [weak self] timer in
            MainActor.assumeIsolated {
                guard let self, let audio = self.audio, audio.isPlaying else {
                    timer.invalidate()
                    self?.playing = false
                    self?.position = 0
                    return
                }
                self.position = audio.currentTime
            }
        }
    }

    func seek(_ seconds: Double) {
        position = min(duration, max(0, seconds))
        audio?.currentTime = position
    }

    func export(_ url: URL, timestamp: Date) {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.wav]
        let stamp = DateFormatter()
        stamp.dateFormat = "yyyy-MM-dd HH.mm.ss"
        panel.nameFieldStringValue = "Fari " + stamp.string(from: timestamp) + ".wav"
        panel.begin { [weak self] result in
            guard result == .OK, let target = panel.url, target.standardizedFileURL != url.standardizedFileURL else { return }
            Task { @MainActor in
                do {
                    try await Task.detached(priority: .utility) {
                        let files = FileManager.default
                        let folder = try files.url(for: .itemReplacementDirectory, in: .userDomainMask,
                                                   appropriateFor: target, create: true)
                        defer { try? files.removeItem(at: folder) }
                        let staged = folder.appendingPathComponent("audio.wav")
                        try files.copyItem(at: url, to: staged)
                        if files.fileExists(atPath: target.path) {
                            _ = try files.replaceItemAt(target, withItemAt: staged)
                        } else { try files.moveItem(at: staged, to: target) }
                    }.value
                } catch { self?.error = "Не удалось сохранить копию. " + error.localizedDescription }
            }
        }
    }

    deinit { timer?.invalidate() }
}

@MainActor
struct PendingDictationView: View {
    let entry: TranscriptEntry
    @ObservedObject var studio: StudioState
    @ObservedObject var deferred: DeferredDictations

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if deferred.activeID == entry.id {
                HStack {
                    ProgressView().controlSize(.small)
                    Text("Распознаю запись…")
                    if let progress = deferred.progress { Text(progress, format: .percent.precision(.fractionLength(0))) }
                }
            } else {
                HStack {
                    Text("Ждет расшифровки").font(.callout.weight(.medium))
                    Spacer(minLength: 4)
                    Menu("Распознать") {
                        ForEach(SpeechModel.allCases.filter { studio.installedModels.contains($0) }, id: \.self) { model in
                            Button(model.title) { deferred.retry(id: entry.id, model: model) }
                        }
                    }
                    .fixedSize().disabled(deferred.activeID != nil || studio.dictating)
                    .help("Выбрать модель и повторить распознавание")
                }
            }
            if deferred.errorID == entry.id, let error = deferred.errorMessage {
                Text(error).font(.caption).foregroundStyle(StudioColor.error).lineLimit(3).help(error)
            }
            if entry.temporaryAudio {
                Text("После расшифровки останется только текст. Чтобы оставить звук, сохрани WAV.")
                    .font(.caption).foregroundStyle(StudioColor.secondary)
            }
        }
    }
}
