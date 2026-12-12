#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-insertion.XXXXXX")
trap '/bin/rm -f "$scratch/Probe.swift" "$scratch/probe"; /bin/rmdir "$scratch"' EXIT

/bin/cat "$project/Sources/TinyDictation/TextInsertion.swift" > "$scratch/Probe.swift"
/bin/cat >> "$scratch/Probe.swift" <<'SWIFT'

// Exercise the actual pasteboard transaction with a private pasteboard.
// The AX objects are opaque identities only. No UI is queried or keystrokes sent.
@main struct InsertionProbe {
    @MainActor static func main() async throws {
        func classify(_ attributes: [String: Any], replace: Bool = false) -> TextDestination.Access {
            TextDestination.classify(attributes) { replace }
        }
        let field = kAXTextFieldRole
        let role = kAXRoleAttribute
        precondition(classify([role: field]) == .editable)
        precondition(classify([role: kAXTextAreaRole]) == .editable)
        precondition(classify([role: kAXGroupRole, "AXEditable": true]) == .editable)
        precondition(classify([role: kAXGroupRole, kAXIsEditableAttribute: true]) == .editable)
        precondition(classify([role: kAXGroupRole], replace: true) == .editable)
        precondition(classify([role: field, kAXEnabledAttribute: false], replace: true) == .unsupported)
        precondition(classify([role: field, "AXReadOnly": true], replace: true) == .unsupported)
        precondition(classify([role: field, "AXEditable": false], replace: true) == .unsupported)
        precondition(classify([role: "AXWebArea", "AXEditable": true], replace: true) == .unsupported)
        precondition(classify([role: field, kAXSubroleAttribute: kAXSecureTextFieldSubrole]) == .secure)

        let board = NSPasteboard.withUniqueName()
        defer { board.releaseGlobally() }
        let insertion = TextInsertion(pasteboard: board)
        let a = AXUIElementCreateApplication(getpid())
        let b = AXUIElementCreateSystemWide()
        func target(_ element: AXUIElement?, pid: pid_t = getpid(),
                    access: TextDestination.Access = .editable) -> TextDestination {
            TextDestination(pid: pid, element: element, access: access, clipboardRevision: board.changeCount)
        }
        // The user started in A, then stopped in B, in the same process.
        let stopped = target(b)
        precondition(stopped.matches(target(b)))
        precondition(!stopped.matches(target(a)))
        precondition(!stopped.matches(target(b, pid: getpid() + 1)))
        precondition(!stopped.matches(target(nil)))
        precondition(!stopped.matches(nil))
        precondition(!stopped.matches(target(b, access: .secure)))
        precondition(!stopped.matches(target(b, access: .unsupported)))
        precondition(insertion.insert("test", destination: target(b, access: .secure)) == .retained)
        precondition(board.changeCount == stopped.clipboardRevision)

        let first = NSPasteboardItem()
        let marker = NSPasteboard.PasteboardType("local.fari.test")
        first.setString("Один", forType: .string)
        first.setData(Data([42, 43]), forType: marker)
        let second = NSPasteboardItem()
        second.setString("Два", forType: .string)
        board.clearContents()
        precondition(board.writeObjects([first, second]))
        var sent: [String] = []
        let send = { sent.append(board.string(forType: .string) ?? "") }
        for text in ["Первая", "Вторая"] {
            let atStop = target(b)
            let result = insertion.paste(text, destination: atStop, stillFocused: { atStop.matches(target(b)) }, send: send)
            precondition(result == .pasted)
        }
        precondition(sent == ["Первая", "Вторая"])
        try await Task.sleep(for: .milliseconds(1100))
        precondition(board.pasteboardItems?.count == 2)
        precondition(board.pasteboardItems?[0].string(forType: .string) == "Один")
        precondition(board.pasteboardItems?[0].data(forType: marker) == Data([42, 43]))
        precondition(board.pasteboardItems?[1].string(forType: .string) == "Два")

        // Focus moved during recognition, or between the two checks.
        let moved = insertion.paste("Вручную", destination: target(b), stillFocused: { false }, send: send)
        precondition(moved == .copied && board.string(forType: .string) == "Вручную")
        var checks = 0
        let lost = insertion.paste("Вручную 2", destination: target(b), stillFocused: {
            checks += 1
            return checks == 1
        }, send: send)
        precondition(lost == .copied && board.string(forType: .string) == "Вручную 2")
        precondition(sent.count == 2)

        // Preserve user copies during styling, validation and the restore delay.
        let old = target(b)
        insertion.copy("Скопировано во время обработки")
        precondition(insertion.paste("test", destination: old, stillFocused: { false }, send: send) == .retained)
        precondition(board.string(forType: .string) == "Скопировано во время обработки")
        let race = insertion.paste("test", destination: target(b), stillFocused: {
            board.clearContents()
            board.setString("Новое", forType: .string)
            return true
        }, send: send)
        precondition(race == .retained && board.string(forType: .string) == "Новое")
        precondition(sent.count == 2)
        precondition(insertion.paste("test", destination: target(b), stillFocused: { true }, send: send) == .pasted)
        board.clearContents()
        board.setString("Не перезаписывать", forType: .string)
        try await Task.sleep(for: .milliseconds(1100))
        precondition(board.string(forType: .string) == "Не перезаписывать")
        print("PASS: focus routing, editable fields, safeguards and private clipboard restoration")
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 -parse-as-library "$scratch/Probe.swift" -o "$scratch/probe"
"$scratch/probe"
