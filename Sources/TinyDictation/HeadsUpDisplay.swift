import AppKit
import ColorSync
import SwiftUI

struct DictationAudioOption: Identifiable {
    let id: String
    let route: LiveAudioRoute
    let title: String
    let symbol: String
    let selected: Bool
}

@MainActor
final class HeadsUpDisplay {
    private struct Drag {
        let pointer: NSPoint
        let origin: NSPoint
        var lastPosition: NSPoint?
    }

    private static let placementKey = "fari.dictationHUDPlacement"
    private let state = DictationDisplayState()
    private let defaults: UserDefaults
    private let panel: DictationPanel
    private let gripPanel = DictationPanel.auxiliary(title: "Переместить окно диктовки")
    private let grip = DictationGrip()
    private let sourceButtonPanel = DictationPanel.auxiliary(title: "Источник звука")
    private let sourcePickerPanel = DictationPanel.auxiliary(title: "Выбор источника звука")
    private let originalButtonPanel = DictationPanel.auxiliary(title: "Вставить оригинал")
    private var placement: DictationHUDPlacement?
    private var drag: Drag?
    private var displayObserver: NSObjectProtocol?
    private var displayGeneration = 0
    private var noticeDismissal: DispatchWorkItem?
    private var options: (() -> [DictationAudioOption])?
    private var chooseSource: ((LiveAudioRoute) -> Void)?
    private var insertOriginal: (() -> Void)?
    private var globalClick: Any?
    private var localClick: Any?

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        if let stored = defaults.data(forKey: Self.placementKey) {
            placement = try? JSONDecoder().decode(DictationHUDPlacement.self, from: stored)
        }
        panel = DictationPanel(
            contentRect: .zero,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: true
        )
        panel.contentView = NSHostingView(rootView: DictationDisplay(state: state))
        panel.title = "Диктовка Fari"
        panel.isFloatingPanel = true
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        panel.hidesOnDeactivate = false
        panel.isMovable = false
        panel.ignoresMouseEvents = true
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.appearance = NSAppearance(named: .darkAqua)
        panel.hasShadow = true
        panel.animationBehavior = .none
        panel.alphaValue = 0
        gripPanel.hasShadow = false
        originalButtonPanel.hasShadow = false
        gripPanel.contentView = grip
        grip.onStart = { [weak self] point in self?.beginDrag(at: point) }
        grip.onMove = { [weak self] point in self?.moveDrag(to: point) }
        grip.onFinish = { [weak self] point in self?.finishDrag(at: point) }
        sourceButtonPanel.contentView = DictationMouseView(rootView: DictationSourceButton(
            state: state, action: { [weak self] in self?.toggleSourcePicker() }
        ))
        sourcePickerPanel.contentView = DictationMouseView(rootView: DictationSourcePicker(
            state: state, dismiss: { [weak self] in self?.dismissSourcePicker() },
            choose: { [weak self] route in
                self?.dismissSourcePicker()
                self?.chooseSource?(route)
            }
        ))
        displayObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
        ) { [weak self] _ in MainActor.assumeIsolated { self?.displayConfigurationChanged() } }
    }

    deinit {
        if let displayObserver { NotificationCenter.default.removeObserver(displayObserver) }
    }

    func show(shortcut: DictationShortcut = .rightOption, mode: DictationActivationMode = .hold) {
        endMovingWindow()
        hideSourceControls()
        hideOriginalButton()
        state.reset()
        state.activationMode = mode
        state.shortcutHint = shortcut.kind == .option ? "⌥" : shortcut.title
        state.shortcutDescription = shortcut.title
        present()
    }

    func update(committed: String, partial: String) {
        guard state.phase == .listening || state.phase == .finishing else { return }
        state.update(committed: committed, partial: partial)
    }

    func setLevel(_ level: Float) {
        guard state.phase == .listening else { return }
        state.updateLevel(level)
    }

    func finishListening() {
        guard state.phase == .listening else { return }
        state.preparingAudio = false
        state.phase = .finishing
        hideSourceControls()
    }

    func showStyling(text: String, cancel: @escaping () -> Void) {
        hideSourceControls()
        hideOriginalButton()
        state.preparingAudio = false
        state.deferredTranscription = false
        state.phase = .styling
        state.sourceNotice = nil
        state.update(committed: text, partial: "")
        present(reposition: !state.isPresented)
        let generation = displayGeneration
        insertOriginal = cancel
        let button = DictationMouseView(rootView: DictationOriginalButton {
            [weak self] in self?.useOriginal(generation: generation)
        })
        button.sizingOptions = []
        originalButtonPanel.contentView = button
        positionControls()
        originalButtonPanel.orderFrontRegardless()
    }

    func hide() {
        endMovingWindow()
        gripPanel.orderOut(nil)
        hideSourceControls()
        hideOriginalButton()
        noticeDismissal?.cancel()
        noticeDismissal = nil
        guard panel.isVisible else { return }
        displayGeneration += 1
        let generation = displayGeneration
        state.isPresented = false
        NSAnimationContext.runAnimationGroup({ animation in
            animation.duration = 0.14
            panel.animator().alphaValue = 0
        }, completionHandler: { [weak self] in
            DispatchQueue.main.async {
                guard let self, self.displayGeneration == generation else { return }
                self.panel.orderOut(nil)
            }
        })
    }

    func showMessage(_ text: String) {
        endMovingWindow()
        gripPanel.orderOut(nil)
        hideSourceControls()
        hideOriginalButton()
        state.reset()
        state.phase = .notice
        state.update(committed: text, partial: "")
        present()
        let generation = displayGeneration
        let dismissal = DispatchWorkItem { [weak self] in
            guard let self, self.displayGeneration == generation else { return }
            self.hide()
        }
        noticeDismissal = dismissal
        DispatchQueue.main.asyncAfter(deadline: .now() + 3.6, execute: dismissal)
    }

    func configureAudioSource(title: String, symbol: String, options: @escaping () -> [DictationAudioOption],
                              choose: @escaping (LiveAudioRoute) -> Void) {
        guard state.phase == .listening, state.isPresented else { return }
        self.options = options
        chooseSource = choose
        updateAudioSource(title: title, symbol: symbol)
        positionControls()
        sourceButtonPanel.orderFrontRegardless()
    }

    func updateAudioSource(title: String, symbol: String) {
        guard state.phase == .listening else { return }
        state.audioTitle = title
        state.audioSymbol = symbol
    }

    /// Connection readiness is separate from route changes: the old input may still be recording.
    func setPreparingAudio(_ preparing: Bool) {
        guard state.phase == .listening, state.preparingAudio != preparing else { return }
        state.preparingAudio = preparing
        if !preparing { state.markRecordingStarted() }
    }

    func setDeferredTranscription(_ deferred: Bool) {
        guard state.phase == .listening || state.phase == .finishing else { return }
        state.deferredTranscription = deferred
    }

    func setAudioSourceChanging(_ changing: Bool) { state.sourceChanging = changing }
    func showAudioSourceNotice(_ notice: String?) { state.sourceNotice = notice }

    private func toggleSourcePicker() {
        if sourcePickerPanel.isVisible { dismissSourcePicker(); return }
        guard state.isPresented, state.phase == .listening, !state.sourceChanging,
              let choices = options?(), !choices.isEmpty else { return }
        guard state.phase == .listening else { return }
        state.audioOptions = choices
        let anchor = sourceButtonPanel.frame
        let visible = sourceButtonPanel.screen?.visibleFrame ?? panel.screen?.visibleFrame ?? panel.frame
        let pickerFrame = DictationHUDPlacement.pickerFrame(anchor: anchor, hud: panel.frame,
                                                           visible: visible, rows: choices.count)
        sourcePickerPanel.setFrame(pickerFrame, display: true)
        sourcePickerPanel.orderFrontRegardless()
        globalClick = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
            DispatchQueue.main.async { self?.dismissIfClickedOutside() }
        }
        localClick = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] event in
            self?.dismissIfClickedOutside()
            return event
        }
    }

    private func dismissIfClickedOutside() {
        let point = NSEvent.mouseLocation
        if !sourceButtonPanel.frame.contains(point), !sourcePickerPanel.frame.contains(point) {
            dismissSourcePicker()
        }
    }

    private func dismissSourcePicker() {
        if let globalClick { NSEvent.removeMonitor(globalClick) }
        if let localClick { NSEvent.removeMonitor(localClick) }
        globalClick = nil
        localClick = nil
        sourcePickerPanel.orderOut(nil)
    }

    private func hideSourceControls() {
        dismissSourcePicker()
        sourceButtonPanel.orderOut(nil)
        options = nil
        chooseSource = nil
        state.audioOptions = []
        state.audioTitle = nil
        state.sourceChanging = false
    }

    private func useOriginal(generation: Int) {
        guard generation == displayGeneration, state.isPresented, state.phase == .styling,
              let action = insertOriginal else { return }
        hideOriginalButton()
        action()
    }

    private func hideOriginalButton() {
        insertOriginal = nil
        originalButtonPanel.orderOut(nil)
        originalButtonPanel.contentView = nil
    }

    private func present(reposition: Bool = true) {
        noticeDismissal?.cancel()
        noticeDismissal = nil
        displayGeneration += 1
        let wasVisible = panel.isVisible
        if (reposition || !wasVisible), let frame = displayFrame() {
            moveWindow(to: frame)
        }
        if !wasVisible {
            panel.alphaValue = 0
            state.isPresented = false
        }
        panel.orderFrontRegardless()
        if state.phase != .notice { gripPanel.orderFrontRegardless() }
        state.isPresented = true
        NSAnimationContext.runAnimationGroup { animation in
            animation.duration = 0.16
            panel.animator().alphaValue = 1
        }
    }

    private func displayFrame() -> NSRect? {
        let screens = NSScreen.screens
        let preferred = placement.flatMap { placement in
            screens.first { placement.displayID == $0.hudDisplayID }
        }
        guard let screen = preferred ?? screen(at: NSEvent.mouseLocation) else { return nil }
        return DictationHUDPlacement.frame(in: screen.visibleFrame, placement: placement)
    }

    private func screen(at point: NSPoint) -> NSScreen? {
        NSScreen.screens.first { $0.frame.contains(point) } ?? panel.screen ?? NSScreen.main ?? NSScreen.screens.first
    }

    private func beginDrag(at point: NSPoint) {
        guard state.isPresented, state.phase != .notice else { return }
        dismissSourcePicker()
        drag = Drag(pointer: point, origin: panel.frame.origin)
    }

    private func moveDrag(to point: NSPoint) {
        guard var drag else { return }
        let x = point.x - drag.pointer.x
        let y = point.y - drag.pointer.y
        guard drag.lastPosition != nil || abs(x) > 2 || abs(y) > 2 else { return }
        drag.lastPosition = point
        self.drag = drag
        var frame = panel.frame
        frame.origin = NSPoint(x: drag.origin.x + x, y: drag.origin.y + y)
        // The grip stays under the pointer while crossing a display edge. Clamp when the pointer is released.
        moveWindow(to: frame)
    }

    private func finishDrag(at point: NSPoint) {
        moveDrag(to: point)
        defer { drag = nil }
        guard drag?.lastPosition != nil, let screen = screen(at: point) else { return }
        let fitted = DictationHUDPlacement.fit(origin: panel.frame.origin, in: screen.visibleFrame)
        let placement = DictationHUDPlacement(displayID: screen.hudDisplayID, frame: fitted, visible: screen.visibleFrame)
        self.placement = placement
        if let encoded = try? JSONEncoder().encode(placement) { defaults.set(encoded, forKey: Self.placementKey) }
        moveWindow(to: fitted)
    }

    private func endMovingWindow() {
        if let position = drag?.lastPosition { finishDrag(at: position) }
        else { drag = nil }
        grip.stopTracking()
    }

    private func displayConfigurationChanged() {
        guard state.isPresented else { return }
        endMovingWindow()
        dismissSourcePicker()
        if let frame = displayFrame() { moveWindow(to: frame) }
    }

    private func moveWindow(to frame: NSRect) {
        panel.setFrame(frame, display: true)
        positionControls()
    }

    private func positionControls() {
        let frame = panel.frame
        gripPanel.setFrame(NSRect(x: frame.midX - 34, y: frame.maxY - 14, width: 68, height: 14), display: true)
        if state.audioTitle != nil {
            let width = DictationDisplayState.sourceButtonWidth
            sourceButtonPanel.setFrame(NSRect(x: frame.maxX - 16 - width, y: frame.maxY - 39,
                                              width: width, height: 26), display: true)
        }
        if state.phase == .styling {
            let width = DictationDisplayState.originalButtonWidth
            originalButtonPanel.setFrame(NSRect(x: frame.maxX - 16 - width, y: frame.maxY - 39,
                                                width: width, height: 26), display: true)
        }
    }
}

