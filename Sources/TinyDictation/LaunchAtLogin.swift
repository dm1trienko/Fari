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

    func refresh() {
        let current = service.status
        if status != current {
            status = current
            error = nil
        }
    }

    func setEnabled(_ enabled: Bool) {
        refresh()
        guard enabled ? status == .notRegistered : status == .enabled || status == .requiresApproval else { return }
        error = nil
        do {
            if enabled { try service.register() }
            else { try service.unregister() }
            refresh()
        } catch {
            refresh()
            if enabled ? status != .enabled && status != .requiresApproval : status != .notRegistered {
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
            Toggle("Запускать при входе в macOS", isOn: Binding(
                get: { loginItem.enabled },
                set: { loginItem.setEnabled($0) }
            ))
            .toggleStyle(.switch)
            .controlSize(.small)
            .disabled(loginItem.status != .enabled && loginItem.status != .notRegistered)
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
            } else if loginItem.status == .notFound {
                Text("macOS не нашла приложение для запуска при входе.")
                    .foregroundStyle(.secondary)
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
