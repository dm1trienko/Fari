import AppKit
import ApplicationServices

/// An immutable snapshot of the field at the end of dictation. Never retarget a
/// transcript when the recognizer or the editor finishes several seconds later.
struct TextDestination {
    enum Access { case editable, unsupported, secure }

    let pid: pid_t
    let element: AXUIElement?
    let access: Access
    let clipboardRevision: Int

    static func startsInSecureField() -> Bool {
        // Avoid walking the accessibility tree on the microphone startup path.
        guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier,
              let element = focusedElement(pid: pid, timeout: 0.035) else { return false }
        AXUIElementSetMessagingTimeout(element, 0.035)
        return attribute(kAXSubroleAttribute, of: element) as? String == kAXSecureTextFieldSubrole
    }

    static func focused() -> TextDestination? {
        guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier else { return nil }
        let revision = NSPasteboard.general.changeCount
        let target = focusedElement(pid: pid, timeout: 0.12).map { resolve($0) }
        return TextDestination(pid: pid, element: target?.element, access: target?.access ?? .unsupported,
                               clipboardRevision: revision)
    }

    fileprivate var isFrontmost: Bool {
        NSWorkspace.shared.frontmostApplication?.processIdentifier == pid
    }

    func matches(_ current: TextDestination?) -> Bool {
        guard access == .editable, let current, current.access == .editable, pid == current.pid,
              let element, let other = current.element else { return false }
        return CFEqual(element, other)
    }