private extension NSScreen {
    var hudDisplayID: String {
        let key = NSDeviceDescriptionKey("NSScreenNumber")
        guard let number = deviceDescription[key] as? NSNumber else { return localizedName }
        if let uuid = CGDisplayCreateUUIDFromDisplayID(number.uint32Value)?.takeRetainedValue() {
            return CFUUIDCreateString(nil, uuid) as String
        }
        return number.stringValue
    }
}

private struct DictationHUDPlacement: Codable {
    let displayID: String
    private let x: CGFloat
    private let y: CGFloat
    private static let margin: CGFloat = 8

    init(displayID: String, frame: NSRect, visible: NSRect) {
        self.displayID = displayID
        let available = visible.insetBy(dx: Self.margin, dy: Self.margin)
        x = Self.fraction(frame.minX - available.minX, travel: available.width - frame.width)
        y = Self.fraction(frame.minY - available.minY, travel: available.height - frame.height)
    }

    static func frame(in visible: NSRect, placement: Self?) -> NSRect {
        let size = size(in: visible)
        if let placement {
            let available = visible.insetBy(dx: margin, dy: margin)
            let origin = NSPoint(x: available.minX + fraction(placement.x, travel: 1) * (available.width - size.width),
                                 y: available.minY + fraction(placement.y, travel: 1) * (available.height - size.height))
            return fit(origin: origin, in: visible)
        }
        return fit(origin: NSPoint(x: (visible.midX - size.width / 2).rounded(), y: visible.minY + 40),
                   in: visible)
    }

