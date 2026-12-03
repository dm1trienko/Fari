import AppKit
import CoreServices
import ServiceManagement
import SwiftUI

@MainActor
final class LaunchAtLogin: ObservableObject {
    private let service = SMAppService.mainApp
    @Published private(set) var status: SMAppService.Status = .notRegistered
    @Published private(set) var error: String?

    init() { refresh() }

    var enabled: Bool { status == .enabled }

    var canRegister: Bool {
        // A newly installed app may have no background item entry yet.
        status == .notRegistered || status == .notFound
    }

    func refresh() {
        let current = service.status
        if status != current {
            status = current
            error = nil
        }
    }

    func setEnabled(_ enabled: Bool) {
        refresh()
        guard enabled ? canRegister : status == .enabled || status == .requiresApproval else { return }
        error = nil
        do {
            if enabled { try service.register() }
            else { try service.unregister() }
            refresh()
        } catch {
            refresh()
            if enabled ? status != .enabled && status != .requiresApproval : !canRegister {
                self.error = "Не удалось изменить запуск: " + error.localizedDescription
            }
        }
    }

    func openSystemSettings() {
        SMAppService.openSystemSettingsLoginItems()
    }

    static func shouldShowStudio(event: NSAppleEventDescriptor?, status: SMAppService.Status) -> Bool {
        guard let event, event.eventClass == kCoreEventClass else {
            // A registered app can also start without a Launch Services event.
            // Wait for an explicit open or reopen in this case.
            return status != .enabled
        }
        switch event.eventID {
        case AEEventID(kAEOpenApplication):
            return event.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue != keyAELaunchedAsLogInItem
                && event.attributeDescriptor(forKeyword: keyAELaunchedAsLogInItem) == nil
                && event.paramDescriptor(forKeyword: keyAELaunchedAsLogInItem) == nil
        case AEEventID(kAEOpenDocuments), AEEventID(kAEReopenApplication):
            return true
        default:
            return status != .enabled
        }
    }
}

@MainActor
struct LaunchAtLoginControls: View {
    @StateObject private var loginItem = LaunchAtLogin()

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Toggle(isOn: Binding(get: { loginItem.enabled }, set: { loginItem.setEnabled($0) })) {
                Text("Запускать при входе в macOS")
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .toggleStyle(.switch)
            .controlSize(.small)
            .disabled(!loginItem.enabled && !loginItem.canRegister)
            .accessibilityLabel("Запускать при входе в macOS")
            .accessibilityIdentifier("fari.settings.launchAtLogin")

            if loginItem.status == .requiresApproval {
                Text("Разреши Fari запуск при входе в настройках macOS.")
                    .foregroundStyle(.secondary)
                HStack(spacing: 8) {
                    Button("Открыть настройки macOS", action: loginItem.openSystemSettings)
                        .dictationButton()
                        .accessibilityIdentifier("fari.settings.launchAtLogin.openSystemSettings")
                    Button("Отменить регистрацию") { loginItem.setEnabled(false) }
                        .buttonStyle(.link)
                        .accessibilityIdentifier("fari.settings.launchAtLogin.cancelRegistration")
                }
            }
            if let error = loginItem.error {
                Text(error)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .font(.system(size: 12))
        .frame(maxWidth: .infinity, alignment: .leading)
        .onAppear { loginItem.refresh() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            loginItem.refresh()
        }
    }
}
