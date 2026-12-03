import AppKit
import ApplicationServices
import AVFoundation
import Combine
import Foundation
import ServiceManagement
import SwiftUI

@MainActor
final class DictationApp: NSObject, NSApplicationDelegate {
    private enum Phase {
        case idle
        case recording(UUID, TextDestination?)
        case finishing(UUID, TextDestination?)
    }

    private let worker = RecognitionWorker()
    private let giga = LiveGigaRecognition()
    private let models = GigaModelManager()
    private let liveAudio = LiveAudioRouting()
    private let audioTest = LiveAudioRouting()
    private let hotKey = GlobalDictationHotKey()
    private let recorder = ShortcutRecorder()
    private let studio = StudioState()
    private lazy var shell = DesktopShell(state: studio)
    private let historyQueue = DispatchQueue(label: "fari.history", qos: .utility)
    private lazy var liveRecovery = LiveTranscriptRecovery(history: .shared, queue: historyQueue)
    private lazy var files = StudioFilesController(state: studio)
    private let previewOnly = CommandLine.arguments.contains("--preview")
    private var didLaunch = false
    private var pendingFiles: [URL] = []
    private var audioTestID: UUID?
    private var audioTestMeterTimer: Timer?
    private var audioTestConnectedAt: TimeInterval?
    private var audioTestLastSampleAt: TimeInterval?
    private var pageObserver: AnyCancellable?
    private var fileActivityObserver: AnyCancellable?
    private var deviceObservers: [NSObjectProtocol] = []
    private let insertion = TextInsertion()
    private let display = HeadsUpDisplay()
    private var phase = Phase.idle {
        didSet {
            let dictating: Bool
            if case .idle = phase { dictating = false }
            else { dictating = true }
            if studio.dictating != dictating {
                studio.dictating = dictating
                refreshMenu()
            }
            if !dictating, modelAfterDictation != nil {
                // Finish cleanup of the recognizer that owns this utterance before warming the next model.
                DispatchQueue.main.async { [weak self] in
                    guard let self, case .idle = self.phase, let model = self.modelAfterDictation else { return }
                    self.selectModel(model)
                }
            }
        }
    }
    private var modelAfterDictation: SpeechModel?
    private var modelError: String?
    private var paused = false
    private var sleeping = false
    private lazy var permissionPanel = PermissionPanel(state: permissions)
    private var pendingSettingsRetry: DispatchWorkItem?
    private let permissions = DictationPermissions()
    private var permissionTimer: Timer?
    private var lastText = ""
    private var lastCompletedID: UUID?
    private var failedHistoryID: UUID?
    private var recordingStyle = StyleProfile(style: .original, rules: "")
    private var styleTask: Task<Void, Never>?
    private var lastLevelAt: TimeInterval = 0
    private var liveInput: (buffer: LivePCMBuffer, model: SpeechModel)?
    private var sessionAudioSource: LiveAudioSource?
    private var sourceCompletionNotice: String?
    private var waitingAfterSourceLoss: String?