    static func fit(origin: NSPoint, in visible: NSRect) -> NSRect {
        let size = size(in: visible)
        let x = min(max(origin.x, visible.minX + margin), visible.maxX - margin - size.width)
        let y = min(max(origin.y, visible.minY + margin), visible.maxY - margin - size.height)
        return NSRect(origin: NSPoint(x: x, y: y), size: size)
    }

    private static func size(in visible: NSRect) -> NSSize {
        NSSize(width: min(472, visible.width - 36), height: min(138, visible.height - 2 * margin))
    }

    private static func fraction(_ distance: CGFloat, travel: CGFloat) -> CGFloat {
        guard distance.isFinite, travel > 0 else { return 0.5 }
        return min(1, max(0, distance / travel))
    }

    static func pickerFrame(anchor: NSRect, hud: NSRect, visible: NSRect, rows: Int) -> NSRect {
        let width = min(CGFloat(278), visible.width - 24)
        let desired = min(CGFloat(304), CGFloat(45 + rows * 30))
        let above = visible.maxY - hud.maxY - 2 * margin
        let below = hud.minY - visible.minY - 2 * margin
        let opensAbove = above >= desired || above >= below
        let height = min(desired, max(28, opensAbove ? above : below), visible.height - 2 * margin)
        let x = min(max(anchor.maxX - width, visible.minX + margin), visible.maxX - width - margin)
        let anchored = opensAbove ? hud.maxY + margin : hud.minY - margin - height
        let y = min(max(anchored, visible.minY + margin), visible.maxY - margin - height)
        return NSRect(x: x, y: y, width: width, height: height)
    }
}

