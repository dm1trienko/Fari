import SwiftUI

struct DictationGlassToggleStyle: ToggleStyle {
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    @ViewBuilder
    func makeBody(configuration: Configuration) -> some View {
        if #available(macOS 26, *), !reduceTransparency, !reduceMotion {
            GlassSwitch(configuration: configuration)
        } else {
            Toggle(configuration).toggleStyle(.switch)
        }
    }
}

@available(macOS 26, *)
private struct GlassSwitch: View {
    let configuration: ToggleStyleConfiguration
    @Environment(\.isEnabled) private var enabled
    @Environment(\.layoutDirection) private var layoutDirection
    @FocusState private var focused: Bool
    @GestureState private var tracking = false
    @StateObject private var pointer = SwitchPointer()

    private let travel: CGFloat = 17
    private let spring = Animation.spring(response: 0.23, dampingFraction: 0.97)
    private var direction: CGFloat { layoutDirection == .leftToRight ? 1 : -1 }

    var body: some View {
        HStack(spacing: 10) {
            configuration.label
                .frame(maxWidth: .infinity, alignment: .leading)
                .contentShape(Rectangle())
                .onTapGesture { if enabled { withAnimation(spring) { configuration.isOn.toggle() } } }
            track
        }
        .opacity(enabled ? 1 : 0.5)
        .focusable(enabled, interactions: .activate)
        .focused($focused)
        .focusEffectDisabled()
        .onKeyPress(.space) {
            guard enabled else { return .ignored }
            withAnimation(spring) { configuration.isOn.toggle() }
            return .handled
        }
        .accessibilityRepresentation { Toggle(configuration).toggleStyle(.switch) }
    }

    private var track: some View {
        let current = enabled ? pointer.drag : nil
        let pose = SwitchPose(
            isOn: current?.startedOn ?? configuration.isOn,
            translation: current?.translation,
            travel: travel,
            direction: direction
        )
        return ZStack {
            Capsule().fill(.secondary.opacity(0.25))
            Capsule().fill(StudioColor.accent.opacity(Double(pose.progress)))
            Circle()
                .fill(.white.opacity(0.95))
                .frame(width: 19, height: 19)
                .glassEffect(.regular.tint(.white.opacity(0.20)), in: Circle())
                .scaleEffect(x: pose.scaleX, y: pose.scaleY)
                .offset(x: pose.x, y: pose.y)
                .allowsHitTesting(false)
        }
        .frame(width: 42, height: 25)
        .overlay {
            if focused {
                Capsule().strokeBorder(Color(nsColor: .keyboardFocusIndicatorColor), lineWidth: 2)
                    .padding(-3)
            }
        }
        .contentShape(Rectangle())
        .gesture(trackGesture, isEnabled: enabled)
        .onChange(of: enabled) { _, enabled in
            if !enabled { settle() }
        }
        .onChange(of: tracking) { _, tracking in
            guard !tracking, let id = pointer.drag?.id else { return }
            // GestureState can reset before onEnded, or without it when macOS cancels tracking.
            DispatchQueue.main.async {
                if pointer.drag?.id == id { settle() }
            }
        }
    }

    private var trackGesture: some Gesture {
        DragGesture(minimumDistance: 0, coordinateSpace: .global)
            .updating($tracking) { _, tracking, _ in tracking = true }
            .onChanged { value in
                guard enabled else { return }
                var current = pointer.drag ?? SwitchDrag(startedOn: configuration.isOn)
                current.move(to: value.translation)
                withTransaction(Transaction(animation: nil)) { pointer.drag = current }
            }
            .onEnded { value in
                guard enabled else { return }
                var current = pointer.drag ?? SwitchDrag(startedOn: configuration.isOn)
                current.move(to: value.translation)
                settle(on: current.destination(travel: travel, direction: direction))
            }
    }

    private func settle(on destination: Bool? = nil) {
        withAnimation(spring) {
            if let destination, destination != configuration.isOn {
                configuration.isOn = destination
            }
            pointer.drag = nil
        }
    }
}

private final class SwitchPointer: ObservableObject {
    @Published var drag: SwitchDrag?
}

private struct SwitchDrag {
    private enum Axis { case horizontal, vertical }
    private static let axisBias: CGFloat = 1.15

    let id = UUID()
    let startedOn: Bool
    private(set) var translation: CGSize = .zero
    private var axis: Axis?
    private var leftClickSlop = false

    init(startedOn: Bool) {
        self.startedOn = startedOn
    }

    mutating func move(to translation: CGSize) {
        self.translation = translation
        let x = abs(translation.width)
        let y = abs(translation.height)
        leftClickSlop = leftClickSlop || max(x, y) >= 3
        guard axis == nil, max(x, y) >= 5 else { return }
        if x > y * Self.axisBias { axis = .horizontal }
        if y > x * Self.axisBias { axis = .vertical }
    }

    func destination(travel: CGFloat, direction: CGFloat) -> Bool? {
        guard leftClickSlop else { return !startedOn }
        guard axis == .horizontal, abs(translation.width) > abs(translation.height) * Self.axisBias else { return nil }
        let start = startedOn ? travel : 0
        return start + direction * translation.width >= travel / 2
    }
}

private struct SwitchPose {
    let x: CGFloat
    let y: CGFloat
    let scaleX: CGFloat
    let scaleY: CGFloat
    let progress: CGFloat

    init(isOn: Bool, translation: CGSize?, travel: CGFloat, direction: CGFloat) {
        let halfTravel = travel / 2
        let desiredX = (isOn ? halfTravel : -halfTravel) * direction + (translation?.width ?? 0)
        let trackX = min(halfTravel, max(-halfTravel, desiredX))
        let horizontalLimit: CGFloat = 4.7
        let verticalLimit: CGFloat = 4.1
        let overhang = horizontalLimit * tanh((desiredX - trackX) / horizontalLimit)
        x = trackX + overhang
        y = verticalLimit * tanh((translation?.height ?? 0) / 12)
        let horizontalStretch = abs(overhang) / horizontalLimit
        let verticalStretch = abs(y) / verticalLimit
        let pressScale: CGFloat = translation == nil ? 1 : 1.028
        scaleX = pressScale + 0.140 * horizontalStretch - 0.067 * verticalStretch
        scaleY = pressScale + 0.142 * verticalStretch - 0.062 * horizontalStretch
        progress = (direction * trackX + halfTravel) / travel
    }
}
