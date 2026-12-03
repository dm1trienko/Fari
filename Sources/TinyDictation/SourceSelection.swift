import AppKit
import AVFoundation
import CoreAudio
import SwiftUI

enum SystemAudioOutputDevice {
    static let playbackDescription = "Звук, который играет в наушниках или динамиках."

    static var defaultAddress: AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
    }

    static func name() -> String? {
        let systemObject = AudioObjectID(kAudioObjectSystemObject)
        var address = defaultAddress
        var device = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout.size(ofValue: device))
        guard AudioObjectGetPropertyData(systemObject, &address, 0, nil, &size, &device) == noErr,
              device != kAudioObjectUnknown else { return nil }
        address.mSelector = kAudioObjectPropertyName
        var value: Unmanaged<CFString>?
        size = UInt32(MemoryLayout.size(ofValue: value))
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value?.takeRetainedValue() as String?
    }
}

final class SystemAudioOutputObservation {
    private let listener: AudioObjectPropertyListenerBlock

    init(change: @escaping @MainActor () -> Void) {
        listener = { _, _ in Task { @MainActor in change() } }
        var address = SystemAudioOutputDevice.defaultAddress
        AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main, listener)
    }

    deinit {
        var address = SystemAudioOutputDevice.defaultAddress
        AudioObjectRemovePropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main, listener)
    }
}

enum SourceSelectionPreferences {
    private static let sourceKey = "fari.liveAudioSource"
    private static let applicationsKey = "fari.liveAudioApplications"

    static func source(in defaults: UserDefaults = .standard) -> LiveAudioSource {
        guard let data = defaults.data(forKey: sourceKey),
              let source = try? JSONDecoder().decode(LiveAudioSource.self, from: data) else { return .microphone }
        return normalized(source)
    }

    static func applications(in defaults: UserDefaults = .standard) -> [String] {
        if case .applications(let ids) = source(in: defaults) { return ids }
        return normalizedIDs(defaults.stringArray(forKey: applicationsKey) ?? [])
    }

    @discardableResult
    static func save(_ source: LiveAudioSource, in defaults: UserDefaults = .standard) -> LiveAudioSource {
        let value = normalized(source)
        if let data = try? JSONEncoder().encode(value) { defaults.set(data, forKey: sourceKey) }
        if case .applications(let ids) = value { defaults.set(ids, forKey: applicationsKey) }
        return value
    }

    private static func normalized(_ source: LiveAudioSource) -> LiveAudioSource {
        if case .applications(let ids) = source { return .applications(normalizedIDs(ids)) }
        return source
    }

    private static func normalizedIDs(_ ids: [String]) -> [String] {
        Set(ids.filter { !$0.isEmpty }).sorted()
    }
}

@MainActor
extension StudioState {
    func commitAudioSource(_ source: LiveAudioSource) {
        let source = SourceSelectionPreferences.save(source)
        if case .applications(let ids) = source { preferredAudioApplications = ids }
        audioSource = source
    }

    var audioSourceTitle: String {
        switch audioSource {
        case .microphone:
            guard let microphoneID else { return "Системный микрофон" }
            return microphones.first(where: { $0.id == microphoneID })?.name ?? "Микрофон недоступен"
        case .system:
            return systemAudioTitle
        case .applications(let ids):
            if ids.count == 1, let id = ids.first { return audioApplicationName(id) }
            return ids.isEmpty ? "Звук приложений" : "Приложения · \(ids.count)"
        }
    }

    var systemAudioTitle: String {
        systemAudioOutputName.map { "Звук Mac · " + $0 } ?? "Звук Mac"
    }

    func refreshSystemAudioOutput() {
        _ = systemAudioOutputObservation
        let name = SystemAudioOutputDevice.name()
        if systemAudioOutputName != name { systemAudioOutputName = name }
    }

    var audioSourceHelp: String {
        if let status = audioSelectionStatus { return status }
        if audioSource == .system { return systemAudioTitle + "\n" + SystemAudioOutputDevice.playbackDescription }
        return audioSourceTitle
    }

    var audioSourceSymbol: String {
        switch audioSource {
        case .microphone: return "mic"
        case .system: return "speaker.wave.2"
        case .applications: return "macwindow.on.rectangle"
        }
    }