private final class DictationPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    static func auxiliary(title: String) -> DictationPanel {
        let panel = DictationPanel(
            contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true
        )
        panel.title = title
        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        panel.hidesOnDeactivate = false
        panel.isMovable = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.appearance = NSAppearance(named: .darkAqua)
        panel.animationBehavior = .none
        return panel
    }
}

private final class DictationGrip: NSView {
    var onStart: ((NSPoint) -> Void)?
    var onMove: ((NSPoint) -> Void)?
    var onFinish: ((NSPoint) -> Void)?
    private var trackingDrag = false

    init() {
        super.init(frame: .zero)
        setAccessibilityElement(true)
        setAccessibilityRole(.handle)
        setAccessibilityLabel("Переместить окно диктовки")
        toolTip = "Перетащи окно диктовки"
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    override func draw(_ dirtyRect: NSRect) {
        let handle = NSRect(x: bounds.midX - 15, y: bounds.midY - 1.5, width: 30, height: 3)
        NSColor.white.withAlphaComponent(trackingDrag ? 0.68 : 0.35).setFill()
        NSBezierPath(roundedRect: handle, xRadius: 1.5, yRadius: 1.5).fill()
    }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func shouldDelayWindowOrdering(for event: NSEvent) -> Bool { true }
    override func resetCursorRects() { addCursorRect(bounds, cursor: .openHand) }

    override func mouseDown(with event: NSEvent) {
        guard !trackingDrag, let origin = screenLocation(for: event) else { return }
        trackingDrag = true
        needsDisplay = true
        NSCursor.closedHand.push()
        onStart?(origin)
    }

    override func mouseDragged(with event: NSEvent) {
        if trackingDrag, let point = screenLocation(for: event) { onMove?(point) }
    }

    override func mouseUp(with event: NSEvent) {
        guard trackingDrag else { return }
        let point = screenLocation(for: event)
        stopTracking()
        if let point { onFinish?(point) }
    }

    func stopTracking() {
        guard trackingDrag else { return }
        trackingDrag = false
        needsDisplay = true
        NSCursor.pop()
    }

    private func screenLocation(for event: NSEvent) -> NSPoint? {
        if let location = event.cgEvent?.location, let primary = NSScreen.screens.first {
            return NSPoint(x: location.x, y: primary.frame.maxY - location.y)
        }
        return window?.convertPoint(toScreen: event.locationInWindow)
    }
}

private final class DictationMouseView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func shouldDelayWindowOrdering(for event: NSEvent) -> Bool { true }
}

