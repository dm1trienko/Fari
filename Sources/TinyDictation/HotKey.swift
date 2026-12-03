import AppKit
import CoreGraphics
import Foundation

enum DictationActivationMode: String, CaseIterable {
    case hold, toggle

    static let preferenceKey = "dictationActivationMode"
    var title: String { self == .hold ? "Удерживать" : "Нажимать" }
    var finishHint: String { self == .hold ? "Отпустите" : "Нажмите снова" }
}

struct DictationShortcut: Codable, Equatable {
    enum Kind: String, Codable { case option, combination }

    let kind: Kind
    let key: CGKeyCode
    let modifiers: UInt64
    let keyTitle: String

    static let rightOption = DictationShortcut(kind: .option, key: 61, modifiers: 0, keyTitle: "Правый ⌥")
    static let leftOption = DictationShortcut(kind: .option, key: 58, modifiers: 0, keyTitle: "Левый ⌥")
    static let modifiersMask: CGEventFlags = [.maskCommand, .maskControl, .maskShift, .maskAlternate]

    var title: String {
        guard kind == .combination else { return keyTitle }
        let flags = CGEventFlags(rawValue: modifiers)
        let prefixes: [(CGEventFlags, String)] = [(.maskControl, "⌃"), (.maskAlternate, "⌥"),
                                                  (.maskShift, "⇧"), (.maskCommand, "⌘")]
        return prefixes.compactMap { flags.contains($0.0) ? $0.1 : nil }.joined() + keyTitle
    }

    static func combination(_ event: NSEvent) -> Self? {
        guard let source = event.cgEvent else { return nil }
        let flags = source.flags.intersection(modifiersMask)
        guard !flags.intersection([.maskCommand, .maskControl, .maskAlternate]).isEmpty else { return nil }
        let special: [UInt16: String] = [36: "↩", 48: "⇥", 49: "Пробел", 51: "⌫", 76: "⌤",
                                        115: "↖", 116: "⇞", 117: "⌦", 119: "↘", 121: "⇟",
                                        123: "←", 124: "→", 125: "↓", 126: "↑",
                                        122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6",
                                        98: "F7", 100: "F8", 101: "F9", 109: "F10", 103: "F11", 111: "F12"]
        let keyText = special[event.keyCode] ?? event.charactersIgnoringModifiers?.uppercased()
        guard let keyText, !keyText.isEmpty else { return nil }
        return DictationShortcut(kind: .combination, key: event.keyCode, modifiers: flags.rawValue, keyTitle: keyText)
    }

    static func optionIsDown(_ key: CGKeyCode, flags: CGEventFlags) -> Bool {
        // IOKit’s device-side bits separate the two Option keys when both are held.
        let own: UInt64 = key == rightOption.key ? 0x40 : 0x20
        let other: UInt64 = key == rightOption.key ? 0x20 : 0x40
        return flags.rawValue & own != 0 || (flags.contains(.maskAlternate) && flags.rawValue & other == 0)
    }
}

final class GlobalDictationHotKey {
    enum Action { case pressed, released, toggled, cancelled, interrupted }

    var shortcut = DictationShortcut.rightOption
    var activationMode = DictationActivationMode.hold
    var onAction: ((Action) -> Void)?
    var isDictating: () -> Bool = { false }
    var isInstalled: Bool { port != nil }
    private var port: CFMachPort?
    private var source: CFRunLoopSource?
    private var tracking = false
    private var optionDown = false
    private var consumedKey: CGKeyCode?
    private var consumedEscape = false
    private var downKeys = Set<CGKeyCode>()
    private var pendingToggles = 0
    private var generation: UInt64 = 0

