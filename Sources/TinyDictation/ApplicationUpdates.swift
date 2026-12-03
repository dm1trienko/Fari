import AppKit
import Combine
import SwiftUI
#if canImport(Sparkle)
import Sparkle
#endif

/// Created by the GUI delegate only. Local builds keep their own signing identity and permissions.
@MainActor
final class ApplicationUpdates: NSObject, ObservableObject, NSMenuItemValidation {
    enum Status: Equatable {
        case idle, checking, current, available(String), failed(String, detail: String)
    }

    static let publicBundleID = "local.eremey.fari"
    private static let releases = URL(string: "https://github.com/dm1trienko/Fari/releases/latest")!
    private static let latestRelease = URL(string: "https://api.github.com/repos/dm1trienko/Fari/releases/latest")!

    let version: String
    @Published private(set) var automaticChecks: Bool?
    @Published private(set) var canCheck = true
    @Published private(set) var status = Status.idle
    private weak var studio: StudioState?
    private var subscriptions = Set<AnyCancellable>()
    #if canImport(Sparkle)
    private var updater: SPUUpdater?
    private var resumeInstallation: (() -> Void)?
    #endif

    init(studio: StudioState) {
        self.studio = studio
        version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "—"
        super.init()
        #if canImport(Sparkle)
        guard Bundle.main.bundleIdentifier == Self.publicBundleID else { return }
        let driver = QuietUpdateUserDriver(hostBundle: .main, delegate: self)
        let updater = SPUUpdater(hostBundle: .main, applicationBundle: .main, userDriver: driver, delegate: self)
        self.updater = updater
        do { try updater.start() }
        catch {
            status = .failed("Не удалось запустить обновления", detail: error.localizedDescription)
            canCheck = false
            return
        }
        updater.publisher(for: \.automaticallyChecksForUpdates)
            .sink { [weak self] value in self?.automaticChecks = value }.store(in: &subscriptions)
        updater.publisher(for: \.canCheckForUpdates)
            .sink { [weak self] value in self?.canCheck = value }.store(in: &subscriptions)

        Publishers.CombineLatest4(studio.$dictating, studio.$fileBusy, studio.$installingModel, studio.$removingModel)
            .map { $0 || $1 || $2 != nil || $3 != nil }.removeDuplicates()
            .receive(on: DispatchQueue.main).sink { [weak self] busy in
                guard !busy, let self, !self.isWorking, let resume = self.resumeInstallation else { return }
                self.resumeInstallation = nil
                resume()
            }.store(in: &subscriptions)
        #endif
    }

    var actionTitle: String {
        switch status {
        case .available: return Bundle.main.bundleIdentifier == Self.publicBundleID ? "Установить…" : "Открыть выпуск"
        case .failed: return "Повторить"
        case .idle, .checking, .current: return "Проверить"
        }
    }

    var statusText: String? {
        switch status {
        case .idle: return nil
        case .checking: return "Проверяю обновления…"
        case .current: return "Обновлений нет"
        case .available(let version): return "Доступна Fari \(version)"
        case .failed(let message, _): return message
        }
    }

    var statusHelp: String? {
        if case .failed(_, let detail) = status { return detail }
        return statusText
    }

    var menuTitle: String {
        switch status {
        case .idle: return "Проверить обновления…"
        case .checking: return "Проверяю обновления…"
        case .current: return "Обновлений нет · Проверить снова"
        case .available(let version): return "Fari \(version) · \(actionTitle)"
        case .failed: return "Ошибка обновления · Повторить"
        }
    }

    func menuItem() -> NSMenuItem {
        let item = NSMenuItem(title: menuTitle, action: #selector(check(_:)), keyEquivalent: "")
        item.target = self
        return item
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        menuItem.title = menuTitle
        menuItem.toolTip = statusHelp
        return canCheck && status != .checking
    }

    func setAutomaticChecks(_ value: Bool) {
        #if canImport(Sparkle)
        updater?.automaticallyChecksForUpdates = value
        #endif
    }

    @objc func check(_ sender: Any?) {
        guard canCheck, status != .checking else { return }
        #if canImport(Sparkle)
        if let updater {
            if case .available = status {
                updater.checkForUpdates()
            } else {
                status = .checking
                if !updater.sessionInProgress { updater.checkForUpdateInformation() }
            }
            return
        }
        #endif
        if case .available = status { NSWorkspace.shared.open(Self.releases); return }
        status = .checking
        Task {
            var request = URLRequest(url: Self.latestRelease, cachePolicy: .reloadRevalidatingCacheData, timeoutInterval: 15)
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            request.setValue("Fari/\(version)", forHTTPHeaderField: "User-Agent")
            do {
                let (data, response) = try await URLSession.shared.data(for: request)
                guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
                    throw URLError(.badServerResponse)
                }
                let release = try JSONDecoder().decode(GitHubRelease.self, from: data)
                let tag = release.tag_name.hasPrefix("v") ? String(release.tag_name.dropFirst()) : release.tag_name
                guard let newer = Self.isNewer(tag, than: version) else { throw URLError(.cannotParseResponse) }
                status = newer ? .available(tag) : .current
            } catch {
                status = .failed("Не удалось проверить выпуск на GitHub", detail: error.localizedDescription)
            }
        }
    }

