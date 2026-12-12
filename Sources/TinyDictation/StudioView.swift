import AppKit
import SwiftUI
import UniformTypeIdentifiers

enum StudioPage: Int, CaseIterable {
    case files
    case history
    case settings

    var title: String {
        switch self {
        case .files: return "Файлы"
        case .history: return "История"
        case .settings: return "Настройки"
        }
    }

    var symbol: String {
        switch self {
        case .files: return "doc"
        case .history: return "clock.arrow.circlepath"
        case .settings: return "slider.horizontal.3"
        }
    }
}

enum AppPlacement: String, CaseIterable {
    case menuBar
    case dock
    case both

    var title: String {
        switch self {
        case .menuBar: return "Строка меню"
        case .dock: return "Dock"
        case .both: return "Строка меню и Dock"
        }
    }
}

@MainActor
final class StudioState: ObservableObject {
    let styleSettings = StyleSettingsState()
    let deferred = DeferredDictations()
    @Published var fileStyleOriginalIDs: Set<UUID> = []
    @Published var updates: ApplicationUpdates?
    @Published var page: StudioPage = .files
    @Published var selectedModel: SpeechModel = .tiny
    @Published var installedModels: Set<SpeechModel> = [.tiny]
    @Published var modelStorage: [ModelStorageEntry] = []
    @Published var installingModel: SpeechModel?
    @Published var removingModel: SpeechModel?
    @Published var dictating = false
    @Published var modelProgress = ""
    @Published var modelInstallError: String?
    @Published var placement: AppPlacement = .both
    @Published var microphoneID: String?
    @Published var microphones: [MicrophoneDevice] = []
    @Published var audioSource: LiveAudioSource = SourceSelectionPreferences.source()
    @Published var preferredAudioApplications = SourceSelectionPreferences.applications()
    @Published var audioApplications: [AudioApplication] = []
    @Published var audioSourceError: String?
    @Published var audioCaptureSupported = false
    @Published var audioSourceChanging = false
    @Published var systemAudioOutputName = SystemAudioOutputDevice.name()
    lazy var systemAudioOutputObservation = SystemAudioOutputObservation { [weak self] in
        self?.refreshSystemAudioOutput()
    }
    @Published var testingAudio = false
    @Published var audioTestLevel: Float = 0
    @Published var audioTestStatus: String?
    @Published var microphoneGain = 1.0
    @Published var audioTestError: String?
    @Published var permissionsReady = false
    @Published var shortcutLabel = "Правый ⌥"
    @Published var activationMode = DictationActivationMode.hold
    @Published var recordingShortcut = false
    @Published var shortcutError: String?
    @Published var hotKeyReady = false
    @Published var hotKeyPaused = false
    @Published private(set) var timecodesTarget: FileTimecodesTarget?
    @Published var timing: FileTimecodeActivity?
    var timingFileID: UUID? { timing?.target.queueID }
    @Published var timingError: [UUID: String] = [:]
    var onGenerateFileTimecodes: (FileTimecodesTarget, Bool) -> Void = { _, _ in }
    var onCancelFileTimecodes: (UUID) -> Void = { _ in }

    // Only the explicit background action detaches a running job from its sheet.
    func showTimecodes(_ next: FileTimecodesTarget?) {
        if let closing = timecodesTarget?.queueID, closing != next?.queueID,
           closing == timingFileID, timing?.phase != .stopping {
            onCancelFileTimecodes(closing)
        }
        timecodesTarget = next
    }

    func continueTimecodesInBackground() {
        guard let id = timingFileID, timecodesTarget?.queueID == id else { return }
        timecodesTarget = nil
    }

    @Published var fileText = ""
    @Published var fileProgress: Double?
    @Published var fileBusy = false
    @Published var fileQueue: [TranscriptionJob] = []
    @Published var removingFileJobs: Set<UUID> = []
    @Published var fileQueuePaused = false
    @Published var fileQueueError: String?
    @Published var selectedFileJobID: UUID?
    @Published fileprivate var dropping = false
    @Published var fileError: String?

    func preferOriginal(_ id: UUID) -> Binding<Bool> {
        Binding(get: { self.fileStyleOriginalIDs.contains(id) }, set: { original in
            if original { self.fileStyleOriginalIDs.insert(id) } else { self.fileStyleOriginalIDs.remove(id) }
        })
    }

