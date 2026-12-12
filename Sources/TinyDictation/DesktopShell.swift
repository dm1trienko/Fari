import AppKit
import SwiftUI

@MainActor
final class DesktopShell: NSObject, NSWindowDelegate, NSMenuDelegate {
    private let state: StudioState
    private let appName = Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String
        ?? Bundle.main.object(forInfoDictionaryKey: "CFBundleName") as? String
        ?? "Диктовка"
    private var statusItem: NSStatusItem?
    private var installedMainMenu = false
    private(set) var window: NSWindow?
    var onStudioClose: (() -> Void)?
    var onMenuNeeded: (() -> NSMenu)?
    var onStatusIcon: (() -> (symbol: String, tip: String))?

    init(state: StudioState) {
        self.state = state
        super.init()
    }

    func setPlacement(_ placement: AppPlacement) {
        if !installedMainMenu {
            installMainMenu()
            installedMainMenu = true
        }
        let wantsDock = placement == .dock || placement == .both
        let wantsStatus = placement == .menuBar || placement == .both
        // Keep a reachable entry while macOS changes the Dock registration.
        if wantsStatus { ensureStatusItem() }
        let policy: NSApplication.ActivationPolicy = wantsDock ? .regular : .accessory
        if NSApp.activationPolicy() != policy { NSApp.setActivationPolicy(policy) }
        if !wantsStatus, NSApp.activationPolicy() == .regular, let statusItem {
            NSStatusBar.system.removeStatusItem(statusItem)
            self.statusItem = nil
        } else if !wantsStatus, NSApp.activationPolicy() != .regular {
            ensureStatusItem()
        }
        refreshMenu()
    }

    private func ensureStatusItem() {
        guard statusItem == nil else { return }
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem?.button?.setAccessibilityLabel(appName)
        let menu = NSMenu(title: appName)
        menu.delegate = self
        statusItem?.menu = menu
    }

    func refreshMenu() {
        guard let statusItem else { return }
        let icon = onStatusIcon?() ?? (symbol: "waveform", tip: appName)
        let image = NSImage(systemSymbolName: icon.symbol, accessibilityDescription: appName)
        image?.isTemplate = true
        statusItem.button?.image = image
        statusItem.button?.toolTip = icon.tip
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        guard menu === statusItem?.menu, let latest = onMenuNeeded?() else { return }
        let items = latest.items
        latest.removeAllItems()
        menu.items = items
    }

    func show(_ page: StudioPage) {
        state.page = page
        if window == nil { makeWindow() }
        guard let window else { return }
        if NSApp.isHidden { NSApp.unhide(nil) }
        if window.isMiniaturized { window.deminiaturize(nil) }
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    private func makeWindow() {
        let rect = NSRect(x: 0, y: 0, width: 820, height: 640)
        let window = NSWindow(contentRect: rect,
                              styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
                              backing: .buffered, defer: false)
        window.title = appName
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.titlebarSeparatorStyle = .none
        window.isReleasedWhenClosed = false
        window.delegate = self
        let hosting = NSHostingController(rootView: StudioView(state: state))
        hosting.sizingOptions = []
        window.contentViewController = hosting
        window.contentMinSize = NSSize(width: 700, height: 550)
        window.setContentSize(rect.size)
        window.center()
        window.setFrameAutosaveName("TinyDictationStudio")
        self.window = window
    }

    func windowWillClose(_ notification: Notification) {
        if state.timecodesTarget != nil { state.showTimecodes(nil) }
        onStudioClose?()
    }

    @objc private func showFiles() { show(.files) }
    @objc private func showHistory() { show(.history) }
    @objc private func showSettings() { show(.settings) }
    @objc private func openAudio() {
        show(.files)
        state.onChooseFile()
    }

    private func command(_ title: String, _ selector: Selector, _ key: String = "", target: AnyObject? = nil) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: selector, keyEquivalent: key)
        item.target = target
        return item
    }

    private func installMainMenu() {
        let main = NSMenu()
        func section(_ title: String) -> NSMenu {
            let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
            let menu = NSMenu(title: title)
            item.submenu = menu
            main.addItem(item)
            return menu
        }
        let app = section(appName)
        app.addItem(command("О приложении \(appName)", #selector(NSApplication.orderFrontStandardAboutPanel(_:)), target: NSApp))
        if let updates = state.updates { app.addItem(updates.menuItem()) }
        app.addItem(.separator())
        app.addItem(command("Настройки…", #selector(showSettings), ",", target: self))
        app.addItem(.separator())
        app.addItem(command("Скрыть \(appName)", #selector(NSApplication.hide(_:)), "h", target: NSApp))
        app.addItem(command("Выйти из \(appName)", #selector(NSApplication.terminate(_:)), "q", target: NSApp))
        let file = section("Файл")
        file.addItem(command("Открыть \(appName)", #selector(showFiles), "n", target: self))
        file.addItem(command("Открыть аудио или видео…", #selector(openAudio), "o", target: self))
        let history = command("История", #selector(showHistory), "h", target: self)
        history.keyEquivalentModifierMask = [.command, .shift]
        file.addItem(history)
        file.addItem(.separator())
        file.addItem(command("Закрыть окно", #selector(NSWindow.performClose(_:)), "w"))
        let edit = section("Правка")
        edit.addItem(command("Отменить", Selector(("undo:")), "z"))
        let redo = command("Повторить", Selector(("redo:")), "z")
        redo.keyEquivalentModifierMask = [.command, .shift]
        edit.addItem(redo)
        edit.addItem(.separator())
        edit.addItem(command("Вырезать", #selector(NSText.cut(_:)), "x"))
        edit.addItem(command("Скопировать", #selector(NSText.copy(_:)), "c"))
        edit.addItem(command("Вставить", #selector(NSText.paste(_:)), "v"))
        edit.addItem(command("Выделить все", #selector(NSText.selectAll(_:)), "a"))
        let windows = section("Окно")
        windows.addItem(command("Свернуть", #selector(NSWindow.performMiniaturize(_:)), "m"))
        windows.addItem(command("Изменить размер", #selector(NSWindow.performZoom(_:))))
        windows.addItem(command("Показать все окна", #selector(NSApplication.arrangeInFront(_:)), target: NSApp))
        NSApp.windowsMenu = windows
        NSApp.mainMenu = main
    }
}
