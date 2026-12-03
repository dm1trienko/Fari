import AppKit
import SwiftUI

@MainActor
final class DictationPermissions: ObservableObject {
    @Published var microphone = false
    @Published var microphoneRequired = true
    @Published var microphoneDenied = false
    @Published var accessibility = false
    @Published var needsInput = false
    @Published var guidingAccessibility = false
    @Published fileprivate var copiedPath = false
    @Published fileprivate var showingAccessibilityHelp = false

    let appURL = Bundle.main.bundleURL.standardizedFileURL
    let appName = Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ?? "Fari"
    lazy var appIcon = NSWorkspace.shared.icon(forFile: appURL.path)

    var askMic: () -> Void = {}
    var askAccessibility: () -> Void = {}
    var askInput: () -> Void = {}
    var close: () -> Void = {}
    var back: () -> Void = {}
    var revealApp: () -> Void = {
        NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL.standardizedFileURL])
    }
    var copyAppPath: () -> Void = {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(Bundle.main.bundleURL.standardizedFileURL.path, forType: .string)
    }

    var ready: Bool { (!microphoneRequired || microphone) && accessibility && !needsInput }
}

@MainActor
struct PermissionsView: View {
    @ObservedObject var state: DictationPermissions
    var compact = false

    private var paneName: String {
        if #available(macOS 27, *) { return "Управление устройством и доступ к данным" }
        return "Универсальный доступ"
    }

    var body: some View {
        VStack(alignment: .leading, spacing: compact ? 12 : 14) {
            if compact && !state.accessibility {
                Text("Разреши вставку текста")
                    .font(.title3.weight(.semibold))
                    .accessibilityAddTraits(.isHeader)
                guide
                HStack {
                    Button("Назад") {
                        state.guidingAccessibility = false
                        state.back()
                    }
                    .dictationButton()
                    Spacer()
                    Button("Позже", action: state.close).dictationButton()
                }
            } else {
                Text("Разрешения для диктовки")
                    .font(.title2.weight(.semibold))
                    .accessibilityAddTraits(.isHeader)
                VStack(spacing: 0) {
                    if state.microphoneRequired {
                        row("Микрофон", detail: "Записывать голос для диктовки.", icon: "mic",
                            allowed: state.microphone, button: state.microphoneDenied ? "Открыть настройки" : "Разрешить микрофон",
                            action: state.askMic)
                        Divider()
                    }
                    row("Вставка текста", detail: "Вставлять расшифровку в активное поле.", icon: "text.cursor",
                        allowed: state.accessibility, button: "Открыть настройки") {
                        state.guidingAccessibility = true
                        state.askAccessibility()
                    }
                    if state.needsInput {
                        Divider()
                        row("Мониторинг ввода", detail: "Распознавать горячую клавишу.", icon: "keyboard",
                            allowed: false, button: "Разрешить ввод", action: state.askInput)
                    }
                }
                if !state.accessibility {
                    guide
                } else if state.ready {
                    Label("Все разрешения получены", systemImage: "checkmark.circle.fill")
                        .foregroundStyle(.secondary)
                }
                HStack {
                    Spacer()
                    Button(state.ready ? "Готово" : "Позже", action: state.close)
                        .dictationButton(prominent: state.ready)
                        .keyboardShortcut(state.ready ? .defaultAction : .cancelAction)
                }
            }
        }
        .padding(.horizontal, compact ? 18 : 23)
        .padding(.vertical, compact ? 16 : 19)
        .frame(maxWidth: .infinity, alignment: .leading)
        .onChange(of: state.guidingAccessibility) { state.copiedPath = false }
    }