    var onChooseFile: () -> Void = {}
    var onDropFiles: ([URL]) -> Void = { _ in }
    var onSelectQueuedFile: (UUID) -> Void = { _ in }
    var onRetryFile: (UUID) -> Void = { _ in }
    var onReplaceQueuedFile: (UUID) -> Void = { _ in }
    var onCancelQueuedFile: (UUID) -> Void = { _ in }
    var onRemoveQueuedFile: (UUID) -> Void = { _ in }
    var onRemoveQueuedFiles: (Set<UUID>) -> Void = { _ in }
    var onClearFileQueue: () -> Void = {}
    var onToggleQueuePaused: () -> Void = {}
    var onReloadFileQueue: () -> Void = {}
    var onCopyFile: (String) -> Void = { _ in }
    var onExportFile: (String, TranscriptExportFormat) -> Void = { _, _ in }
    var onExportQueue: (TranscriptExportFormat) -> Void = { _ in }
    var onExportSelectedQueue: (Set<UUID>, TranscriptExportFormat) -> Void = { _, _ in }
    var onToggleAudioTest: () -> Void = {}
    var onChangeGain: (Double) -> Void = { _ in }
    var onRefreshMicrophones: () -> Void = {}
    var onPermissions: () -> Void = {}
    var onRecordShortcut: () -> Void = {}
    var onResetShortcut: () -> Void = {}
    var onChangeActivationMode: (DictationActivationMode) -> Void = { _ in }
    var onTogglePause: () -> Void = {}
    var onChooseModel: (SpeechModel) -> Void = { _ in }
    var onRemoveModel: (SpeechModel) -> Void = { _ in }
    var onCancelModelInstall: () -> Void = {}
    var onChangePlacement: (AppPlacement) -> Void = { _ in }
    var onChangeMicrophone: (String?) -> Void = { _ in }
    var onChangeAudioSource: (LiveAudioSource) -> Void = { _ in }
    var onSelectAudioMicrophone: (String?) -> Void = { _ in }
    var onRefreshAudioApplications: () -> Void = {}
}

fileprivate struct TabDrag {
    let id: UUID
    let pose: TabPose
    let destination: StudioPage?
}

fileprivate struct TabPose {
    var x: CGFloat
    var y: CGFloat = 0
    var scaleX: CGFloat = 1
    var scaleY: CGFloat = 1
}

enum StudioColor {
    static let base = adaptive(dark: (0.094, 0.102, 0.106), light: (0.965, 0.964, 0.953))
    static let surface = adaptive(dark: (0.144, 0.154, 0.160), light: (0.999, 0.997, 0.987))
    static let ink = adaptive(dark: (0.954, 0.957, 0.948), light: (0.106, 0.122, 0.116))
    static let secondary = adaptive(dark: (0.698, 0.713, 0.704), light: (0.31, 0.35, 0.332))
    static let accent = adaptive(dark: (0.64, 0.89, 0.82), light: (0.035, 0.385, 0.335))
    static let onAccent = adaptive(dark: (0.06, 0.15, 0.14), light: (1, 1, 1))
    static let error = adaptive(dark: (1, 0.64, 0.62), light: (0.58, 0.17, 0.15))
    static let line = ink.opacity(0.13)

    private typealias RGB = (red: CGFloat, green: CGFloat, blue: CGFloat)

    private static func adaptive(dark: RGB, light: RGB) -> Color {
        Color(nsColor: NSColor(name: nil) { appearance in
            let rgb = appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
            return NSColor(srgbRed: rgb.red, green: rgb.green, blue: rgb.blue, alpha: 1)
        })
    }
}