    private static func focusedElement(pid: pid_t, timeout: Float) -> AXUIElement? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, timeout)
        return uiElement(attribute(kAXFocusedUIElementAttribute, of: app))
    }

    private static func uiElement(_ value: Any?) -> AXUIElement? {
        guard let value, CFGetTypeID(value as CFTypeRef) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }

    private static func resolve(_ element: AXUIElement, depth: Int = 0) -> (element: AXUIElement, access: Access) {
        AXUIElementSetMessagingTimeout(element, 0.12)
        let names = [kAXRoleAttribute, kAXSubroleAttribute, kAXEnabledAttribute, "AXReadOnly", "AXEditable",
                     kAXIsEditableAttribute, "AXActiveElement", "AXEditableAncestor"]
        var values: CFArray?
        let error = AXUIElementCopyMultipleAttributeValues(element, names as CFArray, [], &values)
        let attributes: [String: Any]
        if error == .success, let values = values as? [Any], values.count == names.count {
            attributes = Dictionary(uniqueKeysWithValues: zip(names, values))
        } else if error == .notImplemented || error == .attributeUnsupported {
            attributes = Dictionary(uniqueKeysWithValues: names.compactMap { name in
                attribute(name, of: element).map { (name, $0) }
            })
        } else {
            // A timeout or a vanished element must not start a series of more AX calls.
            return (element, .unsupported)
        }
        let role = attributes[kAXRoleAttribute] as? String
        let access = classify(attributes) {
            isSettable(kAXSelectedTextAttribute, on: element)
                || (role == kAXComboBoxRole && isSettable(kAXValueAttribute, on: element))
        }
        guard access == .unsupported, depth < 2,
              attributes[kAXEnabledAttribute] as? Bool != false,
              attributes["AXReadOnly"] as? Bool != true else { return (element, access) }
        // Some web editors expose the focused document or a child of a
        // contenteditable node. Only follow an explicit AX relationship.
        let key = role == "AXWebArea" ? "AXActiveElement" : "AXEditableAncestor"
        guard let related = uiElement(attributes[key]), !CFEqual(related, element) else {
            return (element, access)
        }
        return resolve(related, depth: depth + 1)
    }

    static func classify(_ attributes: [String: Any], acceptsReplacement: () -> Bool) -> Access {
        if attributes[kAXSubroleAttribute] as? String == kAXSecureTextFieldSubrole { return .secure }
        guard let role = attributes[kAXRoleAttribute] as? String,
              attributes[kAXEnabledAttribute] as? Bool != false,
              attributes["AXReadOnly"] as? Bool != true,
              attributes["AXEditable"] as? Bool != false,
              attributes[kAXIsEditableAttribute] as? Bool != false else { return .unsupported }
        // A web page can support selection without any text input being active.
        guard role != "AXWebArea" else { return .unsupported }
        if role == kAXTextFieldRole || role == kAXTextAreaRole ||
            attributes[kAXIsEditableAttribute] as? Bool == true || attributes["AXEditable"] as? Bool == true {
            return .editable
        }
        return acceptsReplacement() ? .editable : .unsupported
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
    enum Result { case pasted, copied, retained }

    private struct SavedType {
        let type: NSPasteboard.PasteboardType
        let data: Data
    }

    private struct PendingRestore {
        let snapshot: [[SavedType]]
        let changeCount: Int
    }

    private let pasteboard: NSPasteboard
    private var pending: PendingRestore?

    init(pasteboard: NSPasteboard = .general) {
        self.pasteboard = pasteboard
    }

    func insert(_ text: String, destination: TextDestination?) -> Result {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              destination?.access != .secure else { return .retained }
        guard AXIsProcessTrusted(), CGPreflightPostEventAccess(),
              let destination, destination.access == .editable, destination.isFrontmost,
              let source = CGEventSource(stateID: .privateState),
              let press = CGEvent(keyboardEventSource: source, virtualKey: 9, keyDown: true),
              let release = CGEvent(keyboardEventSource: source, virtualKey: 9, keyDown: false) else {
            return fallback(text, destination: destination)
        }
        press.flags = .maskCommand
        release.flags = .maskCommand
        return paste(text, destination: destination, stillFocused: {
            destination.matches(TextDestination.focused()) && destination.isFrontmost
        }, send: {
            press.postToPid(destination.pid)
            release.postToPid(destination.pid)
        })
    }

    private func fallback(_ text: String, destination: TextDestination?) -> Result {
        // Do not overwrite something the user copied while waiting for the editor.
        if let destination, pasteboard.changeCount != destination.clipboardRevision { return .retained }
        return copy(text) ? .copied : .retained
    }

    fileprivate func paste(_ text: String, destination: TextDestination,
                           stillFocused: () -> Bool, send: () -> Void) -> Result {
        let revision = pasteboard.changeCount
        // Reading promised data may block. Do all focus checks after that read.
        guard let saved = pending.flatMap({ $0.changeCount == revision ? $0.snapshot : nil }) ?? snapshot(),
              pasteboard.changeCount == revision else { return .retained }
        guard stillFocused() else { return fallback(text, destination: destination) }
        guard pasteboard.changeCount == revision else { return .retained }
        let changeCount = pasteboard.prepareForNewContents(with: [.currentHostOnly])
        pending = PendingRestore(snapshot: saved, changeCount: changeCount)
        guard pasteboard.setString(text, forType: .string) else {
            restore(changeCount)
            return .retained
        }
        // Recheck the field, not just the PID. Tabs and forms share a process.
        guard stillFocused(), pasteboard.changeCount == changeCount else {
            if revision != destination.clipboardRevision {
                restore(changeCount)
                return .retained
            }
            pending = nil
            return pasteboard.changeCount == changeCount ? .copied : .retained
        }
        send()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.85) { [weak self] in self?.restore(changeCount) }
        return .pasted
    }

    @discardableResult
    func copy(_ text: String) -> Bool {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
        pending = nil
        pasteboard.clearContents()
        return pasteboard.setString(text, forType: .string)
    }

    private func snapshot() -> [[SavedType]]? {
        guard let items = pasteboard.pasteboardItems else { return nil }
        var snapshot: [[SavedType]] = []
        for item in items {
            let types = item.types.compactMap { type in
                item.data(forType: type).map { SavedType(type: type, data: $0) }
            }
            guard !types.isEmpty else { return nil }
            snapshot.append(types)
        }
        return snapshot
    }

    private func restore(_ changeCount: Int) {
        guard let pending, pending.changeCount == changeCount else { return }
        self.pending = nil
        guard pasteboard.changeCount == changeCount else { return }
        let items: [NSPasteboardItem] = pending.snapshot.filter { !$0.isEmpty }.map { types in
            let item = NSPasteboardItem()
            for saved in types { item.setData(saved.data, forType: saved.type) }
            return item
        }
        guard pasteboard.changeCount == changeCount else { return }
        pasteboard.clearContents()
        if !items.isEmpty { pasteboard.writeObjects(items) }
    }
}