    private struct GitHubRelease: Decodable { let tag_name: String }

    static func isNewer(_ latest: String, than installed: String) -> Bool? {
        func parts(_ value: String) -> [Int]? {
            let components = value.split(separator: ".", omittingEmptySubsequences: false)
            guard (1...3).contains(components.count) else { return nil }
            let values = components.compactMap { part -> Int? in
                guard !part.isEmpty, part.allSatisfy({ $0.isASCII && $0.isNumber }) else { return nil }
                return Int(part)
            }
            guard values.count == components.count else { return nil }
            return values + Array(repeating: 0, count: 3 - values.count)
        }
        guard let a = parts(latest), let b = parts(installed) else { return nil }
        return b.lexicographicallyPrecedes(a)
    }

    #if canImport(Sparkle)
    private var isWorking: Bool {
        guard let studio else { return false }
        return studio.dictating || studio.fileBusy || studio.installingModel != nil || studio.removingModel != nil
    }
    #endif
}

#if canImport(Sparkle)
/// Sparkle reports these outcomes through the updater delegate, including during an interactive install.
private final class QuietUpdateUserDriver: SPUStandardUserDriver {
    override func showUpdateNotFoundWithError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }
    override func showUpdaterError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }
}

extension ApplicationUpdates: SPUUpdaterDelegate, @preconcurrency SPUStandardUserDriverDelegate {
    var supportsGentleScheduledUpdateReminders: Bool { true }

    func standardUserDriverShouldHandleShowingScheduledUpdate(_ update: SUAppcastItem, andInImmediateFocus immediateFocus: Bool) -> Bool { false }

    func standardUserDriverWillHandleShowingUpdate(_ handleShowingUpdate: Bool, forUpdate update: SUAppcastItem, state: SPUUserUpdateState) {
        status = .available(update.displayVersionString)
    }

    func updater(_ updater: SPUUpdater, didFindValidUpdate item: SUAppcastItem) {
        status = .available(item.displayVersionString)
    }

    func updaterDidNotFindUpdate(_ updater: SPUUpdater, error: Error) { status = .current }

    func updater(_ updater: SPUUpdater, didFinishUpdateCycleFor updateCheck: SPUUpdateCheck, error: Error?) {
        guard let error = error as NSError? else {
            if status == .checking { status = .idle }
            return
        }
        if error.domain == SUSparkleErrorDomain {
            if error.code == SUError.noUpdateError.rawValue { status = .current; return }
            if error.code == SUError.installationCanceledError.rawValue { return }
        }
        let message: String
        switch error.code {
        case Int(SUError.signatureError.rawValue), Int(SUError.validationError.rawValue):
            message = "Не удалось проверить подпись обновления"
        case Int(SUError.appcastError.rawValue), Int(SUError.appcastParseError.rawValue):
            message = "Не удалось проверить список обновлений"
        default:
            message = updateCheck == .updateInformation ? "Не удалось проверить обновления" : "Не удалось завершить обновление"
        }
        status = .failed(message, detail: error.localizedDescription)
    }

    func updater(_ updater: SPUUpdater, userDidMake choice: SPUUserUpdateChoice, forUpdate item: SUAppcastItem, state: SPUUserUpdateState) {
        if choice == .skip { status = .idle }
    }

    func updater(_ updater: SPUUpdater, shouldPostponeRelaunchForUpdate item: SUAppcastItem,
                 untilInvokingBlock installHandler: @escaping () -> Void) -> Bool {
        guard isWorking else { return false }
        resumeInstallation = installHandler
        return true
    }
}
#endif

struct UpdatePreferencesRow: View {
    @ObservedObject var updates: ApplicationUpdates

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 8) {
                Text("Fari " + updates.version).foregroundStyle(.secondary)
                Spacer(minLength: 4)
                Button(updates.actionTitle) { updates.check(nil) }
                    .dictationButton()
                    .disabled(!updates.canCheck || updates.status == .checking)
                    .accessibilityLabel(updates.menuTitle)
            }
            if let automatic = updates.automaticChecks {
                HStack(spacing: 8) {
                    Text("Проверять автоматически")
                    Spacer(minLength: 4)
                    Toggle("Проверять автоматически", isOn: Binding(get: { automatic }, set: { updates.setAutomaticChecks($0) }))
                        .labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
            }
            if let text = updates.statusText {
                Text(text).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .help(updates.statusHelp ?? text)
            }
        }
        .font(.system(size: 12))
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}