@MainActor
struct StudioView: View {
    @ObservedObject var state: StudioState
    @AppStorage("fari.dictationStorage") private var storage: DictationStorage = .untilTranscribed
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.dynamicTypeSize) private var textSize

    var body: some View {
        VStack(spacing: 0) {
            header
            if let activity = state.timing {
                TimecodeStatusBar(studio: state, activity: activity, showDetails: true)
                    .frame(maxWidth: 850)
                    .padding(.horizontal, 26)
                    .padding(.top, 8)
            }
            GeometryReader { viewport in
                switch state.page {
                case .files:
                    studioContent {
                        StudioFilesView(state: state, dropping: state.dropping, accent: StudioColor.accent)
                    }
                    .frame(maxHeight: .infinity, alignment: .top)
                case .history:
                    studioContent { TranscriptHistoryView(studio: state) }
                        .frame(maxHeight: .infinity, alignment: .top)
                case .settings:
                    settingsPage(in: viewport.size)
                }
            }
        }
        .background { StudioColor.base.ignoresSafeArea() }
        .foregroundStyle(StudioColor.ink)
        .tint(StudioColor.accent)
        .modifier(StyleSettingsSheet(settings: state.styleSettings))
        .sheet(item: Binding(get: { state.timecodesTarget }, set: { state.showTimecodes($0) })) { target in
            FileTimecodesView(studio: state, target: target)
        }
        .onDrop(
            of: [UTType.fileURL.identifier],
            isTargeted: Binding(get: { state.dropping }, set: { state.dropping = $0 }),
            perform: acceptDrop
        )
    }

    private func studioContent<Content: View>(@ViewBuilder content: () -> Content) -> some View {
        content()
            .frame(maxWidth: 850, alignment: .leading)
            .padding(.horizontal, 26)
            .padding(.top, 12)
            .padding(.bottom, 24)
            .frame(maxWidth: .infinity)
    }

    private var header: some View {
        GeometryReader { available in
            let inset: CGFloat = available.size.width < 760 ? 16 : 26
            let spacing: CGFloat = 8
            let side = max(0, (available.size.width - StudioTabSelector.trackWidth) / 2 - inset - spacing)
            HStack(spacing: spacing) {
                AudioSourcePicker(state: state, compact: true)
                    .padding(.bottom, StudioTabSelector.menuBottomPadding)
                    .frame(width: side, alignment: .leading)
                    .accessibilityIdentifier("fari.header.source")
                StudioTabSelector(selection: $state.page)
                modelPicker(inHeader: true)
                    .padding(.bottom, StudioTabSelector.menuBottomPadding)
                    .frame(width: side, alignment: .trailing)
                    .accessibilityIdentifier("fari.header.model")
            }
            .padding(.horizontal, inset)
        }
        .frame(maxWidth: 902)
        .frame(height: StudioTabSelector.height)
    }

    private func settingsPage(in size: CGSize) -> some View {
        let compact = size.width < 760 || size.height < 510
        let sideBySide = size.width >= 680 && !textSize.isAccessibilitySize
        let columns = sideBySide
            ? AnyLayout(HStackLayout(alignment: .top, spacing: 16))
            : AnyLayout(VStackLayout(alignment: .leading, spacing: 14))
        return ScrollView {
            VStack(alignment: .leading, spacing: compact ? 9 : 13) {
                Text("Настройки")
                    .font(.system(size: 28, weight: .semibold)).tracking(-0.65)
                    .accessibilityAddTraits(.isHeader)
                columns {
                    VStack(spacing: compact ? 10 : 14) {
                        dictationSettings(compact: compact)
                        historySettings(compact: compact)
                    }
                    .frame(maxWidth: .infinity, alignment: .topLeading)
                    VStack(spacing: compact ? 10 : 14) {
                        audioSettings(compact: compact)
                        applicationSettings(compact: compact)
                    }
                    .frame(maxWidth: .infinity, alignment: .topLeading)
                }
            }
            .frame(maxWidth: 850, alignment: .leading)
            .padding(.horizontal, size.width < 760 ? 16 : 26)
            .padding(.top, compact ? 6 : 12)
            .padding(.bottom, compact ? 8 : 10)
            .frame(maxWidth: .infinity)
        }
        .scrollBounceBehavior(.basedOnSize)
    }

    private func dictationSettings(compact: Bool) -> some View {
        settingsCard("Диктовка", symbol: "keyboard", compact: compact) {
            Toggle(isOn: Binding(get: { !state.hotKeyPaused }, set: { enabled in
                if enabled == state.hotKeyPaused { state.onTogglePause() }
            })) {
                Text("Диктовка по горячей клавише").font(.system(size: 13))
            }
            .toggleStyle(DictationGlassToggleStyle())
            VStack(alignment: .leading, spacing: 8) {
                settingRow("Горячая клавиша") {
                    Button(action: state.onRecordShortcut) {
                        Text(state.recordingShortcut ? "Нажмите…" : state.shortcutLabel)
                    }
                    .dictationButton()
                    Button(action: state.onResetShortcut) {
                        Image(systemName: "arrow.counterclockwise")
                    }
                    .dictationButton()
                    .help("Вернуть правый ⌥")
                    .accessibilityLabel("Вернуть стандартное сочетание клавиш")
                }
                settingRow("Режим") {
                    ActivationModeControl(mode: state.activationMode, choose: state.onChangeActivationMode)
                        .disabled(state.recordingShortcut)
                }
                if let error = state.shortcutError {
                    warning(error)
                } else if state.recordingShortcut {
                    Text("Esc отменяет запись сочетания.")
                        .font(.system(size: 12))
                        .foregroundStyle(StudioColor.secondary)
                }
            }
            StudioRule()
            StyleSettingsLink(settings: state.styleSettings)
            recognitionModelSettings
            if !state.permissionsReady {
                Button(action: state.onPermissions) {
                    Label("Включить диктовку…", systemImage: "mic.badge.plus")
                }
                .dictationButton()
            }
        }
    }

    private func historySettings(compact: Bool) -> some View {
        VStack(alignment: .leading, spacing: compact ? 6 : 9) {
            HStack(spacing: 5) {
                sectionHeader("Аудиозаписи", symbol: "clock.arrow.circlepath")
                Spacer(minLength: 0)
                studioMenu("Хранение аудио диктовок", value: storage.title) {
                    Picker("Хранение аудио", selection: $storage) {
                        ForEach(DictationStorage.allCases) { mode in
                            Text(mode.title).tag(mode)
                        }
                    }
                    .pickerStyle(.inline)
                }
                .fixedSize()
                .disabled(state.dictating)
                .accessibilityIdentifier("fari.settings.dictationStorage")
                .help(state.dictating ? "Дождись завершения диктовки" : "Применяется к новым диктовкам")
            }
            Text(storage.detail)
                .font(.system(size: 12))
                .foregroundStyle(StudioColor.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Text("Esc сохраняет текст без вставки.")
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(StudioColor.ink)
                .fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(compact ? 12 : 18)
        .studioSurface()
    }

    private func audioSettings(compact: Bool) -> some View {
        settingsCard("Источник звука", symbol: "waveform", compact: compact) {
            HStack(spacing: 7) {
                AudioSourcePicker(state: state)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Button {
                    state.onRefreshMicrophones()
                    state.onRefreshAudioApplications()
                    state.refreshSystemAudioOutput()
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .dictationButton()
                .help("Обновить источники звука")
                .accessibilityLabel("Обновить источники звука")
            }
            if case .microphone = state.audioSource {
                MicrophoneGainControl(gain: state.microphoneGain, onChange: state.onChangeGain)
            } else if case .system = state.audioSource {
                VStack(alignment: .leading, spacing: 4) {
                    Text(SystemAudioOutputDevice.playbackDescription)
                    if let name = state.systemAudioOutputName { Text("Вывод macOS · " + name) }
                }
                .font(.callout)
                .foregroundStyle(StudioColor.secondary)
                .fixedSize(horizontal: false, vertical: true)
            } else if case .applications(let ids) = state.audioSource {
                AudioApplicationSourceList(state: state)
                if ids.count == 1, let id = ids.first {
                    Text(id)
                        .font(.caption.monospaced())
                        .foregroundStyle(StudioColor.secondary)
                        .textSelection(.enabled)
                        .accessibilityLabel("Идентификатор приложения " + id)
                }
            }
            HStack(spacing: 10) {
                inputMeter
                Button(action: state.onToggleAudioTest) {
                    Label(state.testingAudio ? "Остановить" : "Проверить звук",
                          systemImage: state.testingAudio ? "stop.fill" : "waveform")
                }
                .dictationButton()
                .fixedSize()
                .disabled(!state.testingAudio && (state.audioSourceChanging || state.dictating))
                .accessibilityLabel(state.testingAudio ? "Остановить проверку звука" : "Проверить звук")
            }
            if let status = state.audioTestStatus {
                Text(status)
                    .font(.callout)
                    .foregroundStyle(StudioColor.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let status = state.audioSelectionStatus { warning(status) }
            if let error = state.audioTestError, error != state.audioSelectionStatus { warning(error) }
        }
    }

    private func applicationSettings(compact: Bool) -> some View {
        settingsCard("Приложение", symbol: "macwindow", compact: compact) {
            settingRow("Значок") { placementPicker }
            LaunchAtLoginControls()
            if let updates = state.updates {
                StudioRule()
                UpdatePreferencesRow(updates: updates)
            }
        }
    }

    private func settingsCard<Content: View>(_ title: String, symbol: String, compact: Bool,
                                             @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: compact ? 8 : 12) {
            sectionHeader(title, symbol: symbol)
            content()
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(compact ? 11 : 18)
        .studioSurface()
    }

    private var recognitionModelSettings: some View {
        VStack(alignment: .leading, spacing: 7) {
            settingRow("Модель") { modelPicker(inHeader: false) }
            if let installing = state.installingModel {
                HStack(alignment: .top, spacing: 8) {
                    ProgressView()
                        .controlSize(.small)
                        .padding(.top, 1)
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Загрузка \(installing.title)")
                            .font(.system(size: 12, weight: .medium))
                        if !state.modelProgress.isEmpty {
                            Text(state.modelProgress)
                                .font(.system(size: 12))
                                .foregroundStyle(StudioColor.secondary)
                        }
                    }
                    .fixedSize(horizontal: false, vertical: true)
                    Spacer(minLength: 0)
                    Button("Отменить", action: state.onCancelModelInstall)
                        .dictationButton()
                }
                .accessibilityElement(children: .contain)
                .accessibilityLabel("Загрузка модели")
            } else if let error = state.modelInstallError {
                warning(error)
            }
            DisclosureGroup {
                ModelStorageView(entries: state.modelStorage, installed: state.installedModels,
                                 selected: state.selectedModel, removing: state.removingModel,
                                 canRemove: state.installingModel == nil && state.removingModel == nil &&
                                     !state.dictating && !state.fileBusy, onRemove: state.onRemoveModel)
                    .padding(.top, 7)
            } label: {
                Text("Модели на этом Mac")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(StudioColor.secondary)
            }
        }
    }

    private func modelPicker(inHeader: Bool) -> some View {
        let model = state.selectedModel
        let title = inHeader && model == .gigaMultilingual ? "GigaAM Multi v2" : model.title
        return studioMenu("Модель распознавания", value: title) {
            ForEach(SpeechModel.allCases, id: \.self) { model in
                Button {
                    if inHeader && !state.installedModels.contains(model) {
                        state.page = .settings
                    }
                    state.onChooseModel(model)
                } label: {
                    if state.selectedModel == model {
                        Label(modelMenuTitle(model), systemImage: "checkmark")
                    } else {
                        Text(modelMenuTitle(model))
                    }
                }
                .disabled(state.installingModel == model ||
                          (state.installingModel != nil && !state.installedModels.contains(model)))
            }
            if state.installedModels == [.tiny] {
                Divider()
                Text("При первой установке GigaAM скачивается среда выполнения.")
            }
        }
        .disabled(state.dictating || state.removingModel != nil)
        .accessibilityValue(model.title)
        .help(state.dictating ? "Модель можно сменить после диктовки" : "Выбрать модель для следующей диктовки и новых файлов")
    }

    private func modelSize(_ model: SpeechModel) -> String? {
        switch model {
        case .tiny: return nil
        case .gigaV4: return "0,49 ГБ"
        case .gigaMultilingual: return "1,58 ГБ"
        }
    }

    private func modelMenuTitle(_ model: SpeechModel) -> String {
        let detail = modelSize(model) ?? "в комплекте"
        if state.installingModel == model {
            return "\(model.title) · \(detail) · Скачивается"
        }
        if state.installedModels.contains(model) {
            let suffix = model != state.selectedModel && model != .tiny ? " · Загружена" : ""
            return "\(model.title) · \(detail)\(suffix)"
        }
        return "Скачать \(model.title) · \(detail)"
    }

    private var placementPicker: some View {
        studioMenu("Значок приложения", value: state.placement.title) {
            Picker("Значок приложения", selection: Binding(get: { state.placement }, set: { state.onChangePlacement($0) })) {
                ForEach(AppPlacement.allCases, id: \.self) { placement in
                    Text(placement.title).tag(placement)
                }
            }
            .pickerStyle(.inline)
        }
    }

    private func studioMenu<Content: View>(_ title: String, value: String,
                                          @ViewBuilder content: () -> Content) -> some View {
        Menu(content: content) {
            Text(value)
                .font(.system(size: 12, weight: .medium))
                .lineLimit(1)
                .truncationMode(.tail)
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.visible)
        .tint(StudioColor.ink)
        .padding(.horizontal, 9)
        .frame(height: 30)
        .modifier(StudioControlGlass(selected: false))
        .accessibilityLabel(title)
        .accessibilityValue(value)
    }

    private var inputMeter: some View {
        let level = state.testingAudio && state.audioTestLevel.isFinite ? min(1, max(0, state.audioTestLevel)) : 0
        return HStack(spacing: 3) {
            ForEach(0..<24, id: \.self) { index in
                Capsule().fill(Float(index + 1) / 24 <= level ? StudioColor.accent : StudioColor.line)
                    .frame(maxWidth: .infinity)
                    .frame(height: 12)
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.11), value: level)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Уровень звука")
        .accessibilityValue(state.audioTestStatus
            ?? (state.testingAudio ? "\(Int(level * 100)) процентов" : "Проверка выключена"))
    }

    private func sectionHeader(_ title: String, symbol: String) -> some View {
        Label {
            Text(title)
                .font(.system(size: 16, weight: .semibold))
                .foregroundStyle(StudioColor.ink)
        } icon: {
            Image(systemName: symbol)
                .font(.system(size: 14, weight: .medium))
                .foregroundStyle(StudioColor.accent)
                .frame(width: 19)
        }
        .accessibilityAddTraits(.isHeader)
    }

    private func settingRow<Control: View>(_ label: String, @ViewBuilder control: () -> Control) -> some View {
        HStack(spacing: 9) {
            Text(label)
                .font(.system(size: 13))
                .foregroundStyle(StudioColor.secondary)
                .fixedSize()
            Spacer(minLength: 3)
            control()
        }
    }

    private func warning(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 12))
            .foregroundStyle(StudioColor.error)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func acceptDrop(_ providers: [NSItemProvider]) -> Bool {
        let files = MediaFileImport.fileProviders(in: providers)
        guard !files.isEmpty else { return false }
        Task { @MainActor in
            let urls = await MediaFileImport.urls(from: files)
            state.page = .files
            if !urls.isEmpty { state.onDropFiles(urls) }
            else { state.fileQueueError = "Не удалось открыть перетаскиваемые файлы." }
        }
        return true
    }
}

private struct StudioRule: View {
    @Environment(\.displayScale) private var scale

    var body: some View {
        Rectangle().fill(StudioColor.line).frame(height: 1 / scale).accessibilityHidden(true)
    }
}

extension View {
    func studioSurface() -> some View {
        background(StudioColor.surface, in: RoundedRectangle(cornerRadius: 18, style: .continuous))
    }
}

// Drag state lives in the selector so a pointer move never redraws file or history content.
@MainActor
private final class StudioTabPointer: ObservableObject {
    @Published var hoveredTab: StudioPage?
    @Published var tabDrag: TabDrag?
    var tabDragCancelled = false
}

@MainActor
private struct StudioTabSelector: View {
    @Binding var selection: StudioPage
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @StateObject private var pointer = StudioTabPointer()
    @GestureState private var trackingTab = false
    @FocusState private var focusedTab: StudioPage?

    private static let tabWidth: CGFloat = 112
    private static let tabHeight: CGFloat = 34
    private static let topPadding: CGFloat = 5
    private static let bottomPadding: CGFloat = 8
    static var menuBottomPadding: CGFloat { bottomPadding - topPadding }
    static var trackWidth: CGFloat { tabWidth * CGFloat(StudioPage.allCases.count) + 8 }
    static var height: CGFloat { tabHeight + 8 + topPadding + bottomPadding }
    private var tabWidth: CGFloat { Self.tabWidth }
    private var tabHeight: CGFloat { Self.tabHeight }

    var body: some View {
        HStack(spacing: 0) {
            ForEach(StudioPage.allCases, id: \.self) { page in
                Button(action: { selectPage(page) }) {
                    HStack(spacing: 6) {
                        Image(systemName: page.symbol).accessibilityHidden(true)
                        Text(page.title)
                    }
                    .font(.system(size: 12, weight: displayedPage == page ? .semibold : .medium))
                    .foregroundStyle(displayedPage == page || pointer.hoveredTab == page
                                     ? StudioColor.ink : StudioColor.secondary)
                    .offset(y: tabLabelOffset(for: page))
                    .frame(width: tabWidth, height: tabHeight)
                    .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(page.title)
                .accessibilityAddTraits(selection == page ? .isSelected : [])
                .focused($focusedTab, equals: page)
                .onHover { hovered in
                    if hovered {
                        pointer.hoveredTab = page
                    } else if pointer.hoveredTab == page {
                        pointer.hoveredTab = nil
                    }
                }
                .onMoveCommand { direction in
                    switch direction {
                    case .left: moveTab(from: page, by: -1)
                    case .right: moveTab(from: page, by: 1)
                    default: break
                    }
                }
            }
        }
        .background(alignment: .leading) {
            let pose = pointer.tabDrag?.pose ?? TabPose(x: offset(for: selection))
            Color.clear
                .frame(width: tabWidth, height: tabHeight)
                .modifier(StudioControlGlass(selected: true))
                .scaleEffect(x: pose.scaleX, y: pose.scaleY)
                .offset(x: pose.x, y: pose.y)
                .allowsHitTesting(false)
                .accessibilityHidden(true)
        }
        .contentShape(Capsule())
        .highPriorityGesture(tabDragGesture)
        .onChange(of: trackingTab) { _, tracking in
            guard !tracking else { return }
            pointer.tabDragCancelled = false
            guard let dragID = pointer.tabDrag?.id else { return }
            // GestureState can reset before onEnded, or without it if macOS cancels tracking.
            DispatchQueue.main.async {
                if pointer.tabDrag?.id == dragID { settleTab() }
            }
        }
        .coordinateSpace(name: "fari.topTabs")
        .onExitCommand {
            if trackingTab {
                pointer.tabDragCancelled = true
                settleTab()
            }
        }
        .padding(4)
        .background(StudioColor.ink.opacity(0.055), in: Capsule())
        .padding(.top, Self.topPadding)
        .padding(.bottom, Self.bottomPadding)
    }

    private var tabSpring: Animation? {
        reduceMotion ? nil : .spring(response: 0.21, dampingFraction: 1)
    }

    private var tabTrack: ClosedRange<CGFloat> {
        0...(CGFloat(StudioPage.allCases.count - 1) * tabWidth)
    }

    private var displayedPage: StudioPage {
        pointer.tabDrag?.destination ?? selection
    }

    private func tabLabelOffset(for page: StudioPage) -> CGFloat {
        guard let pose = pointer.tabDrag?.pose, displayedPage == page else { return 0 }
        let proximity = max(0, 1 - abs(pose.x - offset(for: page)) / tabWidth)
        return pose.y * 0.48 * proximity
    }

    private var tabDragGesture: some Gesture {
        DragGesture(minimumDistance: 3, coordinateSpace: .named("fari.topTabs"))
            .updating($trackingTab) { _, tracking, _ in tracking = true }
            .onChanged { value in
                guard !pointer.tabDragCancelled else { return }
                if pointer.tabDrag == nil { focusedTab = tab(at: value.startLocation.x) }
                let drag = TabDrag(
                    id: pointer.tabDrag?.id ?? UUID(),
                    pose: tabPose(for: value),
                    destination: tabDestination(for: value)
                )
                withTransaction(Transaction(animation: nil)) { pointer.tabDrag = drag }
            }
            .onEnded { value in
                guard pointer.tabDrag != nil, !pointer.tabDragCancelled else { return }
                settleTab(on: tabDestination(for: value))
            }
    }

    private func tabDestination(for value: DragGesture.Value) -> StudioPage? {
        guard (-52...tabHeight + 52).contains(value.location.y),
              (-47...tabTrack.upperBound + tabWidth + 47).contains(value.location.x) else { return nil }
        return tab(at: tabTravel(for: value) + tabWidth / 2)
    }

    private func tabTravel(for value: DragGesture.Value) -> CGFloat {
        offset(for: tab(at: value.startLocation.x)) + value.translation.width
    }

    private func tabPose(for value: DragGesture.Value) -> TabPose {
        let travelX = tabTravel(for: value)
        if reduceMotion { return TabPose(x: min(tabTrack.upperBound, max(0, travelX))) }

        let edge = min(tabTrack.upperBound, max(0, travelX))
        let x = edge + 3.8 * tanh((travelX - edge) / 3.8)
        let verticalPull = tanh(value.translation.height / 15)
        let horizontalPull = tanh(abs(value.translation.width) / 50)
        return TabPose(x: x, y: 2.8 * verticalPull,
                       scaleX: 1 + 0.022 * horizontalPull - 0.010 * abs(verticalPull),
                       scaleY: 1 + 0.046 * abs(verticalPull) - 0.018 * horizontalPull)
    }

    private func offset(for page: StudioPage) -> CGFloat {
        CGFloat(page.rawValue) * tabWidth
    }

    private func tab(at position: CGFloat) -> StudioPage {
        let index = Int(max(0, min(tabTrack.upperBound, position)) / tabWidth)
        return StudioPage.allCases[index]
    }

    private func moveTab(from page: StudioPage, by step: Int) {
        guard let destination = StudioPage(rawValue: page.rawValue + step) else { return }
        selectPage(destination)
        focusedTab = destination
    }

    private func selectPage(_ page: StudioPage) {
        if trackingTab { pointer.tabDragCancelled = true }
        settleTab(on: page)
    }

    private func settleTab(on page: StudioPage? = nil) {
        withAnimation(tabSpring) {
            if let page { selection = page }
            pointer.tabDrag = nil
        }
    }

}

struct StudioControlGlass: ViewModifier {
    let selected: Bool
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.isEnabled) private var isEnabled

    func body(content: Content) -> some View {
        material(content)
            .glassRim(prominent: selected)
            .opacity(isEnabled ? 1 : 0.55)
    }

    @ViewBuilder
    private func material(_ content: Content) -> some View {
        if reduceTransparency {
            content.background(selected ? StudioColor.accent.opacity(0.22) : StudioColor.ink.opacity(0.07), in: Capsule())
        } else if #available(macOS 26, *) {
            content
                .background(selected ? StudioColor.accent.opacity(scheme == .dark ? 0.14 : 0.10) : .clear, in: Capsule())
                .glassEffect(.regular.interactive(!selected), in: Capsule())
        } else {
            content.background(selected ? StudioColor.accent.opacity(0.17) : .clear, in: Capsule())
                .background(.regularMaterial, in: Capsule())
        }
    }
}


private struct ActivationModeControl: View {
    let mode: DictationActivationMode
    let choose: (DictationActivationMode) -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.layoutDirection) private var layoutDirection
    @Environment(\.isEnabled) private var enabled
    @GestureState private var dragX: CGFloat?
    @FocusState private var focus: DictationActivationMode?
    private let width: CGFloat = 88
    private let height: CGFloat = 28

    private var restingX: CGFloat {
        (mode == .hold) == (layoutDirection == .leftToRight) ? 0 : width
    }

    private func selection(at x: CGFloat) -> DictationActivationMode {
        (x < width) == (layoutDirection == .leftToRight) ? .hold : .toggle
    }

    var body: some View {
        let offset = dragX.map { min(width, max(0, $0)) } ?? restingX
        HStack(spacing: 0) {
            ForEach(DictationActivationMode.allCases, id: \.self) { item in
                Button {
                    if mode != item { choose(item) }
                } label: {
                    Text(item.title)
                        .font(.system(size: 12, weight: mode == item ? .semibold : .medium))
                        .foregroundStyle(mode == item ? StudioColor.ink : StudioColor.secondary)
                        .frame(width: width, height: height)
                        .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .focused($focus, equals: item)
                .accessibilityAddTraits(mode == item ? .isSelected : [])
                .onMoveCommand { command in
                    guard command == .left || command == .right else { return }
                    let next = selection(at: command == .left ? 0 : 2 * width)
                    if mode != next { choose(next) }
                    focus = next
                }
            }
        }
        .background {
            GeometryReader { _ in
                Color.clear
                    .frame(width: width, height: height)
                    .modifier(StudioControlGlass(selected: true))
                    .position(x: width / 2 + offset, y: height / 2)
                    .animation(reduceMotion || dragX != nil ? nil : .easeOut(duration: 0.18), value: offset)
                    .allowsHitTesting(false)
                    .accessibilityHidden(true)
            }
        }
        .contentShape(Capsule())
        .highPriorityGesture(DragGesture(minimumDistance: 4, coordinateSpace: .local)
            .updating($dragX) { item, point, transaction in
                transaction.animation = nil
                point = (item.startLocation.x < width ? 0 : width) + item.translation.width
            }
            .onEnded { item in
                guard enabled, (-18...height + 18).contains(item.location.y),
                      (-18...2 * width + 18).contains(item.location.x) else { return }
                let next = selection(at: item.location.x)
                if next != mode { choose(next) }
            }, including: enabled ? .all : .none)
        .padding(3)
        .background(StudioColor.ink.opacity(0.055), in: Capsule())
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Активация диктовки")
        .help("Удерживай клавишу во время диктовки или нажми один раз для записи и еще раз для вставки. Esc отменяет вставку и оставляет распознанный текст в истории.")
    }
}
