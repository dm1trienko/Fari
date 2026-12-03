import AppKit
import SwiftUI

extension View {
    func dictationButton(prominent: Bool = false) -> some View {
        modifier(DictationButtonAppearance(prominent: prominent))
    }

    func glassRim(prominent: Bool = false) -> some View {
        modifier(FariGlassRim(prominent: prominent))
    }
}

private struct DictationButtonAppearance: ViewModifier {
    let prominent: Bool
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency

    @ViewBuilder func body(content: Content) -> some View {
        if #available(macOS 26.0, *), !reduceTransparency {
            content.buttonStyle(FariGlassButtonStyle(prominent: prominent))
        } else if prominent {
            content.buttonStyle(.borderedProminent)
        } else {
            content.buttonStyle(.bordered)
        }
    }
}

@available(macOS 26.0, *)
private struct FariGlassButtonStyle: ButtonStyle {
    let prominent: Bool
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: prominent ? 13 : 12, weight: .semibold))
            .foregroundStyle(Color(nsColor: .labelColor))
            .lineLimit(1)
            .padding(.horizontal, prominent ? 17 : 12)
            .frame(minHeight: prominent ? 34 : 29)
            .contentShape(Capsule())
            .glassEffect(prominent ? .regular.tint(.mint.opacity(0.35)) : .regular,
                         in: Capsule())
            .glassRim(prominent: prominent)
            .modifier(ElasticButtonMotion(pressed: configuration.isPressed))
            .opacity(enabled ? 1 : 0.43)
    }
}

private struct ElasticButtonMotion: ViewModifier {
    let pressed: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.isEnabled) private var enabled
    @StateObject private var pointer = ButtonPointer()

    func body(content: Content) -> some View {
        let pose = enabled && !reduceMotion ? pointer.pose : .rest
        let isPressed = enabled && !reduceMotion && (pressed || pose.held)
        return ZStack {
            // Keep the grab sensor and the native button fixed. Only this glass face moves.
            content
                .scaleEffect(x: pose.scaleX(pressed: isPressed), y: pose.scaleY(pressed: isPressed),
                             anchor: pose.anchor)
                .offset(x: pose.x, y: pose.y)
                .opacity(reduceMotion && pressed ? 0.79 : 1)
        }
        .contentShape(.interaction, Capsule())
        .background {
            if enabled && !reduceMotion {
                ButtonPointerSurface(pointer: pointer).allowsHitTesting(false).accessibilityHidden(true)
            }
        }
    }
}

private struct ButtonPose: Equatable {
    var x: CGFloat = 0
    var y: CGFloat = 0
    var anchor: UnitPoint = .center
    var held = false
    static let rest = Self()
    private static let reachX: CGFloat = 6.8
    private static let reachY: CGFloat = 5.0

    static func drag(_ translation: CGSize, anchor: UnitPoint) -> Self {
        // Soft resistance has no dead zone and no clipping edge on reversal.
        Self(x: reachX * tanh(translation.width / 15),
             y: reachY * tanh(translation.height / 12), anchor: anchor, held: true)
    }

    func scaleX(pressed: Bool) -> CGFloat {
        (pressed ? 0.978 : 1) + (held ? 0.060 : 0.016) * abs(x) / Self.reachX
            - (held ? 0.026 : 0.008) * abs(y) / Self.reachY
    }

    func scaleY(pressed: Bool) -> CGFloat {
        (pressed ? 0.978 : 1) + (held ? 0.107 : 0.025) * abs(y) / Self.reachY
            - (held ? 0.050 : 0.012) * abs(x) / Self.reachX
    }
}

@MainActor
private final class ButtonPointer: ObservableObject {
    @Published private(set) var pose = ButtonPose.rest

    func follow(_ next: ButtonPose) {
        guard pose != next else { return }
        var transaction = Transaction(animation: nil)
        transaction.disablesAnimations = true
        withTransaction(transaction) { pose = next }
    }

    func settle() {
        guard pose != .rest else { return }
        withAnimation(.spring(response: 0.23, dampingFraction: 0.96)) { pose = .rest }
    }
}

private struct ButtonPointerSurface: NSViewRepresentable {
    let pointer: ButtonPointer
    func makeNSView(context: Context) -> ButtonPointerView {
        let view = ButtonPointerView(frame: .zero)
        view.pointer = pointer
        return view
    }
    func updateNSView(_ view: ButtonPointerView, context: Context) { view.pointer = pointer }
    static func dismantleNSView(_ view: ButtonPointerView, coordinator: ()) {
        ButtonPointerRouter.shared.remove(view)
    }
}

