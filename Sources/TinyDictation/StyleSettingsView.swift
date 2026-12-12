import AppKit
import SwiftUI

@MainActor
final class StyleSettingsState: ObservableObject {
    @Published private(set) var profile = StylePreferences.current
    @Published private(set) var installed = StyleRuntime.isInstalled
    @Published private(set) var downloadProgress: Double?
    @Published private(set) var cancelling = false
    @Published private(set) var removing = false
    @Published private(set) var error: String?
    @Published var presented = false
    @Published var confirmRemoval = false
    @Published var draftStyle: TranscriptStyle = .original
    @Published var draftRules = ""

    private var download: Task<Void, Never>?
    private var downloadID: UUID?

    func open() {
        profile = StylePreferences.current
        installed = StyleRuntime.isInstalled
        draftStyle = profile.style
        draftRules = profile.rules
        presented = true
    }

    func editRules(_ text: String) {
        guard text != draftRules else { return }
        draftRules = text
        if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { draftStyle = .personal }
    }

    func save() {
        let edited = StyleProfile(style: draftStyle, rules: draftRules)
        StylePreferences.save(edited)
        profile = edited
        presented = false
    }

    func install() {
        guard download == nil, !removing else { return }
        installed = StyleRuntime.isInstalled
        guard !installed else { return }
        let id = UUID()
        error = nil
        downloadID = id
        downloadProgress = 0
        let receive: @Sendable (Double) -> Void = { [weak self] fraction in
            guard let owner = self, fraction.isFinite else { return }
            Task { @MainActor in
                guard owner.downloadID == id else { return }
                owner.downloadProgress = min(1, max(0, fraction))
            }
        }
        download = Task { [weak self] in
            do {
                try await StyleRuntime.install(progress: receive)
            } catch {
                if !Task.isCancelled { self?.error = error.localizedDescription }
            }
            guard let self, self.downloadID == id else { return }
            self.downloadID = nil
            self.download = nil
            self.downloadProgress = nil
            self.cancelling = false
            self.installed = StyleRuntime.isInstalled
        }
    }

    func cancelDownload() {
        guard let download else { return }
        cancelling = true
        download.cancel()
    }

    func remove() {
        guard download == nil, !removing else { return }
        removing = true
        error = nil
        Task {
            do {
                try await StyleRuntime.remove()
            } catch { self.error = error.localizedDescription }
            installed = StyleRuntime.isInstalled
            removing = false
        }
    }
}

@MainActor
struct StyleSettingsLink: View {
    @ObservedObject var settings: StyleSettingsState

    var body: some View {
        HStack(spacing: 8) {
            Text("Стиль текста").font(.system(size: 13)).foregroundStyle(.secondary)
            Spacer(minLength: 3)
            Button(action: settings.open) {
                HStack(spacing: 6) {
                    Text(settings.profile.style.title).lineLimit(1)
                    Image(systemName: "chevron.right").imageScale(.small).accessibilityHidden(true)
                }
            }
            .dictationButton()
            .accessibilityLabel("Настроить стиль текста")
            .accessibilityValue(settings.profile.style.title)
            .accessibilityIdentifier("fari.settings.style")
        }
    }
}

@MainActor
struct StyleSettingsSheet: ViewModifier {
    @ObservedObject var settings: StyleSettingsState

    func body(content: Content) -> some View {
        content.sheet(isPresented: $settings.presented) { StyleSettingsView(settings: settings) }
    }
}

@MainActor
private final class StylePreview: ObservableObject {
    let example = "привет можешь отправить мне отчет до завтра"
    @Published var id: UUID?
    @Published var result: String?
    var running: Bool { id != nil && result == nil }

    func reset() {
        id = nil
        result = nil
    }

    func start() {
        result = nil
        id = UUID()
    }

    func run(profile: StyleProfile) async {
        guard let token = id else { return }
        do {
            let edit = try await TranscriptStyling.edit(example, profile: profile, progress: { _ in })
            guard id == token, !Task.isCancelled else { return }
            result = edit.feedback ?? edit.text
        } catch {
            if id == token && !Task.isCancelled { result = error.localizedDescription }
        }
    }
}