    var audioSelectionStatus: String? {
        if audioSourceChanging { return "Переключаем источник…" }
        if let audioSourceError { return audioSourceError }
        switch audioSource {
        case .microphone:
            if let microphoneID, !microphones.contains(where: { $0.id == microphoneID }) {
                return "Выбранный микрофон недоступен."
            }
        case .system:
            if !audioCaptureSupported { return "Захват системного звука недоступен на этом Mac." }
        case .applications(let ids):
            if !audioCaptureSupported { return "Захват звука приложений недоступен на этом Mac." }
            if ids.isEmpty { return "Выбери одно или несколько приложений." }
            let running = Set(audioApplications.map(\.id))
            if ids.allSatisfy({ !running.contains($0) }) { return "Выбранные приложения не запущены." }
        }
        return nil
    }

    var selectedAudioApplicationIDs: Set<String> {
        if case .applications(let ids) = audioSource { return Set(ids) }
        return []
    }

    var audioApplicationChoices: [String] {
        Set(audioApplications.map(\.id)).union(selectedAudioApplicationIDs).sorted {
            let order = audioApplicationName($0).localizedStandardCompare(audioApplicationName($1))
            return order == .orderedSame ? $0 < $1 : order == .orderedAscending
        }
    }

    func audioApplicationName(_ id: String) -> String {
        if let audio = audioApplications.first(where: { $0.id == id }) { return audio.name }
        guard let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: id) else { return id }
        return url.deletingPathExtension().lastPathComponent
    }

    func audioApplicationTitle(_ id: String) -> String {
        let name = audioApplicationName(id)
        return audioApplications.contains(where: { $0.id == id }) ? name : name + " · не запущено"
    }

    func canToggleAudioApplication(_ id: String) -> Bool {
        guard audioCaptureSupported, !audioSourceChanging else { return false }
        let selected = selectedAudioApplicationIDs
        if selected.contains(id) { return !dictating || selected.count > 1 }
        return audioApplications.contains(where: { $0.id == id })
    }

    func toggleAudioApplication(_ id: String) {
        guard canToggleAudioApplication(id) else { return }
        var ids = selectedAudioApplicationIDs
        if !ids.insert(id).inserted { ids.remove(id) }
        onChangeAudioSource(.applications(ids.sorted()))
    }
}

@MainActor
final class SourceSelectionMenu: NSMenu, NSMenuDelegate {
    private enum Action {
        case microphone(String?)
        case source(LiveAudioSource)
        case application(String)
    }

    private weak var studio: StudioState?
    private let showsControlTitle: Bool

    static func make(state: StudioState) -> NSMenu {
        SourceSelectionMenu(state: state)
    }

    fileprivate init(state: StudioState, showsControlTitle: Bool = false) {
        studio = state
        self.showsControlTitle = showsControlTitle
        super.init(title: "Источник звука")
        autoenablesItems = false
        delegate = self
        populate(state)
    }

    @available(*, unavailable)
    required init(coder: NSCoder) { fatalError("Use SourceSelectionMenu.make(state:)") }

    func menuNeedsUpdate(_ menu: NSMenu) {
        guard let studio else { return }
        studio.onRefreshMicrophones()
        studio.onRefreshAudioApplications()
        studio.refreshSystemAudioOutput()
        populate(studio)
    }