    private func row(_ title: String, detail: String, icon: String, allowed: Bool, button: String,
                     action: @escaping () -> Void) -> some View {
        HStack(spacing: 10) {
            Image(systemName: icon)
                .font(.system(size: 16, weight: .medium))
                .foregroundStyle(.secondary)
                .frame(width: 21)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(.body.weight(.medium))
                Text(detail).font(.callout).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 4)
            if allowed {
                Label("Разрешено", systemImage: "checkmark.circle.fill")
                    .font(.callout.weight(.medium))
                    .foregroundStyle(.secondary)
                    .accessibilityLabel(title + ", разрешено")
            } else {
                Button(button, action: action).dictationButton()
                    .fixedSize()
                    .accessibilityLabel(button + ", " + title)
            }
        }
        .padding(.vertical, 8)
    }

    private var guide: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("В настройках macOS открой «\(paneName)». Включи \(state.appName) в списке. Если приложения там нет, перетащи его значок в список или нажми «+» и выбери \(state.appURL.lastPathComponent).")
                .font(.callout)
                .fixedSize(horizontal: false, vertical: true)
            appTile
            DisclosureGroup("\(state.appName) уже включена?", isExpanded: $state.showingAccessibilityHelp) {
                Text("Если вставка недоступна, выбери старую запись \(state.appName) и нажми «−». Затем перетащи \(state.appURL.lastPathComponent) из этой подсказки в список и включи ее.")
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.top, 5)
            }
            .font(.callout)
            if compact || state.guidingAccessibility {
                HStack(spacing: 8) {
                    Button("Показать в Finder", action: state.revealApp).dictationButton()
                    Button(state.copiedPath ? "Путь скопирован" : "Скопировать путь") {
                        state.copyAppPath()
                        state.copiedPath = true
                    }
                    .dictationButton()
                }
                Text("В окне выбора файла нажми ⇧⌘G и вставь скопированный путь.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var appTile: some View {
        HStack(spacing: 9) {
            Image(nsImage: state.appIcon)
                .resizable()
                .frame(width: 38, height: 38)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: state.appURL.lastPathComponent)
                    .font(.callout.weight(.semibold))
                    .lineLimit(1)
                Text("Перетащи в список разрешений")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 0)
            Image(systemName: "circle.grid.2x3.fill")
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
        }
        .padding(.horizontal, 12).padding(.vertical, 6)
        .background(.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 12))
        .overlay {
            RoundedRectangle(cornerRadius: 12)
                .strokeBorder(.secondary.opacity(0.42), style: StrokeStyle(lineWidth: 1, dash: [4, 3]))
                .allowsHitTesting(false)
        }
        .overlay { ApplicationDragSource(url: state.appURL, icon: state.appIcon) }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Приложение " + state.appName)
        .accessibilityHint("Можно перетащить в список разрешений или открыть его папку в Finder.")
        .accessibilityAction(named: "Показать в Finder", state.revealApp)
    }
}

/// Provides a real file URL on the dragging pasteboard, including from a nonactivating guide panel.
private struct ApplicationDragSource: NSViewRepresentable {
    let url: URL
    let icon: NSImage

    func makeNSView(context: Context) -> ApplicationDragView {
        let view = ApplicationDragView(frame: .zero)
        view.setAccessibilityElement(false)
        return view
    }

    func updateNSView(_ view: ApplicationDragView, context: Context) {
        view.url = url
        view.icon = icon
    }
}

private final class ApplicationDragView: NSView, NSDraggingSource {
    var url: URL?
    var icon: NSImage?
    private var mouseOrigin: NSPoint?

    override var mouseDownCanMoveWindow: Bool { false }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func resetCursorRects() { addCursorRect(bounds, cursor: .openHand) }
    override func mouseDown(with event: NSEvent) { mouseOrigin = event.locationInWindow }
    override func mouseUp(with event: NSEvent) { mouseOrigin = nil }

    override func mouseDragged(with event: NSEvent) {
        guard let origin = mouseOrigin, let url, let icon else { return }
        let location = event.locationInWindow
        guard hypot(location.x - origin.x, location.y - origin.y) >= 3 else { return }
        mouseOrigin = nil
        let point = convert(location, from: nil)
        let item = NSDraggingItem(pasteboardWriter: url as NSURL)
        let frame = NSRect(x: point.x - 20, y: point.y - 20, width: 40, height: 40)
        item.setDraggingFrame(frame, contents: icon)
        beginDraggingSession(with: [item], event: event, source: self)
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        .copy
    }
}