    func applicationDidFinishLaunching(_ notification: Notification) {
        if previewOnly {
            preview()
            return
        }
        guard let resources = Bundle.main.resourceURL else { return }
        let showStudioAtStartup = LaunchAtLogin.shouldShowStudio(
            event: NSAppleEventManager.shared().currentAppleEvent,
            status: SMAppService.mainApp.status
        )
        let defaults = UserDefaults.standard
        if let data = defaults.data(forKey: "shortcut"),
           let value = try? JSONDecoder().decode(DictationShortcut.self, from: data) {
            hotKey.shortcut = value
        }
        refreshModelStorage()
        if let stored = defaults.string(forKey: "speechModel"), let model = SpeechModel(rawValue: stored),
           studio.installedModels.contains(model) {
            studio.selectedModel = model
        }
        giga.warmupFailure = { [weak self] error in self?.studio.modelInstallError = error.localizedDescription }
        studio.shortcutLabel = hotKey.shortcut.title
        let storedMode = defaults.string(forKey: DictationActivationMode.preferenceKey) ?? ""
        hotKey.activationMode = DictationActivationMode(rawValue: storedMode) ?? .hold
        studio.activationMode = hotKey.activationMode
        studio.microphoneID = defaults.string(forKey: "microphoneID")
        studio.audioCaptureSupported = AppAudioCapture.isSupported
        let storedGain = defaults.object(forKey: "microphoneGain") as? Double ?? 1
        studio.microphoneGain = storedGain.isFinite ? min(2, max(0.25, storedGain)) : 1
        studio.placement = AppPlacement(rawValue: defaults.string(forKey: "placement") ?? "") ?? .both
        paused = defaults.bool(forKey: "hotKeyPaused")
        studio.hotKeyPaused = paused
        studio.updates = ApplicationUpdates(studio: studio)
        configureStudio()
        shell.onMenuNeeded = { [weak self] in self?.makeMenu() ?? NSMenu() }
        shell.onStatusIcon = { [weak self] in
            guard let self else { return ("waveform", "Fari") }
            let symbol = self.studio.dictating ? "waveform.circle.fill" : self.paused ? "pause.circle" : "waveform"
            let detail = self.studio.dictating ? self.studio.audioSourceTitle : self.hotKey.shortcut.title
            return (symbol, self.displayName + " · " + detail)
        }
        shell.onStudioClose = { [weak self] in
            self?.stopAudioTest()
            self?.endShortcutCapture()
        }
        shell.setPlacement(studio.placement)
        didLaunch = true
        hotKey.isDictating = { [weak self] in self?.studio.dictating == true }
        hotKey.onAction = { [weak self] action in
            guard let self else { return }
            switch action {
            case .pressed: self.begin()
            case .released: self.finish()
            case .toggled:
                switch self.phase {
                case .idle: self.begin()
                case .recording: self.finish()
                case .finishing: break
                }
            case .cancelled: self.cancel()
            case .interrupted: self.interrupt()
            }
        }
        worker.prepare(resources: resources) { [weak self] error in
            guard let self else { return }
            self.modelError = error?.localizedDescription
            self.refreshPermissions()
            self.refreshMenu()
        }
        refreshPermissions()
        refreshMenu()
        permissionTimer = Timer.scheduledTimer(withTimeInterval: 0.8, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.refreshPermissions() }
        }
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(machineWillSleep),
                                                           name: NSWorkspace.willSleepNotification, object: nil)
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(machineDidWake),
                                                           name: NSWorkspace.didWakeNotification, object: nil)
        for event in [NSWorkspace.didLaunchApplicationNotification, NSWorkspace.didTerminateApplicationNotification] {
            NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(audioApplicationsChanged(_:)),
                                                               name: event, object: nil)
        }

        liveRecovery.restoreAtLaunch()
        files.restore()
        if !pendingFiles.isEmpty {
            let urls = pendingFiles
            pendingFiles.removeAll()
            openFiles(urls)
        } else if showStudioAtStartup {
            openStudio()
        }
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if previewOnly { return .terminateNow }
        permissionTimer?.invalidate()
        stopAudioTest()
        hotKey.stop()
        interrupt()
        files.shutdown { sender.reply(toApplicationShouldTerminate: true) }
        return .terminateLater
    }

    func applicationWillTerminate(_ notification: Notification) {
        permissionTimer?.invalidate()
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        deviceObservers.forEach { NotificationCenter.default.removeObserver($0) }
        recorder.stop()
        styleTask?.cancel()
        models.cancel()
        giga.cancel()
        hotKey.stop()
        stopAudioTest()
        liveAudio.stop()
        liveInput?.buffer.cancel()
        historyQueue.sync {}
    }

    deinit { audioTestMeterTimer?.invalidate() }

    private let displayName = Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ?? "Диктовка"

    private var microphoneAllowed: Bool { AVCaptureDevice.authorizationStatus(for: .audio) == .authorized }

    private func readyForAudioSource(_ source: LiveAudioSource) -> Bool {
        switch source {
        case .microphone: return microphoneAllowed
        case .system: return studio.audioCaptureSupported
        case .applications(let ids): return studio.audioCaptureSupported && !ids.isEmpty
        }
    }

    private var canStartSelectedModel: Bool {
        studio.selectedModel == .tiny ? modelError == nil : studio.installedModels.contains(studio.selectedModel)
    }

    private func refreshPermissions() {
        let trusted = AXIsProcessTrusted()
        let micStatus = AVCaptureDevice.authorizationStatus(for: .audio)
        let denied = micStatus == .denied || micStatus == .restricted
        if permissions.microphoneDenied != denied { permissions.microphoneDenied = denied }
        let previouslyListening = hotKey.isInstalled
        let currentSource = sessionAudioSource ?? studio.audioSource
        let permissionsReady = readyForAudioSource(currentSource) && trusted
        let microphoneRequired = currentSource == .microphone
        if permissions.microphoneRequired != microphoneRequired { permissions.microphoneRequired = microphoneRequired }
        if studio.permissionsReady != permissionsReady { studio.permissionsReady = permissionsReady }
        let modelAvailable = canStartSelectedModel
        if modelAvailable && permissionsReady && !paused && !sleeping && !studio.recordingShortcut {
            hotKey.start()
        } else if hotKey.isInstalled {
            let loadingError = liveInput?.model == .tiny ? modelError : nil
            stopDictation(preservingText: !permissionsReady || !modelAvailable || sleeping)
            if let loadingError { display.showMessage(loadingError) }
            hotKey.stop()
        }
        if studio.hotKeyReady != hotKey.isInstalled { studio.hotKeyReady = hotKey.isInstalled }
        if previouslyListening != hotKey.isInstalled {
            if hotKey.isInstalled { warmSelectedModel() }
            else { giga.cancel() }
            refreshMenu()
        }
        if permissions.microphone != microphoneAllowed { permissions.microphone = microphoneAllowed }
        if permissions.accessibility != trusted { permissions.accessibility = trusted }
        if trusted && permissions.guidingAccessibility {
            pendingSettingsRetry?.cancel()
            permissions.guidingAccessibility = false
            permissionPanel.finishGuidance()
        }
        let needsInput = modelAvailable && permissionsReady && !hotKey.isInstalled && !paused && !studio.recordingShortcut
        if permissions.needsInput != needsInput { permissions.needsInput = needsInput }
    }

    private func refreshMenu() { shell.refreshMenu() }

    private func makeMenu() -> NSMenu {
        let menu = NSMenu()
        menu.addItem(action("Открыть " + displayName, #selector(openStudio)))
        menu.addItem(action("Добавить файлы…", #selector(chooseFile), key: "o"))
        menu.addItem(action("История", #selector(openHistory)))
        menu.addItem(.separator())
        menu.addItem(sourceMenu())
        menu.addItem(modelMenu())
        menu.addItem(action(paused ? "Возобновить диктовку" : "Приостановить диктовку", #selector(togglePaused)))
        if !lastText.isEmpty { menu.addItem(action("Скопировать последний текст", #selector(copyLast))) }
        menu.addItem(.separator())
        menu.addItem(action("Настройки…", #selector(openSettings), key: ","))
        if let updates = studio.updates { menu.addItem(updates.menuItem()) }
        menu.addItem(action("Завершить " + displayName, #selector(quit), key: "q"))
        return menu
    }

    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? {
        guard !previewOnly else { return nil }
        let menu = NSMenu()
        menu.addItem(action("Добавить файлы…", #selector(chooseFile)))
        menu.addItem(action("История", #selector(openHistory)))
        menu.addItem(.separator())
        menu.addItem(sourceMenu())
        menu.addItem(modelMenu())
        menu.addItem(.separator())
        menu.addItem(action("Настройки…", #selector(openSettings)))
        return menu
    }

    private func sourceMenu() -> NSMenuItem {
        let fullTitle = studio.audioSourceTitle
        let shortTitle = fullTitle.count <= 30 ? fullTitle : String(fullTitle.prefix(29)) + "…"
        let item = NSMenuItem(title: "Источник · " + shortTitle, action: nil, keyEquivalent: "")
        item.toolTip = fullTitle
        item.submenu = SourceSelectionMenu.make(state: studio)
        return item
    }

    private func modelMenu() -> NSMenuItem {
        let item = NSMenuItem(title: "Модель · " + studio.selectedModel.title, action: nil, keyEquivalent: "")
        let choices = NSMenu(title: "Модель")
        choices.autoenablesItems = false
        for model in SpeechModel.allCases {
            let installed = studio.installedModels.contains(model)
            let title = installed ? model.title : "Загрузить " + model.title + "…"
            let choice = action(title, #selector(chooseStatusModel(_:)))
            choice.representedObject = model.rawValue
            choice.state = studio.selectedModel == model ? .on : .off
            choice.isEnabled = !studio.dictating && studio.removingModel == nil && studio.installingModel == nil
            choices.addItem(choice)
        }
        item.submenu = choices
        return item
    }

    @objc private func chooseStatusModel(_ sender: NSMenuItem) {
        guard let id = sender.representedObject as? String, let model = SpeechModel(rawValue: id),
              !studio.dictating, studio.installingModel == nil, studio.removingModel == nil else { return }
        if !studio.installedModels.contains(model) { openSettings() }
        chooseModel(model)
    }

    private func action(_ title: String, _ selector: Selector, key: String = "") -> NSMenuItem {
        let item = NSMenuItem(title: title, action: selector, keyEquivalent: key)
        item.target = self
        return item
    }

    @objc private func togglePaused() {
        paused.toggle()
        studio.hotKeyPaused = paused
        UserDefaults.standard.set(paused, forKey: "hotKeyPaused")
        refreshPermissions()
        refreshMenu()
    }

    @objc private func copyLast() { insertion.copy(lastText) }
    @objc private func quit() { NSApp.terminate(self) }
    @objc private func machineWillSleep() {
        sleeping = true
        hotKey.stop()
        interrupt()
        files.suspend()
        stopAudioTest()
    }

    @objc private func machineDidWake() {
        sleeping = false
        refreshPermissions()
        files.resume()
    }

    private func configureStudio() {
        studio.onChooseModel = { [weak self] model in self?.chooseModel(model) }
        studio.onRemoveModel = { [weak self] model in self?.removeModel(model) }
        studio.onCancelModelInstall = { [weak self] in self?.cancelModelInstallation() }
        studio.onChooseFile = { [weak self] in self?.chooseFile() }
        studio.onDropFiles = { [weak self] urls in self?.openFiles(urls) }
        studio.onSelectQueuedFile = { [weak self] id in self?.files.select(id) }
        studio.onRetryFile = { [weak self] id in self?.files.retry(id) }
        studio.onReplaceQueuedFile = { [weak self] id in
            guard let self else { return }
            self.files.replaceFile(for: id, in: self.shell.window)
        }
        studio.onCancelQueuedFile = { [weak self] id in self?.files.cancel(id) }
        studio.onRemoveQueuedFile = { [weak self] id in self?.files.remove(id) }
        studio.onRemoveQueuedFiles = { [weak self] ids in self?.files.remove(ids) }
        studio.onClearFileQueue = { [weak self] in self?.files.clear() }
        studio.onToggleQueuePaused = { [weak self] in self?.files.togglePause() }
        studio.onReloadFileQueue = { [weak self] in self?.files.reload() }
        studio.onExportFile = { [weak self] text, format in
            guard let self else { return }
            self.files.export(displayedText: text, format: format, in: self.shell.window)
        }
        studio.onExportQueue = { [weak self] format in
            guard let self else { return }
            self.files.exportAll(format: format, in: self.shell.window)
        }
        studio.onExportSelectedQueue = { [weak self] ids, format in
            guard let self else { return }
            self.files.exportAll(format: format, only: ids, in: self.shell.window)
        }
        studio.onCopyFile = { [weak self] text in self?.files.copy(displayedText: text) }
        files.onWillRecognize = { [weak self] model in
            guard let self, model != .tiny, case .idle = self.phase else { return }
            self.giga.cancel()
        }
        studio.onChangePlacement = { [weak self] placement in
            guard let self else { return }
            self.studio.placement = placement
            UserDefaults.standard.set(placement.rawValue, forKey: "placement")
            self.shell.setPlacement(placement)
        }
        studio.onRefreshMicrophones = { [weak self] in self?.refreshDevices() }
        studio.onRefreshAudioApplications = { [weak self] in self?.refreshAudioApplications() }
        studio.onChangeAudioSource = { [weak self] source in
            guard let self else { return }
            self.selectAudioRoute(LiveAudioRoute(source: source, microphoneID: self.studio.microphoneID))
        }
        studio.onSelectAudioMicrophone = { [weak self] uid in
            self?.selectAudioRoute(LiveAudioRoute(source: .microphone, microphoneID: uid))
        }
        studio.onChangeMicrophone = studio.onSelectAudioMicrophone
        studio.onChangeGain = { [weak self] value in
            guard let self, value.isFinite else { return }
            let gain = min(2, max(0.25, value))
            self.studio.microphoneGain = gain
            self.liveAudio.setMicrophoneGain(Float(gain))
            self.audioTest.setMicrophoneGain(Float(gain))
            UserDefaults.standard.set(gain, forKey: "microphoneGain")
        }
        studio.onToggleAudioTest = { [weak self] in self?.toggleAudioTest() }
        studio.onPermissions = { [weak self] in self?.showPermissions() }
        studio.onRecordShortcut = { [weak self] in self?.startShortcutCapture() }
        studio.onResetShortcut = { [weak self] in self?.applyShortcut(.rightOption) }
        studio.onChangeActivationMode = { [weak self] mode in self?.setActivationMode(mode) }
        studio.onTogglePause = { [weak self] in self?.togglePaused() }
        fileActivityObserver = studio.$fileBusy.dropFirst().removeDuplicates().receive(on: RunLoop.main).sink { [weak self] busy in
            guard let self, self.studio.selectedModel != .tiny, case .idle = self.phase else { return }
            if busy { self.giga.cancel() }
            else { self.warmSelectedModel() }
        }
        pageObserver = studio.$page.removeDuplicates().sink { [weak self] page in
            if page == .settings {
                self?.refreshDevices()
                self?.refreshModelStorage()
            }
            else {
                self?.stopAudioTest()
                self?.endShortcutCapture()
            }
        }
        refreshDevices()
        refreshAudioApplications()
        for event in [AVCaptureDevice.wasConnectedNotification, AVCaptureDevice.wasDisconnectedNotification] {
            let observer = NotificationCenter.default.addObserver(forName: event, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.refreshDevices() }
            }
            deviceObservers.append(observer)
        }
    }

    private func chooseModel(_ model: SpeechModel) {
        guard studio.removingModel == nil else { return }
        studio.modelInstallError = nil
        if let installing = studio.installingModel {
            if installing == model { return }
            cancelModelInstallation()
        }
        refreshModelStorage()
        if studio.installedModels.contains(model) {
            selectModel(model)
            return
        }
        studio.installingModel = model
        studio.modelProgress = "Подготовка загрузки…"
        refreshMenu()
        models.install(model, progress: { [weak self] message in
            guard let self, self.studio.installingModel == model else { return }
            self.studio.modelProgress = message
        }, completion: { [weak self] outcome in
            guard let self else { return }
            self.refreshModelStorage()
            guard self.studio.installingModel == model else { return }
            self.studio.installingModel = nil
            self.studio.modelProgress = ""
            self.refreshMenu()
            switch outcome {
            case .success:
                if self.studio.installedModels.contains(model) { self.selectModel(model) }
                else { self.studio.modelInstallError = "Загрузка не завершена. Попробуй еще раз." }
            case .failure(let error): self.studio.modelInstallError = error.localizedDescription
            }
        })
    }

    private func cancelModelInstallation() {
        studio.installingModel = nil
        studio.modelProgress = ""
        models.cancel()
        refreshMenu()
    }

    private func refreshModelStorage() {
        let installed = models.installedModels()
        let storage = models.storageEntries()
        if installed != studio.installedModels { studio.installedModels = installed }
        if storage != studio.modelStorage { studio.modelStorage = storage }
    }

    private func removeModel(_ model: SpeechModel) {
        guard model != .tiny, studio.removingModel == nil, studio.installingModel == nil,
              !studio.fileBusy, case .idle = phase else { return }
        studio.modelInstallError = nil
        studio.removingModel = model
        refreshMenu()
        let wasSelected = studio.selectedModel == model
        giga.discardWarmModel(model) { [weak self] in
            guard let self else { return }
            defer { self.studio.removingModel = nil; self.refreshMenu() }
            do {
                try self.models.remove(model)
                self.refreshModelStorage()
            } catch {
                self.refreshModelStorage()
                if wasSelected, self.studio.installedModels.contains(model), case .idle = self.phase {
                    self.selectModel(model)
                }
                self.studio.modelInstallError = error.localizedDescription
            }
        }
        if wasSelected { selectModel(.tiny) }
    }

    private func selectModel(_ model: SpeechModel) {
        guard case .idle = phase else { modelAfterDictation = model; return }
        modelAfterDictation = nil
        guard studio.selectedModel != model else { return }
        giga.cancel()
        studio.selectedModel = model
        UserDefaults.standard.set(model.rawValue, forKey: "speechModel")
        refreshPermissions()
        refreshMenu()
        warmSelectedModel()
    }

    private func warmSelectedModel() {
        guard hotKey.isInstalled, !studio.fileBusy, studio.selectedModel != .tiny, case .idle = phase else { return }
        do { try giga.prepare(model: studio.selectedModel) }
        catch { studio.modelInstallError = error.localizedDescription }
    }

    @objc private func refreshDevices() {
        let inputs = MicrophoneDevice.available()
        studio.refreshSystemAudioOutput()
        if inputs != studio.microphones { studio.microphones = inputs }
        if let captured = liveAudio.liveMicrophoneID, !inputs.contains(where: { $0.id == captured }) {
            endForUnavailableSource("Микрофон отключен")
        }
        if let captured = audioTest.liveMicrophoneID, !inputs.contains(where: { $0.id == captured }) {
            endAudioTest("Микрофон отключен. Выбери другой вход.")
        }
    }

    private func refreshAudioApplications() {
        let applications = AppAudioCapture.availableApplications()
        if applications != studio.audioApplications { studio.audioApplications = applications }
    }

    @objc private func audioApplicationsChanged(_ notification: Notification) {
        refreshAudioApplications()
        guard notification.name == NSWorkspace.didTerminateApplicationNotification,
              let application = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
              let id = application.bundleIdentifier else { return }
        audioApplicationEnded(id)
    }

    private func audioApplicationEnded(_ id: String) {
        func lost(_ route: LiveAudioRoute?) -> Bool {
            guard case .applications(let ids) = route?.source, ids.contains(id) else { return false }
            return !studio.audioApplications.contains { ids.contains($0.id) }
        }
        if lost(liveAudio.pendingRoute) { abandonPendingSource("Выбранные приложения завершились") }
        if lost(liveAudio.route) { endForUnavailableSource("Выбранные приложения завершились") }
        if lost(audioTest.route ?? audioTest.pendingRoute) { endAudioTest("Выбранные приложения завершились.") }
    }

    private func selectAudioRoute(_ route: LiveAudioRoute) {
        let route = normalizedAudioRoute(route)
        if route.source != .microphone, !studio.audioCaptureSupported {
            reportAudioSourceError("Захват системного звука недоступен на этом Mac.")
            return
        }
        if case .recording(let id, _) = phase {
            if case .applications(let applications) = route.source, applications.isEmpty {
                reportAudioSourceError("Выбери хотя бы одно приложение.")
            } else if route != liveAudio.route && route != liveAudio.pendingRoute {
                startAudio(route, id: id, updatingSelection: true)
            }
        } else {
            stopAudioTest()
            studio.audioTestError = nil
            commitAudioRoute(route)
        }
    }

    private func normalizedAudioRoute(_ route: LiveAudioRoute) -> LiveAudioRoute {
        guard case .applications(let ids) = route.source else { return route }
        return LiveAudioRoute(source: .applications(Set(ids.filter { !$0.isEmpty }).sorted()))
    }

    private func commitAudioRoute(_ route: LiveAudioRoute) {
        if route.source == .microphone, studio.microphoneID != route.microphoneID {
            studio.microphoneID = route.microphoneID
            UserDefaults.standard.set(route.microphoneID, forKey: "microphoneID")
        }
        studio.commitAudioSource(route.source)
        studio.audioSourceError = nil
        if case .recording = phase {
            display.updateAudioSource(title: audioHUDTitle, symbol: studio.audioSourceSymbol)
        }
        refreshPermissions()
        refreshMenu()
    }

    private var audioHUDTitle: String {
        if studio.audioSource == .microphone, studio.microphoneID == nil { return "Микрофон" }
        if studio.audioSource == .system { return "Звук Mac" }
        return studio.audioSourceTitle
    }

    private func audioHUDChoices() -> [DictationAudioOption] {
        refreshDevices()
        refreshAudioApplications()
        let selected = liveAudio.route ?? liveAudio.pendingRoute
        func option(_ id: String, _ route: LiveAudioRoute, _ title: String, _ symbol: String) -> DictationAudioOption {
            DictationAudioOption(id: id, route: route, title: title, symbol: symbol, selected: selected == route)
        }
        var choices = [option("default-mic", LiveAudioRoute(source: .microphone), "Микрофон по умолчанию", "mic")]
        choices += studio.microphones.map {
            option("mic:" + $0.id, LiveAudioRoute(source: .microphone, microphoneID: $0.id), $0.name, "mic")
        }
        if studio.audioCaptureSupported {
            choices.append(option("system", LiveAudioRoute(source: .system), studio.systemAudioTitle, "speaker.wave.2"))
            let ids = studio.preferredAudioApplications
            if ids.count > 1, studio.audioApplications.contains(where: { ids.contains($0.id) }) {
                choices.append(option("apps", LiveAudioRoute(source: .applications(ids)),
                                      "Выбранные приложения", "macwindow.on.rectangle"))
            }
            choices += studio.audioApplications.map {
                option("app:" + $0.id, LiveAudioRoute(source: .applications([$0.id])), $0.name, "macwindow")
            }
        }
        return choices
    }

    private func reportAudioSourceError(_ text: String) {
        studio.audioSourceError = text
        if case .recording = phase { display.showAudioSourceNotice(text) }
    }

    private func startAudio(_ route: LiveAudioRoute, id: UUID, updatingSelection: Bool) {
        guard let buffer = liveInput?.buffer else { return }
        studio.audioSourceChanging = true
        studio.audioSourceError = nil
        display.setAudioSourceChanging(true)
        display.showAudioSourceNotice(waitingAfterSourceLoss.map { $0 + " · Подключаю новый источник" })
        liveAudio.replace(with: route, gain: Float(studio.microphoneGain), submit: buffer.append, level: { [weak self] value in
            self?.showLevel(value, id: id)
        }, unavailable: { [weak self] in
            self?.endForUnavailableSource("Источник звука отключен")
        }) { [weak self] outcome in
            guard let self, case .recording(let active, _) = self.phase, active == id else { return }
            self.studio.audioSourceChanging = false
            self.display.setAudioSourceChanging(false)
            switch outcome {
            case .success:
                self.waitingAfterSourceLoss = nil
                self.display.showAudioSourceNotice(nil)
                self.sessionAudioSource = route.source
                if updatingSelection { self.commitAudioRoute(route) }
            case .failure(let error):
                let message = error.localizedDescription
                self.reportAudioSourceError(message)
                self.handleFailedSourceChange(message, id: id)
            }
        }
    }

    private func endForUnavailableSource(_ message: String) {
        guard case .recording = phase else { return }
        if liveAudio.pendingRoute != nil {
            liveAudio.discardActive()
            waitingAfterSourceLoss = message
            display.showAudioSourceNotice(message + " · Подключаю новый источник")
            return
        }
        reportAudioSourceError(message)
        sourceCompletionNotice = message
        finish()
    }

    private func abandonPendingSource(_ message: String) {
        guard case .recording(let id, _) = phase else { return }
        liveAudio.cancelPending()
        studio.audioSourceChanging = false
        display.setAudioSourceChanging(false)
        reportAudioSourceError(message)
        handleFailedSourceChange(message, id: id)
    }

    private func handleFailedSourceChange(_ message: String, id: UUID) {
        guard liveAudio.route == nil else { return }
        if let sourceLoss = waitingAfterSourceLoss {
            endForUnavailableSource(sourceLoss + " · Новый источник недоступен")
        } else {
            fail(id, message: message)
        }
    }

    @objc private func openStudio() { shell.show(.files) }
    @objc private func openHistory() { shell.show(.history) }
    @objc private func openSettings() { refreshDevices(); shell.show(.settings) }
    @objc private func chooseFile() {
        openStudio()
        files.choose(in: shell.window)
    }

    private func openFiles(_ urls: [URL]) {
        guard urls.contains(where: \.isFileURL) else { return }
        openStudio()
        files.open(urls)
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        if didLaunch { openFiles(urls) }
        else { pendingFiles.append(contentsOf: urls.filter(\.isFileURL)) }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if didLaunch { shell.show(studio.page) }
        return false
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    private func toggleAudioTest() {
        if studio.testingAudio { stopAudioTest(); return }
        guard case .idle = phase, !sleeping, !studio.recordingShortcut else { return }
        studio.audioTestError = nil
        let route = LiveAudioRoute(source: studio.audioSource, microphoneID: studio.microphoneID)
        if route.source != .microphone, !studio.audioCaptureSupported {
            studio.audioTestError = "Захват звука Mac недоступен."
            return
        }
        if case .applications(let ids) = route.source, ids.isEmpty {
            studio.audioTestError = "Выбери хотя бы одно приложение."
            return
        }
        let id = UUID()
        audioTestID = id
        studio.testingAudio = true
        studio.audioTestStatus = "Подключаю источник…"
        let timer = Timer(timeInterval: 0.20, repeats: true) { [weak self] _ in
            Task { @MainActor in
                self?.refreshAudioTestMeter(id: id)
            }
        }
        audioTestMeterTimer = timer
        RunLoop.main.add(timer, forMode: .common)
        audioTest.replace(with: route, gain: Float(studio.microphoneGain), submit: { _ in }, level: { [weak self] level in
            guard let self, self.audioTestID == id else { return }
            self.audioTestLastSampleAt = ProcessInfo.processInfo.systemUptime
            if self.studio.audioTestStatus != nil { self.studio.audioTestStatus = nil }
            if self.studio.audioTestLevel != level { self.studio.audioTestLevel = level }
        }, unavailable: { [weak self] in
            guard let self, self.audioTestID == id else { return }
            self.endAudioTest("Источник звука отключен.")
        }) { [weak self] result in
            guard let self, self.audioTestID == id else { return }
            switch result {
            case .success:
                self.audioTestConnectedAt = ProcessInfo.processInfo.systemUptime
                self.refreshAudioTestMeter(id: id)
            case .failure(let error):
                self.endAudioTest(error.localizedDescription)
            }
        }
    }

    private func refreshAudioTestMeter(id: UUID, now: TimeInterval = ProcessInfo.processInfo.systemUptime) {
        guard audioTestID == id, let connected = audioTestConnectedAt, let source = audioTest.route?.source else { return }
        let last = audioTestLastSampleAt
        let elapsed = now - (last ?? connected)
        if last != nil, elapsed <= 0.35 { return }
        if studio.audioTestLevel != 0 { studio.audioTestLevel = 0 }

        let status: String
        if elapsed < 3 {
            status = last == nil ? "Жду первые аудиоданные…" : "Жду аудиоданные…"
        } else {
            switch source {
            case .microphone:
                status = "Mac не получает данные с микрофона. Проверь вход в настройках звука."
            case .system:
                status = "Нет данных со звукового выхода Mac. Включи воспроизведение."
            case .applications:
                status = "Выбранные приложения пока не передают звук. Включи воспроизведение в одном из них."
            }
        }
        if studio.audioTestStatus != status { studio.audioTestStatus = status }
    }

    private func endAudioTest(_ message: String) {
        stopAudioTest()
        studio.audioTestError = message
    }

    private func stopAudioTest() {
        guard audioTestID != nil else { return }
        audioTestID = nil
        audioTestMeterTimer?.invalidate()
        audioTestMeterTimer = nil
        audioTestConnectedAt = nil
        audioTestLastSampleAt = nil
        audioTest.stop()
        studio.testingAudio = false
        studio.audioTestLevel = 0
        studio.audioTestStatus = nil
    }

    private func startShortcutCapture() {
        if studio.recordingShortcut { endShortcutCapture(); return }
        stopAudioTest()
        cancel()
        studio.recordingShortcut = true
        studio.shortcutError = nil
        refreshPermissions()
        recorder.start(onChoose: { [weak self] value in self?.applyShortcut(value) },
                       onCancel: { [weak self] in self?.endShortcutCapture() },
                       onError: { [weak self] message in self?.studio.shortcutError = message })
    }

    private func endShortcutCapture() {
        guard studio.recordingShortcut else { return }
        recorder.stop()
        studio.recordingShortcut = false
        studio.shortcutError = nil
        refreshPermissions()
    }

    private func applyShortcut(_ value: DictationShortcut) {
        stopAudioTest()
        cancel()
        hotKey.stop()
        hotKey.shortcut = value
        studio.shortcutLabel = value.title
        if let data = try? JSONEncoder().encode(value) { UserDefaults.standard.set(data, forKey: "shortcut") }
        endShortcutCapture()
        refreshPermissions()
        refreshMenu()
    }

    private func setActivationMode(_ mode: DictationActivationMode) {
        guard mode != hotKey.activationMode else { return }
        stopAudioTest()
        hotKey.stop()
        cancel()
        hotKey.activationMode = mode
        studio.activationMode = mode
        UserDefaults.standard.set(mode.rawValue, forKey: DictationActivationMode.preferenceKey)
        refreshPermissions()
        refreshMenu()
    }

    private func begin() {
        guard case .idle = phase, !paused, readyForAudioSource(studio.audioSource),
              canStartSelectedModel else { return }
        stopAudioTest()
        let destination = TextDestination.focused()
        if destination?.isSecure == true {
            display.showMessage("Выбери обычное поле ввода")
            return
        }
        let id = UUID()
        let model = studio.selectedModel
        let buffer = LivePCMBuffer { [weak self] in
            DispatchQueue.main.async { [weak self] in
                guard let self, let failure = self.liveInput?.buffer.failure else { return }
                switch self.phase {
                case .recording(let active, _) where active == id:
                    self.sourceCompletionNotice = failure.localizedDescription
                    self.finish()
                case .finishing(let active, _) where active == id:
                    self.sourceCompletionNotice = failure.localizedDescription
                    self.display.showAudioSourceNotice(failure.localizedDescription)
                default: break
                }
            }
        }
        recordingStyle = StylePreferences.current
        liveInput = (buffer, model)
        lastCompletedID = nil
        failedHistoryID = nil
        sessionAudioSource = studio.audioSource
        sourceCompletionNotice = nil
        waitingAfterSourceLoss = nil
        phase = .recording(id, destination)
        liveRecovery.begin(id: id, modelID: model.rawValue)
        lastLevelAt = 0
        display.show(shortcut: hotKey.shortcut, mode: hotKey.activationMode)
        display.configureAudioSource(title: audioHUDTitle, symbol: studio.audioSourceSymbol, options: { [weak self] in
            self?.audioHUDChoices() ?? []
        }, choose: { [weak self] route in self?.selectAudioRoute(route) })
        startAudio(LiveAudioRoute(source: studio.audioSource, microphoneID: studio.microphoneID),
                   id: id, updatingSelection: false)
        DispatchQueue.main.async { [weak self] in
            self?.beginRecognition(id: id, destination: destination, model: model, buffer: buffer)
        }
        if hotKey.activationMode == .hold {
            checkHeldKey(id: id, delay: 300)
        }
    }

    private func beginRecognition(id: UUID, destination: TextDestination?, model: SpeechModel, buffer: LivePCMBuffer) {
        guard liveInput?.buffer === buffer else { return }
        if model == .tiny {
            let worker = self.worker
            worker.begin(id) { [weak self] outcome in
                guard let self, self.liveInput?.buffer === buffer else { return }
                switch outcome {
                case .success:
                    buffer.attach(push: { [weak self] samples in
                        worker.pushBuffered(samples, id: id) { [weak self] transcript in self?.show(transcript, id: id) }
                    }, finish: { [weak self] in
                        worker.finish(id) { [weak self] text in self?.complete(id, destination: destination, text: text, model: model) }
                    })
                case .failure(let error):
                    self.fail(id, message: error.localizedDescription)
                }
            }
        } else {
            do {
                try giga.begin(model: model, ready: { session in
                    buffer.attach(push: session.pushFile, finish: session.finish)
                }, update: { [weak self] text in
                    self?.show(Transcript(committed: "", partial: text), id: id)
                }, result: { [weak self] outcome in
                    switch outcome {
                    case .success(let text): self?.complete(id, destination: destination, text: text, model: model)
                    case .failure(let error): self?.fail(id, message: error.localizedDescription)
                    }
                })
            } catch {
                fail(id, message: error.localizedDescription)
            }
        }
    }

    private func checkHeldKey(id: UUID, delay: TimeInterval) {
        // The watchdog covers a lost key-up event without limiting intentional hold or toggle recordings.
        DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in
            guard let self, case .recording(let active, _) = self.phase, active == id,
                  self.hotKey.activationMode == .hold else { return }
            if CGEventSource.keyState(.hidSystemState, key: self.hotKey.shortcut.key) {
                self.checkHeldKey(id: id, delay: 15)
            } else {
                self.finish()
            }
        }
    }

    private func show(_ transcript: Transcript, id: UUID) {
        guard styleTask == nil else { return }
        switch phase {
        case .recording(let active, _) where active == id,
             .finishing(let active, _) where active == id:
            display.update(committed: transcript.committed, partial: transcript.partial)
            liveRecovery.update(transcript.text, id: id)
        default:
            break
        }
    }

    private func showLevel(_ level: Float, id: UUID) {
        guard case .recording(let active, _) = phase, active == id else { return }
        let now = ProcessInfo.processInfo.systemUptime
        guard now - lastLevelAt >= 1.0 / 45 else { return }
        lastLevelAt = now
        display.setLevel(level)
    }

    private func finish() {
        guard case .recording(let id, let destination) = phase, let liveInput else { return }
        phase = .finishing(id, destination)
        stopLiveAudio()
        display.finishListening()
        if let failure = liveInput.buffer.failure {
            sourceCompletionNotice = failure.localizedDescription
            display.showAudioSourceNotice(sourceCompletionNotice)
        }
        if !liveInput.buffer.finish() {
            if liveInput.model == .tiny { worker.cancel(id) }
            else { giga.cancelUtterance() }
            complete(id, destination: destination, text: "", model: liveInput.model)
        }
    }

    private func complete(_ id: UUID, destination: TextDestination?, text: String, model: SpeechModel) {
        guard case .finishing(let active, _) = phase, active == id, styleTask == nil else { return }
        if let failure = liveInput?.buffer.failure { sourceCompletionNotice = failure.localizedDescription }
        liveInput = nil
        sessionAudioSource = nil
        let original = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let sourceNotice = sourceCompletionNotice
        sourceCompletionNotice = nil
        guard !original.isEmpty else {
            liveRecovery.cancel(id: id)
            phase = .idle
            warmSelectedModel()
            if let sourceNotice { display.showMessage(sourceNotice) }
            else { display.hide() }
            return
        }

        // Commit the source before inference. Interrupting the editor must never lose a recording.
        liveRecovery.finish(id: id)
        lastText = original
        lastCompletedID = id
        refreshMenu()
        let completedAt = Date()
        historyQueue.async { [weak self] in
            do {
                try TranscriptHistory.shared.completeLiveDraft(id: id, text: original, modelID: model.rawValue,
                                                              at: completedAt)
            } catch {
                Task { @MainActor [weak self] in self?.reportHistoryFailure(for: id) }
            }
        }

        let profile = recordingStyle
        guard sourceNotice == nil, profile.style != .original, StyleRuntime.isInstalled else {
            let unavailable = profile.style != .original && sourceNotice == nil ? "Модель стиля недоступна" : nil
            deliver(id: id, text: original, to: destination, sourceNotice: sourceNotice, feedback: unavailable)
            return
        }
        display.showStyling(text: original) { [weak self] in
            guard let self, case .finishing(let active, _) = self.phase, active == id else { return }
            self.styleTask?.cancel()
            self.deliver(id: id, text: original, to: destination)
        }
        styleTask = Task { [weak self] in
            do {
                let revised = try await TranscriptStyling.apply(original, profile: profile, progress: { _ in })
                try Task.checkCancellation()
                guard let self, case .finishing(let active, _) = self.phase, active == id else { return }
                if revised != original {
                    self.historyQueue.async { [weak self] in
                        do {
                            try TranscriptHistory.shared.saveStyle(id: id, text: revised, styleName: profile.style.title)
                        } catch {
                            Task { @MainActor [weak self] in self?.reportHistoryFailure(for: id) }
                        }
                    }
                }
                self.deliver(id: id, text: revised, to: destination)
            } catch {
                guard let self, !Task.isCancelled else { return }
                self.deliver(id: id, text: original, to: destination, feedback: "Стиль не применен")
            }
        }
    }

    private func deliver(id: UUID, text: String, to destination: TextDestination?,
                         sourceNotice: String? = nil, feedback: String? = nil) {
        guard case .finishing(let active, _) = phase, active == id else { return }
        styleTask = nil
        phase = .idle
        lastText = text
        warmSelectedModel()
        if let sourceNotice {
            display.showMessage(sourceNotice + " · Последний текст доступен в Fari")
            return
        }
        defer { if failedHistoryID == id { reportHistoryFailure(for: id) } }
        switch insertion.insert(text, destination: destination) {
        case .pasted:
            if let feedback { display.showMessage(feedback + " · Вставлен оригинал") }
            else { display.hide() }
        case .copied:
            display.showMessage(feedback.map { $0 + " · Оригинал скопирован" } ?? "Текст скопирован · ⌘V для вставки")
        }
    }

    private func reportHistoryFailure(for id: UUID) {
        guard lastCompletedID == id else { return }
        failedHistoryID = id
        guard case .idle = phase else { return }
        display.showMessage("Не удалось сохранить в истории · Последний текст доступен в меню Fari")
    }

    private func cancel() { stopDictation(preservingText: false) }

    private func interrupt() { stopDictation(preservingText: true) }

    private func stopDictation(preservingText: Bool) {
        let id: UUID
        switch phase {
        case .idle: return
        case .recording(let session, _), .finishing(let session, _): id = session
        }
        if let styleTask {
            styleTask.cancel()
            self.styleTask = nil
            phase = .idle
            display.hide()
            return
        }
        sessionAudioSource = nil
        phase = .idle
        if preservingText { liveRecovery.interrupt(id: id) }
        else { liveRecovery.cancel(id: id) }
        sourceCompletionNotice = nil
        let recognition = liveInput
        recognition?.buffer.cancel()
        liveInput = nil
        stopLiveAudio()
        if recognition?.model == .tiny { worker.cancel(id) }
        else { giga.cancelUtterance() }
        display.hide()
    }

    private func stopLiveAudio() {
        liveAudio.stop()
        waitingAfterSourceLoss = nil
        studio.audioSourceChanging = false
        display.setAudioSourceChanging(false)
    }

    private func fail(_ id: UUID, message: String) {
        switch phase {
        case .recording(let active, _) where active == id, .finishing(let active, _) where active == id:
            interrupt()
            display.showMessage(message)
        default: break
        }
    }

    @objc private func showPermissions() {
        permissions.askMic = { [weak self] in self?.requestMicrophone() }
        permissions.askAccessibility = { [weak self] in self?.requestAccessibility() }
        permissions.askInput = { [weak self] in self?.requestListen() }
        permissions.back = { [weak self] in self?.showPermissions() }
        permissions.close = { [weak self] in self?.closePermissions() }
        pendingSettingsRetry?.cancel()
        permissions.guidingAccessibility = false
        refreshPermissions()
        permissionPanel.show()
    }

    @objc private func closePermissions() {
        pendingSettingsRetry?.cancel()
        permissions.guidingAccessibility = false
        permissionPanel.close()
    }

    @objc private func requestMicrophone() {
        if AVCaptureDevice.authorizationStatus(for: .audio) == .notDetermined {
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] _ in
                DispatchQueue.main.async { self?.refreshPermissions() }
            }
        } else {
            openPrivacyPane("Privacy_Microphone")
        }
    }

    @objc private func requestAccessibility() {
        refreshPermissions()
        guard !permissions.accessibility else { return }
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        if AXIsProcessTrustedWithOptions(options) {
            refreshPermissions()
            return
        }
        permissions.guidingAccessibility = true
        openPrivacyPane("Privacy_Accessibility")
        permissionPanel.guideNextToSettings()
    }

    @objc private func requestListen() {
        if !CGRequestListenEventAccess() { openPrivacyPane("Privacy_ListenEvent") }
        refreshPermissions()
    }

    private func openPrivacyPane(_ anchor: String) {
        pendingSettingsRetry?.cancel()
        guard let modern = URL(string: "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?" + anchor),
              let legacy = URL(string: "x-apple.systempreferences:com.apple.preference.security?" + anchor) else { return }
        let coldStart = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.systempreferences").isEmpty
        let accepted = NSWorkspace.shared.open(modern)
        if !accepted { NSWorkspace.shared.open(legacy) }
        guard coldStart, accepted else { return }
        // On cold launch Settings sometimes opens its last pane before handling the requested anchor.
        let retry = DispatchWorkItem {
            guard NSWorkspace.shared.frontmostApplication?.bundleIdentifier == "com.apple.systempreferences" else { return }
            NSWorkspace.shared.open(modern)
        }
        pendingSettingsRetry = retry
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.15, execute: retry)
    }

    private func preview() {
        display.show(shortcut: hotKey.shortcut, mode: hotKey.activationMode)
        display.update(committed: "Текст появляется, пока ты говоришь.", partial: "Готовый текст появится в поле ввода.")
        for frame in 0..<90 {
            DispatchQueue.main.asyncAfter(deadline: .now() + Double(frame) * 0.035) { [weak self] in
                self?.display.setLevel(0.35 + 0.26 * sin(Float(frame) * 0.28))
            }
        }
    }
}

func checkRecognition(file: URL, resources: URL) throws {
    let model = try TinyModel(resources: resources)
    let session = try model.start()
    let audio = try AVAudioFile(forReading: file)
    guard let resampler = AudioResampler(input: audio.processingFormat),
          let input = AVAudioPCMBuffer(pcmFormat: audio.processingFormat, frameCapacity: 2048) else {
        throw RecognitionError.sessionUnavailable
    }
    var live = false
    while audio.framePosition < audio.length {
        try audio.read(into: input)
        guard input.frameLength > 0 else { break }
        session.push(resampler.samples(from: input))
        if !live, !session.transcript.partial.isEmpty {
            print("Live: \(session.transcript.text)")
            live = true
        }
    }
    let text = session.finish()
    print("Final: \(text)")
    if !live || text.isEmpty { throw RecognitionError.sessionUnavailable }
}

if CommandLine.arguments.count == 3, CommandLine.arguments[1] == "--check", let resources = Bundle.main.resourceURL {
    do { try checkRecognition(file: URL(fileURLWithPath: CommandLine.arguments[2]), resources: resources) }
    catch {
        FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8))
        exit(1)
    }
} else {
    LegacyPreferences.migrateIfNeeded()
    if TranscriptionCLI.handles(CommandLine.arguments) {
        MainActor.assumeIsolated { TranscriptionCLI.run(CommandLine.arguments) }
    } else {
        MainActor.assumeIsolated {
            let application = NSApplication.shared
            let delegate = DictationApp()
            application.delegate = delegate
            withExtendedLifetime(delegate) { application.run() }
        }
    }
}
