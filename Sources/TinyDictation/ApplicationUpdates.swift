import AppKit
import Combine
import SwiftUI
#if canImport(Sparkle)
import Sparkle
#endif

/// Created by the GUI delegate only. Local builds keep their own signing identity and permissions.
@MainActor
final class ApplicationUpdates: NSObject, ObservableObject, NSMenuItemValidation {
    static let publicBundleID = "local.eremey.fari"
    private static let releases = URL(string: "https://github.com/dm1trienko/Fari/releases")!
    private static let latestRelease = URL(string: "https://api.github.com/repos/dm1trienko/Fari/releases/latest")!

    let version: String
    @Published private(set) var automaticChecks: Bool?
    @Published private(set) var canCheck = true
    @Published private(set) var availableVersion: String?
    private weak var studio: StudioState?
    private var subscriptions = Set<AnyCancellable>()
    #if canImport(Sparkle)
    private var controller: SPUStandardUpdaterController?
    private var resumeInstallation: (() -> Void)?
    #endif

    init(studio: StudioState) {
        self.studio = studio
        version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "—"
        super.init()
        #if canImport(Sparkle)
        guard Bundle.main.bundleIdentifier == Self.publicBundleID else { return }
        let controller = SPUStandardUpdaterController(startingUpdater: false, updaterDelegate: self, userDriverDelegate: self)
        self.controller = controller
        controller.startUpdater()
        controller.updater.publisher(for: \.automaticallyChecksForUpdates)
            .sink { [weak self] value in self?.automaticChecks = value }.store(in: &subscriptions)
        controller.updater.publisher(for: \.canCheckForUpdates)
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

    private var checkTitle: String {
        availableVersion.map { "Доступна Fari \($0)…" } ?? "Проверить обновления…"
    }

    func menuItem() -> NSMenuItem {
        let item = NSMenuItem(title: checkTitle, action: #selector(check(_:)), keyEquivalent: "")
        item.target = self
        return item
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        menuItem.title = checkTitle
        return canCheck
    }

    func setAutomaticChecks(_ value: Bool) {
        #if canImport(Sparkle)
        controller?.updater.automaticallyChecksForUpdates = value
        #endif
    }

    @objc func check(_ sender: Any?) {
        guard canCheck else { return }
        #if canImport(Sparkle)
        if let controller {
            controller.checkForUpdates(sender)
            return
        }
        #endif
        canCheck = false
        Task {
            defer { canCheck = true }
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
                if newer {
                    notify("Доступна Fari \(tag)", "Установлена локальная версия \(version). Описание новой версии доступно на GitHub.", offerReleases: true)
                } else {
                    notify("Установлена актуальная версия", "Локальная версия \(version). Последний выпуск на GitHub: \(tag).", offerReleases: false)
                }
            } catch {
                notify("Не удалось проверить обновления", "Проверь подключение или открой выпуски Fari на GitHub.", offerReleases: true)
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

    private func notify(_ title: String, _ details: String, offerReleases: Bool) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = details
        alert.addButton(withTitle: "Готово")
        if offerReleases { alert.addButton(withTitle: "Открыть выпуски") }
        NSApp.activate(ignoringOtherApps: true)
        if alert.runModal() == .alertSecondButtonReturn { NSWorkspace.shared.open(Self.releases) }
    }

    #if canImport(Sparkle)
    private var isWorking: Bool {
        guard let studio else { return false }
        return studio.dictating || studio.fileBusy || studio.installingModel != nil || studio.removingModel != nil
    }
    #endif
}

#if canImport(Sparkle)
extension ApplicationUpdates: SPUUpdaterDelegate, @preconcurrency SPUStandardUserDriverDelegate {
    var supportsGentleScheduledUpdateReminders: Bool { true }

    func standardUserDriverShouldHandleShowingScheduledUpdate(_ update: SUAppcastItem, andInImmediateFocus immediateFocus: Bool) -> Bool {
        immediateFocus && !isWorking && NSApp.activationPolicy() == .regular
    }

    func standardUserDriverWillHandleShowingUpdate(_ handleShowingUpdate: Bool, forUpdate update: SUAppcastItem, state: SPUUserUpdateState) {
        if !handleShowingUpdate { availableVersion = update.displayVersionString }
    }

    func standardUserDriverWillFinishUpdateSession() { availableVersion = nil }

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
        HStack(spacing: 12) {
            Text("Fari " + updates.version).foregroundStyle(.secondary)
            Spacer()
            if let automatic = updates.automaticChecks {
                Toggle("Проверять автоматически", isOn: Binding(get: { automatic }, set: { updates.setAutomaticChecks($0) }))
                    .controlSize(.small)
            }
            Button(updates.availableVersion.map { "Доступна Fari \($0)" } ?? "Проверить обновления…") { updates.check(nil) }
                .dictationButton()
                .disabled(!updates.canCheck)
        }
        .font(.system(size: 12))
    }
}