    private func populate(_ state: StudioState) {
        let controlTitle = showsControlTitle ? items.first ?? NSMenuItem() : nil
        removeAllItems()
        // NSPopUpButton in pull-down mode reserves its first item for the closed control.
        if let controlTitle {
            controlTitle.title = state.audioSourceTitle
            controlTitle.image = NSImage(systemSymbolName: state.audioSourceSymbol, accessibilityDescription: nil)
            addItem(controlTitle)
        }
        let ready = !state.audioSourceChanging
        let usingMic = state.audioSource == .microphone
        addItem(.sectionHeader(title: "Микрофон"))
        let systemMic = item("Системный микрофон", action: .microphone(nil),
                             selected: usingMic && state.microphoneID == nil, enabled: ready)
        if let name = AVCaptureDevice.default(for: .audio)?.localizedName {
            if #available(macOS 14.4, *) { systemMic.subtitle = name }
            else { systemMic.title += " · " + name }
        }
        addItem(systemMic)
        for device in state.microphones {
            addItem(item(device.name, action: .microphone(device.id),
                         selected: usingMic && state.microphoneID == device.id, enabled: ready))
        }
        addItem(.separator())
        let system = item(state.systemAudioTitle, action: .source(.system), selected: state.audioSource == .system,
                          enabled: ready && state.audioCaptureSupported)
        system.toolTip = SystemAudioOutputDevice.playbackDescription
        addItem(system)

        let apps = NSMenu(title: "Приложения")
        apps.autoenablesItems = false
        let selected = state.selectedAudioApplicationIDs
        let usingApps: Bool
        if case .applications = state.audioSource { usingApps = true } else { usingApps = false }
        let sorted = state.audioApplicationChoices
        if !usingApps && !state.preferredAudioApplications.isEmpty {
            let hasRunning = state.audioApplications.contains { state.preferredAudioApplications.contains($0.id) }
            apps.addItem(item("Включить сохраненный выбор", action: .source(.applications(state.preferredAudioApplications)),
                              enabled: ready && state.audioCaptureSupported && hasRunning))
            apps.addItem(.separator())
        }
        for id in sorted {
            apps.addItem(item(state.audioApplicationTitle(id), action: .application(id),
                              selected: selected.contains(id), enabled: state.canToggleAudioApplication(id)))
        }
        if !state.audioCaptureSupported {
            apps.addItem(item("Захват звука приложений недоступен", enabled: false))
        } else if sorted.isEmpty {
            apps.addItem(item("Нет запущенных приложений", enabled: false))
        }
        let appsItem = NSMenuItem(title: "Приложения", action: nil, keyEquivalent: "")
        appsItem.submenu = apps
        appsItem.state = usingApps ? .on : .off
        addItem(appsItem)
        if let status = state.audioSelectionStatus {
            addItem(.separator())
            addItem(item(status, enabled: false))
        }
    }

    private func item(_ title: String, action: Action? = nil, selected: Bool = false, enabled: Bool) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action == nil ? nil : #selector(choose(_:)), keyEquivalent: "")
        item.target = self
        item.representedObject = action
        item.state = selected ? .on : .off
        item.isEnabled = enabled
        return item
    }

    @objc private func choose(_ item: NSMenuItem) {
        guard let studio, let action = item.representedObject as? Action, !studio.audioSourceChanging else { return }
        switch action {
        case .microphone(let id): studio.onSelectAudioMicrophone(id)
        case .source(let source): studio.onChangeAudioSource(source)
        case .application(let id): studio.toggleAudioApplication(id)
        }
    }
}

@MainActor
struct AudioSourcePicker: View {
    @ObservedObject var state: StudioState
    var compact = false
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency

    var body: some View {
        AudioSourcePopup(state: state, inHeader: compact)
            .padding(.horizontal, compact ? 7 : 9)
            .frame(height: 30)
            .background {
                if #available(macOS 26, *), !reduceTransparency {
                    Capsule().fill(.clear).glassEffect(.regular.interactive(), in: Capsule())
                } else {
                    Capsule().fill(Color(nsColor: .controlBackgroundColor))
                }
            }
            .glassRim()
            .help(state.audioSourceHelp)
            .onAppear {
                state.onRefreshAudioApplications()
                state.refreshSystemAudioOutput()
            }
    }
}

@MainActor
private struct AudioSourcePopup: NSViewRepresentable {
    let state: StudioState
    let inHeader: Bool

    func makeNSView(context: Context) -> NSPopUpButton {
        let button = NSPopUpButton(frame: .zero, pullsDown: true)
        button.isBordered = false
        button.controlSize = .small
        button.font = .systemFont(ofSize: 12, weight: .medium)
        button.imagePosition = .imageLeft
        button.cell?.lineBreakMode = .byTruncatingTail
        button.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        button.menu = SourceSelectionMenu(state: state, showsControlTitle: true)
        button.setAccessibilityLabel("Источник звука")
        button.setAccessibilityIdentifier(inHeader ? "fari.header.source" : "fari.settings.source")
        return button
    }

    func updateNSView(_ button: NSPopUpButton, context: Context) {
        let title = state.audioSourceTitle
        guard let item = button.menu?.item(at: 0) else { return }
        item.title = title
        item.image = NSImage(systemSymbolName: state.audioSourceSymbol, accessibilityDescription: nil)
        button.synchronizeTitleAndSelectedItem()
        button.setAccessibilityValue(title)
        button.toolTip = state.audioSourceHelp
    }

    func sizeThatFits(_ proposal: ProposedViewSize, nsView button: NSPopUpButton, context: Context) -> CGSize? {
        let natural = button.intrinsicContentSize
        return CGSize(width: min(proposal.width ?? natural.width, natural.width), height: natural.height)
    }
}

@MainActor
struct AudioApplicationSourceList: View {
    @ObservedObject var state: StudioState
    @StateObject private var search = AudioApplicationSearch()