private final class DictationDisplayState: ObservableObject {
    enum Phase {
        case listening
        case finishing
        case styling
        case notice

        var isProcessing: Bool { self == .finishing || self == .styling }

        var title: String {
            switch self {
            case .listening: return "Идет запись"
            case .finishing: return "Уточняю текст"
            case .styling: return "Применяю стиль"
            case .notice: return "Диктовка"
            }
        }
    }

    struct Transcript: Equatable {
        var committed = ""
        var partial = ""

        var isEmpty: Bool { committed.isEmpty && partial.isEmpty }
    }

    static let historyLength = 34
    static let sourceButtonWidth: CGFloat = 104
    static let originalButtonWidth: CGFloat = 150
    @Published var phase: Phase = .listening
    @Published var transcript = Transcript()
    @Published var levels: [Float] = Array(repeating: 0, count: historyLength)
    @Published var isPresented = false
    @Published var shortcutHint = "⌥"
    @Published var activationMode = DictationActivationMode.hold
    @Published var shortcutDescription = "Правый ⌥"
    @Published var audioTitle: String?
    @Published var audioSymbol = "mic"
    @Published var audioOptions: [DictationAudioOption] = []
    @Published var preparingAudio = false
    @Published private(set) var recordingStarted: Date?
    @Published var deferredTranscription = false
    @Published var sourceChanging = false
    @Published var sourceNotice: String?
    private var smoothedLevel: Float = 0

    func reset() {
        phase = .listening
        preparingAudio = false
        recordingStarted = nil
        deferredTranscription = false
        transcript = Transcript()
        levels = Array(repeating: 0, count: Self.historyLength)
        sourceNotice = nil
        smoothedLevel = 0
    }

    func update(committed: String, partial: String) {
        // Only the recent section is visible. The recognizer owns the complete text.
        let visiblePartial = String(partial.suffix(440))
        let remainingCharacters = max(0, 440 - visiblePartial.count)
        let committedTail = committed.suffix(remainingCharacters)
        let visibleCommitted = committedTail.count < committed.count && !committedTail.isEmpty
            ? "…" + String(committedTail) : String(committedTail)
        let next = Transcript(committed: visibleCommitted, partial: visiblePartial)
        if next != transcript { transcript = next }
    }

    func markRecordingStarted() {
        if recordingStarted == nil { recordingStarted = Date() }
    }

    func updateLevel(_ level: Float) {
        if !preparingAudio { markRecordingStarted() }
        let bounded = level.isFinite ? min(1, max(0, level)) : 0
        let response: Float = bounded > smoothedLevel ? 0.72 : 0.34
        smoothedLevel += (bounded - smoothedLevel) * response
        levels = Array(levels.dropFirst()) + [smoothedLevel]
    }
}