@MainActor
private struct StyleSettingsView: View {
    @ObservedObject var settings: StyleSettingsState
    @StateObject private var sample = StylePreview()

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Стиль текста").font(.title2.weight(.semibold)).accessibilityAddTraits(.isHeader)
            VStack(alignment: .leading, spacing: 7) {
                Text("При вставке диктовки").font(.headline)
                Picker("Стиль диктовки", selection: $settings.draftStyle) {
                    ForEach(TranscriptStyle.allCases) { style in Text(style.title).tag(style) }
                }
                .pickerStyle(.segmented).labelsHidden().controlSize(.regular)
                .accessibilityIdentifier("fari.style.liveMode")
                Text(explanation).font(.callout).foregroundStyle(.secondary)
            }
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Text("Личные правила").font(.headline)
                    Spacer()
                    if settings.draftStyle != .personal && hasRules {
                        Button("Применять мои правила") { settings.draftStyle = .personal }
                            .buttonStyle(.link).tint(StudioColor.accent)
                            .accessibilityIdentifier("fari.style.enableRules")
                    }
                }
                TextEditor(text: Binding(get: { settings.draftRules }, set: { settings.editRules($0) }))
                    .font(.body).scrollContentBackground(.hidden).padding(5)
                    .background(.secondary.opacity(0.06), in: RoundedRectangle(cornerRadius: 9))
                    .overlay { RoundedRectangle(cornerRadius: 9).strokeBorder(.secondary.opacity(0.22)) }
                    .frame(height: 76)
                    .accessibilityLabel("Личные правила редактора")
                    .accessibilityIdentifier("fari.style.rules")
                if rulesTooLong {
                    Text("Правила занимают \(settings.draftRules.utf8.count) байт. Максимум \(TranscriptStyling.maximumRuleBytes).")
                        .font(.caption).foregroundStyle(Color(nsColor: .systemRed))
                } else if settings.draftStyle != .personal && hasRules {
                    Text("Правила сохранятся, но в этом режиме не применяются.")
                        .font(.caption).foregroundStyle(.secondary)
                } else {
                    Text(hasRules ? "Для отключения выбери «Исходный текст». Правила сохранятся."
                                  : "Например, «Пиши короткими абзацами, обращайся на вы».")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            if settings.draftStyle != .original && settings.installed { preview }
            Divider()
            model
            HStack {
                Spacer()
                Button("Отмена") { settings.presented = false }
                    .dictationButton().keyboardShortcut(.cancelAction)
                Button("Сохранить", action: settings.save)
                    .dictationButton(prominent: true).keyboardShortcut(.defaultAction)
                    .disabled(settings.removing || (settings.draftStyle == .personal && rulesTooLong))
            }
        }
        .padding(22)
        .frame(width: 475, alignment: .leading)
        .onChange(of: settings.draftStyle) { sample.reset() }
        .onChange(of: settings.draftRules) { sample.reset() }
        .onChange(of: settings.installed) { sample.reset() }
        .alert("Удалить модель редактора?", isPresented: $settings.confirmRemoval) {
            Button("Удалить", role: .destructive, action: settings.remove)
            Button("Отмена", role: .cancel) {}
        } message: {
            Text("Сохраненные тексты и правила останутся на Mac. Для новой обработки модель можно скачать снова.")
        }
    }

    private var rulesTooLong: Bool { settings.draftRules.utf8.count > TranscriptStyling.maximumRuleBytes }
    private var hasRules: Bool { !settings.draftRules.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }

    private var preview: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Text("Пример").font(.headline)
                Spacer()
                if sample.running {
                    ProgressView().controlSize(.small)
                    Button("Отменить", action: sample.reset).dictationButton()
                } else {
                    Button("Проверить стиль", action: sample.start)
                        .dictationButton()
                        .disabled(settings.removing || (settings.draftStyle == .personal && rulesTooLong))
                        .accessibilityIdentifier("fari.style.test")
                }
            }
            Text(sample.example).font(.callout).foregroundStyle(.secondary)
            if let result = sample.result {
                Text(verbatim: result).font(.body).textSelection(.enabled).lineLimit(4)
                    .fixedSize(horizontal: false, vertical: true)
                    .accessibilityIdentifier("fari.style.result")
            }
        }
        .task(id: sample.id) {
            await sample.run(profile: StyleProfile(style: settings.draftStyle, rules: settings.draftRules))
        }
    }

    private var explanation: String {
        switch settings.draftStyle {
        case .original: return "Вставлять текст сразу после распознавания."
        case .clean: return "Исправлять пунктуацию, убирать повторы и слова-паразиты."
        case .personal: return "Перед вставкой применять твои правила к распознанному тексту."
        }
    }

    private var modelDetail: String {
        if settings.installed { return "Установлена · работает офлайн" }
        if settings.downloadProgress != nil { return settings.cancelling ? "Останавливаем загрузку…" : "Скачивается на этот Mac…" }
        if !StyleRuntime.isSupported { return "Недоступна на этом Mac" }
        if let size = StyleRuntime.downloadSize {
            return "Для скачивания · " + ByteCountFormatter.string(fromByteCount: size, countStyle: .file)
        }
        return "Локальная модель редактора"
    }

    private var model: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 9) {
                Image(systemName: "internaldrive").foregroundStyle(.secondary)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Gemma 4 E4B").font(.headline)
                    Text(modelDetail)
                        .font(.caption).foregroundStyle(.secondary)
                }
                Spacer(minLength: 3)
                if settings.downloadProgress != nil {
                    Button(settings.cancelling ? "Отмена…" : "Отменить", action: settings.cancelDownload)
                        .dictationButton().disabled(settings.cancelling)
                } else if settings.installed {
                    Button {
                        if let file = StyleRuntime.installedWeights {
                            NSWorkspace.shared.activateFileViewerSelecting([file])
                        }
                    } label: { Image(systemName: "folder") }
                    .dictationButton().disabled(settings.removing)
                    .help("Показать файл модели в Finder")
                    .accessibilityLabel("Показать файл модели в Finder")
                    Button(settings.removing ? "Удаление…" : "Удалить…") { settings.confirmRemoval = true }
                        .dictationButton().disabled(settings.removing || sample.running)
                } else {
                    Button("Скачать модель", action: settings.install).dictationButton()
                        .disabled(!StyleRuntime.isSupported)
                        .accessibilityIdentifier("fari.style.install")
                }
            }
            if let progress = settings.downloadProgress {
                HStack(spacing: 8) {
                    ProgressView(value: progress).progressViewStyle(.linear)
                    Text(progress, format: .percent.precision(.fractionLength(0))).monospacedDigit().font(.caption)
                }
                .accessibilityElement(children: .combine).accessibilityLabel("Загрузка модели редактора")
            } else if !settings.installed && settings.draftStyle != .original {
                Text("До загрузки модели Fari вставляет исходный текст.").font(.callout).foregroundStyle(.secondary)
            }
            if let error = settings.error {
                Label(error, systemImage: "exclamationmark.circle").font(.callout)
                    .foregroundStyle(Color(nsColor: .systemRed)).fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}