private final class ButtonPointerView: NSView {
    weak var pointer: ButtonPointer?
    private var tracking: NSTrackingArea?

    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if let window {
            window.acceptsMouseMovedEvents = true
            ButtonPointerRouter.shared.add(self)
        } else {
            ButtonPointerRouter.shared.remove(self)
        }
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking { removeTrackingArea(tracking) }
        let area = NSTrackingArea(rect: .zero, options: [.inVisibleRect, .mouseEnteredAndExited, .activeAlways],
                                  owner: self, userInfo: nil)
        addTrackingArea(area)
        tracking = area
    }

    override func mouseExited(with event: NSEvent) { ButtonPointerRouter.shared.exit(self) }

    func contains(_ event: NSEvent) -> Bool {
        guard let window, window === event.window, !isHiddenOrHasHiddenAncestor else { return false }
        let point = convert(event.locationInWindow, from: nil)
        return visibleRect.contains(point) &&
            NSBezierPath(roundedRect: bounds, xRadius: bounds.height / 2, yRadius: bounds.height / 2).contains(point)
    }

    func anchor(for event: NSEvent) -> UnitPoint {
        guard bounds.width > 0, bounds.height > 0 else { return .center }
        let point = convert(event.locationInWindow, from: nil)
        let x = min(1, max(0, (point.x - bounds.minX) / bounds.width))
        let y = min(1, max(0, (point.y - bounds.minY) / bounds.height))
        return UnitPoint(x: 0.20 + 0.60 * x, y: 0.20 + 0.60 * (isFlipped ? y : 1 - y))
    }

    func hover(_ event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        guard bounds.width > 0, bounds.height > 0 else { return }
        let x = 2 * (point.x - bounds.midX) / bounds.width
        let y = (isFlipped ? 2 : -2) * (point.y - bounds.midY) / bounds.height
        pointer?.follow(ButtonPose(x: 1.4 * x, y: 1.0 * y))
    }
}

/// A passive local observer sees a held drag beyond the control's bounds. Returning each event
/// unchanged leaves click, keyboard, disabled-state and accessibility handling entirely to Button.
@MainActor
private final class ButtonPointerRouter {
    static let shared = ButtonPointerRouter()
    private let views = NSHashTable<ButtonPointerView>.weakObjects()
    private weak var held: ButtonPointerView?
    private weak var hovered: ButtonPointerView?
    private var origin = NSPoint.zero
    private var grabAnchor = UnitPoint.center
    private var monitor: Any?
    private var windowObserver: NSObjectProtocol?

    func add(_ view: ButtonPointerView) {
        views.add(view)
        guard monitor == nil else { return }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown,.leftMouseDragged,.leftMouseUp,.mouseMoved,.keyDown]) { [weak self] event in
            self?.observe(event)
            return event
        }
        windowObserver = NotificationCenter.default.addObserver(forName: NSWindow.didResignKeyNotification,
                                                              object: nil, queue: .main) { [weak self] note in
            MainActor.assumeIsolated {
                guard let self, let window = note.object as? NSWindow,
                      window === self.held?.window || window === self.hovered?.window else { return }
                self.reset()
            }
        }
    }

    func remove(_ view: ButtonPointerView) {
        views.remove(view)
        if held === view || hovered === view { reset() }
        if views.allObjects.isEmpty {
            if let monitor { NSEvent.removeMonitor(monitor); self.monitor = nil }
            if let windowObserver { NotificationCenter.default.removeObserver(windowObserver); self.windowObserver = nil }
        }
    }

    func exit(_ view: ButtonPointerView) {
        guard held == nil, hovered === view else { return }
        hovered?.pointer?.settle()
        hovered = nil
    }

    private func reset() {
        held?.pointer?.settle()
        hovered?.pointer?.settle()
        held = nil
        hovered = nil
    }

    private func observe(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown:
            reset()
            held = views.allObjects.first { $0.contains(event) }
            origin = screenLocation(event)
            grabAnchor = held?.anchor(for: event) ?? .center
            held?.pointer?.follow(.drag(.zero, anchor: grabAnchor))
        case .leftMouseDragged:
            let point = screenLocation(event)
            let delta = CGSize(width: point.x - origin.x, height: origin.y - point.y)
            held?.pointer?.follow(.drag(delta, anchor: grabAnchor))
        case .leftMouseUp:
            reset()
        case .mouseMoved:
            if held == nil { updateHover(event) }
        case .keyDown where event.keyCode == 53:
            reset()
        default:
            break
        }
    }

    private func updateHover(_ event: NSEvent) {
        let next = views.allObjects.first { $0.contains(event) }
        if next !== hovered { hovered?.pointer?.settle(); hovered = next }
        next?.hover(event)
    }

    private func screenLocation(_ event: NSEvent) -> NSPoint {
        event.window?.convertPoint(toScreen: event.locationInWindow) ?? NSEvent.mouseLocation
    }
}

private struct FariGlassRim: ViewModifier {
    let prominent: Bool
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency

    func body(content: Content) -> some View {
        let dark = scheme == .dark
        let edge = LinearGradient(
            colors: [.white.opacity(dark ? 0.38 : 0.90), Color(nsColor: .labelColor).opacity(dark ? 0.09 : 0.18)],
            startPoint: .topLeading, endPoint: .bottomTrailing
        )
        return content.overlay {
            Capsule().strokeBorder(edge, lineWidth: 0.8).allowsHitTesting(false)
        }
        .shadow(color: .black.opacity(reduceTransparency ? 0 : dark ? 0.28 : 0.13),
                radius: prominent ? 5 : 3, x: 0, y: 2)
    }
}
