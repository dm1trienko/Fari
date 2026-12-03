import AppKit
import SwiftUI

struct TranscriptDifference: Sendable {
    enum Kind { case retained, removed, added }
    struct Run: Sendable {
        let kind: Kind
        var text: String
    }

    fileprivate let identity = UUID()
    private(set) var runs: [Run] = []

    init(original: String, revised: String) throws {
        let oldLines = original.split(separator: "\n", omittingEmptySubsequences: false)
        let newLines = revised.split(separator: "\n", omittingEmptySubsequences: false)
        if oldLines.count == newLines.count {
            for i in oldLines.indices {
                try Task.checkCancellation()
                if i > 0 { append("\n", .retained) }
                diffLine(oldLines[i], newLines[i])
            }
        } else {
            // A reflow can move all later lines. Compare the shared ends of the complete text.
            diffLine(original[...], revised[...])
        }
    }

    private mutating func append(_ text: String, _ kind: Kind) {
        guard !text.isEmpty else { return }
        if runs.last?.kind == kind { runs[runs.count - 1].text.append(text) }
        else { runs.append(Run(kind: kind, text: text)) }
    }

    private enum TokenKind { case word, space, punctuation }
    private func tokens(_ text: Substring) -> [Substring] {
        var result: [Substring] = []
        var start = text.startIndex
        var previous: TokenKind?
        for i in text.indices {
            let c = text[i]
            let kind: TokenKind = c.isLetter || c.isNumber ? .word : c.isWhitespace ? .space : .punctuation
            if previous != nil && (kind != previous || kind == .punctuation) {
                result.append(text[start..<i])
                start = i
            }
            previous = kind
        }
        if start < text.endIndex { result.append(text[start...]) }
        return result
    }

    private mutating func diffLine(_ original: Substring, _ revised: Substring) {
        if original == revised { append(String(original), .retained); return }
        let old = tokens(original), new = tokens(revised)
        var prefix = 0, oldEnd = old.count, newEnd = new.count
        while prefix < min(oldEnd, newEnd), old[prefix] == new[prefix] { prefix += 1 }
        while oldEnd > prefix, newEnd > prefix, old[oldEnd - 1] == new[newEnd - 1] {
            oldEnd -= 1
            newEnd -= 1
        }
        append(old[..<prefix].joined(), .retained)
        let before = Array(old[prefix..<oldEnd]), after = Array(new[prefix..<newEnd])
        if max(before.count, after.count) > 800 {
            // Bound the cost of comparing a completely rewritten passage.
            append(before.joined(), .removed)
            append(after.joined(), .added)
        } else {
            let changes = after.difference(from: before)
            let removed = Set(changes.removals.map { change -> Int in
                switch change { case .remove(let offset, _, _), .insert(let offset, _, _): return offset }
            })
            let inserted = Set(changes.insertions.map { change -> Int in
                switch change { case .remove(let offset, _, _), .insert(let offset, _, _): return offset }
            })
            var i = 0, j = 0
            while i < before.count || j < after.count {
                if i < before.count && removed.contains(i) { append(String(before[i]), .removed); i += 1 }
                else if j < after.count && inserted.contains(j) { append(String(after[j]), .added); j += 1 }
                else { append(String(before[i]), .retained); i += 1; j += 1 }
            }
        }
        append(old[oldEnd...].joined(), .retained)
    }
}

struct TranscriptChangesView: View {
    let original: String
    let revised: String
    private struct Input: Equatable { let original: String; let revised: String }
    private final class ResultState: ObservableObject { @Published var value: TranscriptDifference? }
    @StateObject private var resultState = ResultState()

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let difference = resultState.value {
                if original == revised {
                    Label("Тексты совпадают", systemImage: "equal.circle").font(.caption).foregroundStyle(.secondary)
                } else {
                    HStack(spacing: 12) {
                        Text("Убрано").strikethrough().foregroundStyle(.red)
                        Text("Добавлено").underline().foregroundStyle(.green)
                    }.font(.caption)
                }
                DifferenceText(difference: difference)
            } else { ProgressView().controlSize(.small) }
        }
        .task(id: Input(original: original, revised: revised)) {
            resultState.value = nil
            let o = original, r = revised
            let job = Task.detached(priority: .userInitiated) { try TranscriptDifference(original: o, revised: r) }
            let result = try? await withTaskCancellationHandler(operation: { try await job.value }, onCancel: { job.cancel() })
            if !Task.isCancelled { resultState.value = result }
        }
    }

    private struct DifferenceText: NSViewRepresentable {
        let difference: TranscriptDifference
        final class Coordinator { var renderedID: UUID? }
        func makeCoordinator() -> Coordinator { Coordinator() }
        func makeNSView(context: Context) -> NSScrollView {
            let scroll = NSTextView.scrollableTextView()
            guard let text = scroll.documentView as? NSTextView else { return scroll }
            text.isEditable = false
            text.isSelectable = true
            text.drawsBackground = false
            text.textContainerInset = NSSize(width: 0, height: 6)
            scroll.drawsBackground = false
            scroll.hasHorizontalScroller = false
            text.setAccessibilityLabel("Изменения расшифровки")
            return scroll
        }
        func updateNSView(_ scroll: NSScrollView, context: Context) {
            guard let text = scroll.documentView as? NSTextView else { return }
            guard context.coordinator.renderedID != difference.identity else { return }
            context.coordinator.renderedID = difference.identity
            let content = NSMutableAttributedString(string: "")
            for run in difference.runs {
                var attrs: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: 15), .foregroundColor: NSColor.labelColor]
                switch run.kind {
                case .retained: break
                case .removed: attrs[.strikethroughStyle] = NSUnderlineStyle.single.rawValue; attrs[.foregroundColor] = NSColor.systemRed
                case .added: attrs[.underlineStyle] = NSUnderlineStyle.single.rawValue; attrs[.foregroundColor] = NSColor.systemGreen
                }
                content.append(NSAttributedString(string: run.text, attributes: attrs))
            }
            text.textStorage?.setAttributedString(content)
        }
    }
}
