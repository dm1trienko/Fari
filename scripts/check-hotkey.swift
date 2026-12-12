// swiftc Sources/TinyDictation/HotKey.swift scripts/check-hotkey.swift -o /tmp/fari-hotkey-check
import AppKit

// Feed the real tap handler isolated events. Nothing is posted to the user's keyboard.
@main
struct HotKeyCheck {
    static func main() {
        let listener = GlobalDictationHotKey()
        var actions: [GlobalDictationHotKey.Action] = []
        var active = false
        listener.isDictating = { active }
        listener.onAction = { action in
            actions.append(action)
            switch action {
            case .pressed: active = true
            case .released, .cancelled, .interrupted: active = false
            case .toggled: active.toggle()
            }
        }

        @discardableResult
        func send(_ type: CGEventType, _ key: CGKeyCode, _ flags: CGEventFlags = [], repeated: Bool = false) -> Bool {
            let event = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: type != .keyUp)!
            event.type = type
            event.flags = flags
            event.setIntegerValueField(.keyboardEventAutorepeat, value: repeated ? 1 : 0)
            return listener.handle(type, event: event)
        }
        func verify(_ name: String, _ expected: [GlobalDictationHotKey.Action], active expectedActive: Bool) {
            RunLoop.main.run(until: Date().addingTimeInterval(0.01))
            precondition(actions == expected && active == expectedActive, "\(name): \(actions), active=\(active)")
            actions.removeAll()
            print("ok", name)
        }
        let right = CGEventFlags(rawValue: CGEventFlags.maskAlternate.rawValue | 0x40)
        let left = CGEventFlags(rawValue: CGEventFlags.maskAlternate.rawValue | 0x20)
        let both = CGEventFlags(rawValue: right.rawValue | left.rawValue)
        func tapOption() {
            precondition(!send(.flagsChanged, 61, right))
            precondition(!send(.flagsChanged, 61))
        }

        precondition(listener.activationMode == .hold && listener.shortcut == .rightOption)
        send(.flagsChanged, 61, right)
        verify("default right Option starts on down", [.pressed], active: true)
        send(.flagsChanged, 61)
        verify("hold finishes on release", [.released], active: false)
        send(.flagsChanged, 61, right)
        precondition(!send(.keyDown, 14, right))
        send(.keyUp, 14, right)
        send(.flagsChanged, 61)
        verify("hold yields to Option+E", [.pressed, .cancelled], active: false)

        listener.activationMode = .toggle
        send(.flagsChanged, 61, right)
        verify("single touch waits for clean release", [], active: false)
        send(.flagsChanged, 61, right)
        send(.flagsChanged, 61)
        verify("one tap latches through release", [.toggled], active: true)
        send(.flagsChanged, 61, right)
        precondition(!send(.keyDown, 14, right))
        send(.keyUp, 14, right)
        send(.flagsChanged, 61)
        verify("normal Option chord leaves latched recording alone", [], active: true)
        tapOption()
        verify("second tap finishes", [.toggled], active: false)
        send(.flagsChanged, 58, left)
        send(.flagsChanged, 61, both)
        send(.flagsChanged, 58, right)
        send(.flagsChanged, 61)
        send(.keyDown, 14)
        tapOption()
        send(.keyUp, 14)
        verify("both Options and Option over a held letter are ignored", [], active: false)

        tapOption()
        precondition(send(.keyDown, 53))
        precondition(send(.keyDown, 53, repeated: true))
        precondition(send(.keyUp, 53))
        verify("Escape immediately following toggle cancels and is consumed", [.toggled, .cancelled], active: false)
        precondition(!send(.keyDown, 53))
        precondition(!send(.keyUp, 53))
        verify("idle Escape goes to foreground app", [], active: false)

        let control: CGEventFlags = .maskControl
        listener.shortcut = .init(kind: .combination, key: 49, modifiers: control.rawValue, keyTitle: "Пробел")
        precondition(!send(.keyDown, 49, control, repeated: true))
        send(.keyUp, 49, control)
        precondition(send(.keyDown, 49, control))
        precondition(send(.keyDown, 49, control, repeated: true))
        precondition(send(.keyUp, 49, control))
        verify("custom chord ignores repeat and latches once", [.toggled], active: true)
        precondition(send(.keyDown, 49, control))
        precondition(!send(.keyDown, 0, control))
        send(.keyUp, 0, control)
        precondition(send(.keyUp, 49, control))
        verify("additional chord key leaves recording active", [], active: true)
        precondition(send(.keyDown, 49, control))
        send(.flagsChanged, 59)
        precondition(send(.keyUp, 49))
        verify("modifier-first chord release finishes just once", [.toggled], active: false)
        listener.shortcut = .init(kind: .combination, key: 123, modifiers: control.rawValue, keyTitle: "←")
        let arrowFlags = control.union(.maskSecondaryFn)
        precondition(send(.keyDown, 123, arrowFlags))
        precondition(send(.keyUp, 123, arrowFlags))
        verify("macOS function flag on an arrow shortcut remains supported", [.toggled], active: true)
        precondition(send(.keyDown, 53))
        precondition(send(.keyUp, 53))
        verify("Escape after a released custom chord cancels", [.cancelled], active: false)

        listener.shortcut = .rightOption
        tapOption()
        listener.stop()
        verify("stop discards pending actions on pause, mode change or sleep", [], active: false)
        tapOption()
        verify("tap after resume starts normally", [.toggled], active: true)
        send(.tapDisabledByTimeout, 0)
        verify("interrupted event tap preserves latched recording", [.interrupted], active: false)
        send(.flagsChanged, 61, right)
        send(.tapDisabledByUserInput, 0)
        send(.flagsChanged, 61)
        verify("interruption cannot finish a partial gesture", [], active: false)
    }
}