private struct DictationDisplay: View {
    @ObservedObject var state: DictationDisplayState
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.colorSchemeContrast) private var contrast

    private let ink = Color(red: 0.065, green: 0.080, blue: 0.082)
    private let accent = Color(red: 0.58, green: 0.93, blue: 0.82)
    private let amber = Color(red: 1, green: 0.67, blue: 0.44)
    private let panelShape = RoundedRectangle(cornerRadius: 22, style: .continuous)

    private var statusTitle: String {
        if state.preparingAudio { return "Подготовка" }
        if state.deferredTranscription, state.phase == .finishing { return "Сохраняю аудио" }
        return state.phase.title
    }

    private var statusColor: Color {
        if state.preparingAudio { return .white.opacity(0.82) }
        return state.phase == .notice ? .white : accent
    }

    var body: some View {
        styledContent
            .environment(\.colorScheme, .dark)
            .scaleEffect(reduceMotion || state.isPresented ? 1 : 0.965, anchor: .bottom)
            .animation(reduceMotion ? nil : .spring(response: 0.25, dampingFraction: 0.86), value: state.isPresented)
    }

    @ViewBuilder
    private var styledContent: some View {
        #if compiler(>=6.2)
        if #available(macOS 26, *), !reduceTransparency {
            content
                .background { panelShape.fill(ink.opacity(0.42)) }
                .glassEffect(.regular.tint(ink.opacity(0.56)), in: panelShape)
        } else {
            fallbackContent
        }
        #else
        fallbackContent
        #endif
    }

    private var content: some View {
        VStack(alignment: .leading, spacing: 8) {
            header
            transcript.padding(.top, 8)
            if let notice = state.sourceNotice {
                Label(notice, systemImage: "exclamationmark.circle")
                    .font(.system(size: 11))
                    .foregroundStyle(amber)
                    .lineLimit(2)
            } else if state.deferredTranscription && !state.transcript.isEmpty && state.phase == .listening {
                Text("Fari попробует расшифровать звук позже.")
                    .font(.system(size: 12))
                    .foregroundStyle(.white.opacity(0.82))
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 13)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private var fallbackContent: some View {
        content
        .background {
            panelShape.fill(ink.opacity(reduceTransparency ? 1 : 0.78))
                .background {
                    if !reduceTransparency {
                        panelShape.fill(.regularMaterial)
                    }
                }
        }
        .overlay {
            panelShape.strokeBorder(.white.opacity(contrast == .increased ? 0.52 : 0.15), lineWidth: 1)
        }
    }

    private var header: some View {
        HStack(spacing: 8) {
            if state.phase != .notice {
                GlongSprite(pose: state.phase.isProcessing ? .review : .listen, animated: state.isPresented)
                    .frame(width: 33, height: 35)
                    .rotationEffect(.degrees(reduceMotion || state.phase != .listening ? 0 : -5 * Double(state.levels.last ?? 0)), anchor: .bottom)
            }
            statusCapsule.fixedSize()
            if !state.preparingAudio && (state.phase == .listening || state.phase == .finishing) {
                AudioWave(levels: state.levels, tint: accent, mirrored: !reduceMotion)
                    .frame(minWidth: 32, maxWidth: 112, minHeight: 22, maxHeight: 22)
                    .frame(maxWidth: .infinity)
                    .opacity(state.phase == .finishing ? 0.44 : 1)
                    .animation(reduceMotion ? nil : .easeOut(duration: 0.15), value: state.phase)
                    .accessibilityHidden(true)
            } else {
                Spacer(minLength: 0)
            }
            if state.phase == .listening {
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 5) {
                        Text(state.activationMode.finishHint).font(.system(size: 11))
                        shortcutKey
                    }
                    .fixedSize()
                    shortcutKey
                }
                .layoutPriority(1)
                .foregroundStyle(.white.opacity(0.80))
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(state.activationMode.finishHint + " " + state.shortcutDescription +
                    (state.deferredTranscription ? ", чтобы завершить запись" : ", чтобы вставить текст"))
            }
            if state.phase == .styling {
                Color.clear.frame(width: DictationDisplayState.originalButtonWidth, height: 26)
                    .accessibilityHidden(true)
            } else if state.audioTitle != nil {
                Color.clear.frame(width: DictationDisplayState.sourceButtonWidth, height: 26)
                    .accessibilityHidden(true)
            }
        }
        .frame(height: 26)
    }

    private var shortcutKey: some View {
        Text(state.shortcutHint)
            .font(.system(size: 12, weight: .semibold))
            .lineLimit(1)
            .padding(.horizontal, 5)
            .frame(minWidth: 21, minHeight: 21)
            .background(.white.opacity(0.10), in: RoundedRectangle(cornerRadius: 6))
    }

    @ViewBuilder
    private var statusCapsule: some View {
        #if compiler(>=6.2)
        if #available(macOS 26, *), !reduceTransparency {
            statusContent
                .glassEffect(.regular.tint(statusColor.opacity(0.12)), in: Capsule())
        } else {
            fallbackStatusCapsule
        }
        #else
        fallbackStatusCapsule
        #endif
    }

    private var fallbackStatusCapsule: some View {
        statusContent
            .background(statusColor.opacity(0.12), in: Capsule())
    }

    private var statusContent: some View {
        HStack(spacing: 6) {
            if (state.preparingAudio || state.phase.isProcessing) && !reduceMotion {
                ProgressView()
                    .controlSize(.mini)
                    .scaleEffect(0.72)
                    .frame(width: 12, height: 12)
                    .accessibilityHidden(true)
            } else {
                Circle()
                    .fill(statusColor)
                    .frame(width: 6, height: 6)
                    .accessibilityHidden(true)
            }
            Group {
                if state.phase == .listening, !state.preparingAudio, state.isPresented, let start = state.recordingStarted {
                    RecordingDuration(start: start)
                } else {
                    Text(statusTitle)
                }
            }
            .font(.system(size: 12, weight: .semibold))
            .lineLimit(1)
            .foregroundStyle(.white.opacity(0.95))
        }
        .padding(.horizontal, 10)
        .frame(height: 25)
    }

    private var transcript: some View {
        ScrollViewReader { reader in
            ScrollView(.vertical) {
                VStack(alignment: .leading, spacing: 0) {
                    Text(transcriptContent)
                        .font(.system(size: 17, weight: .medium))
                        .lineSpacing(4)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.disabled)
                    Color.clear.frame(height: 1).id("transcript-end")
                        .accessibilityHidden(true)
                }
                .padding(.horizontal, 1)
            }
            .scrollIndicators(.hidden)
            .onChange(of: state.transcript) { _, _ in
                reader.scrollTo("transcript-end", anchor: .bottom)
            }
        }
    }

    private var transcriptContent: AttributedString {
        let transcript = state.transcript
        guard !transcript.isEmpty else {
            let prompt: String
            if state.preparingAudio {
                prompt = state.audioSymbol.hasPrefix("mic") ? "Подключаю микрофон…" : "Подключаю источник звука…"
            } else if state.deferredTranscription {
                prompt = state.phase == .finishing
                    ? "Fari попробует расшифровать звук позже."
                    : "Запись продолжается. Fari попробует расшифровать звук позже."
            } else if state.phase == .finishing {
                prompt = "Собираю расшифровку…"
            } else {
                prompt = state.audioSymbol.hasPrefix("mic") ? "Говорите…" : "Слушаю звук…"
            }
            var placeholder = AttributedString(prompt)
            placeholder.foregroundColor = .white.opacity(0.76)
            return placeholder
        }
        var committed = AttributedString(transcript.committed)
        committed.foregroundColor = .white.opacity(0.96)
        var partial = AttributedString(transcript.partial)
        partial.foregroundColor = Color(red: 0.80, green: 0.95, blue: 0.90).opacity(0.91)
        if !transcript.committed.isEmpty, !transcript.partial.isEmpty,
           transcript.committed.last?.isWhitespace == false, transcript.partial.first?.isWhitespace == false {
            committed.append(AttributedString(" "))
        }
        committed.append(partial)
        return committed
    }
}

