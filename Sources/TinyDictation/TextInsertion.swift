import AppKit
import ApplicationServices

struct TextDestination {
    let pid: pid_t
    let element: AXUIElement?

    static func focused() -> TextDestination? {
        guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier else { return nil }
        return TextDestination(pid: pid, element: focusedElement(pid: pid))
    }

    private static func focusedElement(pid: pid_t) -> AXUIElement? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.12)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXFocusedUIElementAttribute as CFString, &value) == .success,
              let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }

    var isSecure: Bool {
        guard let element else { return false }
        return Self.isSecureField(element)
    }

    fileprivate var isFrontmost: Bool {
        NSWorkspace.shared.frontmostApplication?.processIdentifier == pid
    }

    var isStillFocused: Bool {
        // An unknown or disappeared control isn't a safe target for a synthetic Paste.
        guard isFrontmost, let element, let current = Self.focusedElement(pid: pid),
              CFEqual(element, current), Self.canAcceptText(current) else { return false }
        return isFrontmost
    }

    private static func isSecureField(_ element: AXUIElement) -> Bool {
        AXUIElementSetMessagingTimeout(element, 0.12)
        return attribute(kAXSubroleAttribute, of: element) as? String == kAXSecureTextFieldSubrole
    }

    private static func canAcceptText(_ element: AXUIElement) -> Bool {
        AXUIElementSetMessagingTimeout(element, 0.12)
        let names = [kAXRoleAttribute, kAXSubroleAttribute, kAXEnabledAttribute, "AXReadOnly", "AXEditable"]
        var values: CFArray?
        let error = AXUIElementCopyMultipleAttributeValues(element, names as CFArray, [], &values)
        let attributes: [String: Any]
        if error == .success, let values = values as? [Any], values.count == names.count {
            attributes = Dictionary(uniqueKeysWithValues: zip(names, values))
        } else {
            attributes = Dictionary(uniqueKeysWithValues: names.compactMap { name in
                attribute(name, of: element).map { (name, $0) }
            })
        }
        guard attributes[kAXSubroleAttribute] as? String != kAXSecureTextFieldSubrole,
              attributes[kAXEnabledAttribute] as? Bool != false,
              attributes["AXReadOnly"] as? Bool != true else { return false }
        // Terminal views and embedded editors can support Paste while their accessibility value is read-only.
        let role = attributes[kAXRoleAttribute] as? String
        if role == kAXTextFieldRole || role == kAXTextAreaRole || attributes["AXEditable"] as? Bool == true {
            return true
        }
        return isSettable(kAXSelectedTextAttribute, on: element)
            || (role == kAXComboBoxRole && isSettable(kAXValueAttribute, on: element))
    }

    private static func attribute(_ name: String, of element: AXUIElement) -> CFTypeRef? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, name as CFString, &value) == .success else { return nil }
        return value
    }

    private static func isSettable(_ name: String, on element: AXUIElement) -> Bool {
        var settable = DarwinBoolean(false)
        return AXUIElementIsAttributeSettable(element, name as CFString, &settable) == .success && settable.boolValue
    }
}

@MainActor
final class TextInsertion {
    enum Result { case pasted, copied }

    private struct SavedType {
        let type: NSPasteboard.PasteboardType
        let data: Data
    }

    private struct PendingRestore {
        let snapshot: [[SavedType]]
        let changeCount: Int
    }

    private var pending: PendingRestore?

    func insert(_ text: String, destination: TextDestination?) -> Result {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return .copied }
        guard AXIsProcessTrusted(), CGPreflightPostEventAccess(),
              let destination, destination.element != nil, destination.isFrontmost,
              let source = CGEventSource(stateID: .privateState),
              let press = CGEvent(keyboardEventSource: source, virtualKey: 9, keyDown: true),
              let release = CGEvent(keyboardEventSource: source, virtualKey: 9, keyDown: false) else {
            copy(text)
            return .copied
        }
        let pasteboard = NSPasteboard.general
        let saved = pending.flatMap { $0.changeCount == pasteboard.changeCount ? $0.snapshot : nil }
            ?? snapshot(pasteboard)
        // Snapshotting pasteboard data can block while another app supplies it. Resolve the
        // destination after that work so the earlier focus state doesn't authorize the paste.
        guard destination.isStillFocused else {
            copy(text)
            return .copied
        }
        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)
        guard destination.isFrontmost else {
            pending = nil
            return .copied
        }
        let changeCount = pasteboard.changeCount
        pending = PendingRestore(snapshot: saved, changeCount: changeCount)
        press.flags = .maskCommand
        release.flags = .maskCommand
        press.postToPid(destination.pid)
        release.postToPid(destination.pid)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.65) { [weak self] in self?.restore(changeCount) }
        return .pasted
    }

    func copy(_ text: String) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        pending = nil
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)
    }

    private func snapshot(_ pasteboard: NSPasteboard) -> [[SavedType]] {
        (pasteboard.pasteboardItems ?? []).map { item in
            item.types.compactMap { type in
                item.data(forType: type).map { SavedType(type: type, data: $0) }
            }
        }
    }

    private func restore(_ changeCount: Int) {
        guard let pending, pending.changeCount == changeCount else { return }
        self.pending = nil
        let pasteboard = NSPasteboard.general
        guard pasteboard.changeCount == changeCount else { return }
        let items: [NSPasteboardItem] = pending.snapshot.filter { !$0.isEmpty }.map { types in
            let item = NSPasteboardItem()
            for saved in types { item.setData(saved.data, forType: saved.type) }
            return item
        }
        pasteboard.clearContents()
        if !items.isEmpty { pasteboard.writeObjects(items) }
    }
}