    @discardableResult
    func start() -> Bool {
        if port != nil { return true }
        let events: [CGEventType] = [.flagsChanged, .keyDown, .keyUp]
        let mask: CGEventMask = events.reduce(0) { $0 | (CGEventMask(1) << $1.rawValue) }
        let reference = Unmanaged.passUnretained(self).toOpaque()
        guard let tap = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap,
                                          eventsOfInterest: mask, callback: { _, type, event, context in
            if let context,
               Unmanaged<GlobalDictationHotKey>.fromOpaque(context).takeUnretainedValue().handle(type, event: event) {
                return nil
            }
            return Unmanaged.passUnretained(event)
        }, userInfo: reference) else { return false }
        guard let runLoopSource = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0) else {
            CFMachPortInvalidate(tap)
            return false
        }
        port = tap
        source = runLoopSource
        CFRunLoopAddSource(CFRunLoopGetMain(), runLoopSource, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        return true
    }

    func stop() {
        generation &+= 1
        if let source { CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes) }
        if let port { CFMachPortInvalidate(port) }
        source = nil
        port = nil
        resetPhysicalKeys()
    }

    private func resetPhysicalKeys() {
        tracking = false
        optionDown = false
        consumedKey = nil
        consumedEscape = false
        downKeys.removeAll()
        pendingToggles = 0
    }

    func handle(_ type: CGEventType, event: CGEvent) -> Bool {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            generation &+= 1
            resetPhysicalKeys()
            if isDictating() { notify(.interrupted) }
            if let port { CGEvent.tapEnable(tap: port, enable: true) }
            return false
        }
        let key = CGKeyCode(event.getIntegerValueField(.keyboardEventKeycode))
        let activeModifiers = event.flags.intersection(DictationShortcut.modifiersMask)
        if type == .keyDown { downKeys.insert(key) }
        if type == .keyUp { downKeys.remove(key) }
        // A latched recording remains cancellable after the shortcut is released.
        if key == 53 {
            if type == .keyUp && consumedEscape { consumedEscape = false; return true }
            if type == .keyDown && consumedEscape { return true }
            if type == .keyDown && activeModifiers.isEmpty &&
                event.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
                if isDictating() || pendingToggles > 0 {
                    tracking = false
                    consumedEscape = true
                    notify(.cancelled)
                    return true
                }
            }
        }
        if shortcut.kind == .option {
            handleOption(type, key: key, flags: event.flags, activeModifiers: activeModifiers)
            return false
        }
        if type == .keyUp && key == consumedKey {
            consumedKey = nil
            end(.released)
            return true
        }
        if type == .keyDown {
            if key == consumedKey { return true }
            if !tracking, downKeys.count == 1, key == shortcut.key, activeModifiers.rawValue == shortcut.modifiers,
               event.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
                consumedKey = key
                begin()
                return true
            }
            end(.cancelled)
        } else if type == .flagsChanged, activeModifiers.rawValue != shortcut.modifiers {
            let required = CGEventFlags(rawValue: shortcut.modifiers)
            end(activeModifiers.subtracting(required).isEmpty ? .released : .cancelled)
        }
        return false
    }

    private func handleOption(_ type: CGEventType, key: CGKeyCode, flags: CGEventFlags,
                              activeModifiers: CGEventFlags) {
        if type == .keyDown {
            end(.cancelled)
        } else if type == .flagsChanged {
            let bothOptionKeys = flags.rawValue & 0x60 == 0x60
            if key != shortcut.key {
                end(.cancelled)
            } else if DictationShortcut.optionIsDown(shortcut.key, flags: flags) {
                if !optionDown, downKeys.isEmpty, activeModifiers == [.maskAlternate],
                   !flags.contains(.maskSecondaryFn), !bothOptionKeys { begin() }
                optionDown = true
            } else {
                optionDown = false
                end(.released)
            }
        }
    }

    private func begin() {
        tracking = true
        if activationMode == .hold { notify(.pressed) }
    }

    private func end(_ action: Action) {
        guard tracking else { return }
        tracking = false
        if activationMode == .hold { notify(action) }
        else if action == .released { notify(.toggled) }
    }

    private func notify(_ action: Action) {
        // Audio and accessibility calls must not run inside the Core Graphics tap callback.
        let generation = self.generation
        if action == .toggled { pendingToggles += 1 }
        DispatchQueue.main.async { [weak self] in
            guard let self, self.generation == generation else { return }
            if action == .toggled { self.pendingToggles -= 1 }
            self.onAction?(action)
        }
    }
}