private struct RecordingDuration: View {
    let start: Date

    var body: some View {
        TimelineView(.periodic(from: start, by: 1)) { context in
            let elapsed = max(0, Int(context.date.timeIntervalSince(start)))
            let time = elapsed < 3600
                ? String(format: "%d:%02d", elapsed / 60, elapsed % 60)
                : String(format: "%d:%02d:%02d", elapsed / 3600, elapsed / 60 % 60, elapsed % 60)
            Text("Запись " + time).monospacedDigit()
        }
    }
}

private struct DictationOriginalButton: View {
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Label("Вставить оригинал", systemImage: "arrow.turn.down.left")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.white.opacity(0.96))
                .frame(width: DictationDisplayState.originalButtonWidth, height: 25)
                .background(.white.opacity(0.15), in: Capsule())
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .accessibilityIdentifier("fari.hud.insertOriginal")
        .help("Вставить распознанный текст без обработки")
    }
}

private struct DictationSourceButton: View {
    @ObservedObject var state: DictationDisplayState
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 4) {
                if state.sourceChanging {
                    ProgressView().controlSize(.mini)
                } else {
                    Image(systemName: state.audioSymbol)
                }
                Text(state.audioTitle ?? "Источник")
                    .lineLimit(1)
                    .truncationMode(.tail)
                Image(systemName: "chevron.up.chevron.down")
                    .font(.system(size: 7, weight: .semibold))
            }
            .font(.system(size: 10, weight: .semibold))
            .padding(.horizontal, 6)
            .frame(width: DictationDisplayState.sourceButtonWidth, height: 25)
            .background(.white.opacity(0.13), in: Capsule())
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .foregroundStyle(.white.opacity(state.sourceChanging ? 0.6 : 0.94))
        .disabled(state.sourceChanging)
        .accessibilityLabel("Источник звука")
        .accessibilityValue(state.sourceChanging ? "Подключаю источник" : state.audioTitle ?? "")
        .help("Сменить источник звука")
    }
}

