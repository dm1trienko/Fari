import AppKit

@MainActor
final class ShortcutRecorder {
    private var monitor: Any?
    private var windowObserver: NSObjectProtocol?
    private var pending: DictationShortcut?
    private var keysDown = Set<UInt16>()
    private var onChoose: ((DictationShortcut) -> Void)?
    private var onCancel: (() -> Void)?
    private var onError: ((String) -> Void)?

    func start(onChoose: @escaping (DictationShortcut) -> Void, onCancel: @escaping () -> Void,
               onError: @escaping (String) -> Void) {
        stop()
        guard let window = NSApp.keyWindow, NSApp.isActive else {
            onCancel()
            return
        }
        self.onChoose = onChoose
        self.onCancel = onCancel
        self.onError = onError
        windowObserver = NotificationCenter.default.addObserver(forName: NSWindow.didResignKeyNotification,
                                                                object: window, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.cancel() }
        }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp, .flagsChanged]) { [weak self] event in
            guard let self else { return event }
            return self.handle(event) ? nil : event
        }
    }

    func stop() {
        if let monitor { NSEvent.removeMonitor(monitor) }
        if let windowObserver { NotificationCenter.default.removeObserver(windowObserver) }
        monitor = nil
        windowObserver = nil
        pending = nil
        keysDown.removeAll()
        onChoose = nil
        onCancel = nil
        onError = nil
    }

    private func cancel() {
        let callback = onCancel
        stop()
        callback?()
    }

    private func choose(_ shortcut: DictationShortcut) {
        let callback = onChoose
        stop()
        callback?(shortcut)
    }

    private func handle(_ event: NSEvent) -> Bool {
        let key = event.keyCode
        switch event.type {
        case .keyDown:
            if key == 53 { cancel(); return true }
            guard !event.isARepeat else { return true }
            keysDown.insert(key)
            if keysDown.count == 1, let combination = DictationShortcut.combination(event) {
                pending = combination
            } else {
                pending = nil
                onError?("Удерживай ⌃, ⌥ или ⌘ вместе с одной клавишей.")
            }
        case .keyUp:
            keysDown.remove(key)
            if let pending, pending.kind == .combination, key == pending.key {
                choose(pending)
            }
        case .flagsChanged:
            guard let flags = event.cgEvent?.flags else { return false }
            let modifiers = flags.intersection(DictationShortcut.modifiersMask)
            if let pending, pending.kind == .combination {
                // A chord can end by releasing its modifier before its letter.
                if !modifiers.contains(CGEventFlags(rawValue: pending.modifiers)) {
                    choose(pending)
                } else if modifiers.rawValue != pending.modifiers {
                    self.pending = nil
                    onError?("Сначала зажми модификаторы, затем нажми клавишу.")
                }
                return true
            }
            guard key == DictationShortcut.rightOption.key || key == DictationShortcut.leftOption.key,
                  keysDown.isEmpty else {
                pending = nil
                return true
            }
            if DictationShortcut.optionIsDown(key, flags: flags) {
                let bothOptions = flags.rawValue & 0x60 == 0x60
                if modifiers == [.maskAlternate], !bothOptions, pending == nil {
                    pending = key == DictationShortcut.rightOption.key ? .rightOption : .leftOption
                } else {
                    pending = nil
                }
            } else if let pending, pending.key == key, modifiers.isEmpty {
                choose(pending)
            } else {
                pending = nil
            }
        default:
            return false
        }
        return true
    }
}