    var body: some View {
        let choices = state.audioApplicationChoices
        let query = search.text.trimmingCharacters(in: .whitespacesAndNewlines)
        let selected = state.selectedAudioApplicationIDs
        let matches = choices.filter { query.isEmpty || state.audioApplicationName($0).localizedStandardContains(query) }
        let selectedMatches = matches.filter { selected.contains($0) }
        let unselectedMatches = matches.filter { !selected.contains($0) }
        if !choices.isEmpty {
            VStack(alignment: .leading, spacing: 8) {
                if choices.count > 7 || !search.text.isEmpty {
                    AudioApplicationSearchField(text: $search.text)
                        .frame(height: 25)
                }
                if matches.isEmpty {
                    Text("Нет совпадений")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, minHeight: 34, alignment: .leading)
                } else {
                    ScrollViewReader { reader in
                        ScrollView {
                            VStack(alignment: .leading, spacing: 0) {
                                Color.clear.frame(height: 0).id("source-apps-top")
                                ForEach(selectedMatches + unselectedMatches, id: \.self) { id in
                                    if id == selectedMatches.first {
                                        sectionLabel("Выбрано")
                                    } else if !selectedMatches.isEmpty && id == unselectedMatches.first {
                                        sectionLabel("Другие приложения")
                                            .padding(.top, 4)
                                    }
                                    applicationRow(id)
                                }
                            }
                        }
                        .scrollBounceBehavior(.basedOnSize)
                        .frame(height: listHeight(count: matches.count, selected: selectedMatches.count))
                        .onChange(of: search.text) { reader.scrollTo("source-apps-top", anchor: .top) }
                    }
                    .accessibilityLabel("Приложения для захвата звука")
                }
                if !query.isEmpty && selectedMatches.count < selected.count {
                    Button("Показать выбранные (\(selected.count))") {
                        search.text = ""
                    }
                    .buttonStyle(.link)
                    .font(.callout)
                }
            }
        }
    }

    private func listHeight(count: Int, selected: Int) -> CGFloat {
        let headers = selected == 0 ? 0 : (selected == count ? 18 : 40)
        return min(168, CGFloat(count * 27 + headers))
    }

    private func sectionLabel(_ title: String) -> some View {
        Text(title)
            .font(.caption.weight(.medium))
            .foregroundStyle(.secondary)
            .frame(height: 18, alignment: .center)
            .accessibilityAddTraits(.isHeader)
    }

    private func applicationRow(_ id: String) -> some View {
        let title = state.audioApplicationTitle(id)
        return Toggle(isOn: Binding(
            get: { state.selectedAudioApplicationIDs.contains(id) },
            set: { checked in
                if checked != state.selectedAudioApplicationIDs.contains(id) {
                    state.toggleAudioApplication(id)
                }
            }
        )) {
            Text(title)
                .lineLimit(1)
                .truncationMode(.tail)
        }
        .toggleStyle(.checkbox)
        .disabled(!state.canToggleAudioApplication(id))
        .frame(maxWidth: .infinity, minHeight: 27, alignment: .leading)
        .help(title + " · " + id)
        .accessibilityLabel(title)
    }
}

@MainActor
private final class AudioApplicationSearch: ObservableObject {
    @Published var text = ""
}

private struct AudioApplicationSearchField: NSViewRepresentable {
    @Binding var text: String

    func makeCoordinator() -> Coordinator { Coordinator(text: $text) }

    func makeNSView(context: Context) -> NSSearchField {
        let field = NSSearchField()
        field.placeholderString = "Найти приложение"
        field.controlSize = .small
        field.sendsWholeSearchString = false
        field.sendsSearchStringImmediately = true
        field.delegate = context.coordinator
        field.target = context.coordinator
        field.action = #selector(Coordinator.updateFromField(_:))
        field.setAccessibilityLabel("Поиск приложений")
        return field
    }

    func updateNSView(_ field: NSSearchField, context: Context) {
        context.coordinator.text = $text
        if field.stringValue != text { field.stringValue = text }
    }

    final class Coordinator: NSObject, NSSearchFieldDelegate {
        var text: Binding<String>

        init(text: Binding<String>) { self.text = text }

        func controlTextDidChange(_ notification: Notification) {
            if let field = notification.object as? NSSearchField { updateFromField(field) }
        }

        @objc func updateFromField(_ field: NSSearchField) {
            if text.wrappedValue != field.stringValue { text.wrappedValue = field.stringValue }
        }
    }
}