private struct DictationSourcePicker: View {
    @ObservedObject var state: DictationDisplayState
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    let dismiss: () -> Void
    let choose: (LiveAudioRoute) -> Void

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 16)
        VStack(spacing: 7) {
            HStack {
                Text("Источник звука")
                    .font(.system(size: 12, weight: .semibold))
                    .accessibilityAddTraits(.isHeader)
                Spacer()
                Button(action: dismiss) { Image(systemName: "xmark.circle.fill") }
                    .buttonStyle(.plain)
                    .foregroundStyle(.white.opacity(0.65))
                    .accessibilityLabel("Закрыть выбор источника")
            }
            .padding(.horizontal, 4)
            ScrollView {
                VStack(spacing: 2) {
                    ForEach(state.audioOptions) { option in
                        Button { choose(option.route) } label: {
                            HStack(spacing: 8) {
                                Image(systemName: option.symbol).frame(width: 15)
                                Text(option.title)
                                    .lineLimit(1)
                                    .truncationMode(.tail)
                                Spacer(minLength: 4)
                                if option.selected {
                                    Image(systemName: "checkmark").font(.system(size: 9, weight: .bold))
                                }
                            }
                            .font(.system(size: 12))
                            .padding(.horizontal, 8)
                            .frame(minHeight: 27)
                            .background(.white.opacity(option.selected ? 0.12 : 0.04), in: RoundedRectangle(cornerRadius: 7))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(option.selected ? .isSelected : [])
                    }
                }
            }
        }
        .padding(9)
        .foregroundStyle(.white.opacity(0.95))
        .background {
            shape.fill(Color(red: 0.08, green: 0.11, blue: 0.15).opacity(reduceTransparency ? 1 : 0.90))
                .background { if !reduceTransparency { shape.fill(.regularMaterial) } }
        }
        .overlay { shape.strokeBorder(.white.opacity(0.21), lineWidth: 1) }
        .environment(\.colorScheme, .dark)
    }
}

private struct AudioWave: View {
    let levels: [Float]
    let tint: Color
    let mirrored: Bool

    var body: some View {
        Canvas { context, size in
            guard levels.count > 1 else { return }
            let center = size.height / 2
            let width = size.width / Double(levels.count - 1)
            var baseline = Path()
            baseline.move(to: CGPoint(x: 0, y: center))
            baseline.addLine(to: CGPoint(x: size.width, y: center))
            context.stroke(baseline, with: .color(tint.opacity(0.21)), lineWidth: 1)

            var upper = Path()
            var lower = Path()
            for (index, level) in levels.enumerated() {
                let height = max(0.40, CGFloat(level) * (center - 1.2))
                let x = width * Double(index)
                let above = CGPoint(x: x, y: center - height)
                let below = CGPoint(x: x, y: center + height * 0.82)
                if index == 0 {
                    upper.move(to: above)
                    lower.move(to: below)
                } else {
                    upper.addLine(to: above)
                    lower.addLine(to: below)
                }
            }
            let stroke = StrokeStyle(lineWidth: 1.15, lineCap: .round, lineJoin: .round)
            context.stroke(upper, with: .color(tint.opacity(0.96)), style: stroke)
            if mirrored {
                context.stroke(lower, with: .color(tint.opacity(0.45)), style: stroke)
            }
            if let last = levels.last {
                let radius = 1.4 + CGFloat(last) * 0.7
                let dot = CGRect(x: size.width - 2 * radius, y: center - radius, width: 2 * radius, height: 2 * radius)
                context.fill(Path(ellipseIn: dot), with: .color(tint))
            }
        }
    }
}
