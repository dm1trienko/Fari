import SwiftUI

/// The idle file emblem is a field of dots shaped like an audio waveform.
struct SoundParticles: View {
    let color: Color
    var acceptingFile: Bool

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @StateObject private var motion = Motion()
    @GestureState private var tracking = false

    private struct Pulse {
        let start = Date()
        let displacement: CGSize
        let flick: CGSize
        let energy: Double
    }

    private final class Motion: ObservableObject {
        @Published var pull: CGSize = .zero
        @Published var pressedAt: Date?
        var pressed: Bool { pressedAt != nil }
        @Published var pointer: CGPoint?
        @Published var pulse: Pulse?
    }

    @ViewBuilder var body: some View {
        if #available(macOS 15, *) {
            field.pointerStyle(motion.pressed ? .grabActive : .grabIdle)
        } else {
            field
        }
    }

    private var field: some View {
        TimelineView(.animation(minimumInterval: 1 / 60, paused: (motion.pulse == nil && !motion.pressed) || reduceMotion)) { clock in
            Canvas { context, size in
                let t = motion.pulse.map { max(0, clock.date.timeIntervalSince($0.start)) } ?? 0
                let decay = exp(-6.3 * t)
                let rebound = decay * cos(13 * t)
                let drift = decay * sin(13 * t)
                let displaced = motion.pulse.map {
                    CGSize(width: $0.displacement.width * rebound + $0.flick.width * drift,
                           height: $0.displacement.height * rebound + $0.flick.height * drift)
                } ?? motion.pull
                let spread = (motion.pulse?.energy ?? 0) * min(1, t * 12) * exp(-3.9 * t)
                let charge = motion.pressedAt.map { min(1, max(0, clock.date.timeIntervalSince($0)) / 0.60) } ?? 0
                draw(context, size: size, offset: reduceMotion ? .zero : displaced,
                     spread: reduceMotion ? 0 : spread, elapsed: t, charge: reduceMotion ? 0 : charge)
            }
        }
        .overlay(alignment: .center) {
            GlongSprite(pose: mascotPose,
                        animated: !reduceMotion && (motion.pressed || motion.pulse != nil || acceptingFile))
                .frame(width: 63, height: 68)
                .offset(x: -56 + (reduceMotion ? 0 : motion.pull.width * 0.25), y: 1)
        }
        // The extra drawing area lets a flick travel beyond the fixed grab target.
        .frame(width: 216, height: 137)
        .frame(width: 162, height: 83)
        .contentShape(.rect(cornerRadius: 22))
        .onContinuousHover { phase in
            switch phase {
            case .active(let point): motion.pointer = CGPoint(x: point.x + 27, y: point.y + 27)
            case .ended: motion.pointer = nil
            }
        }
        .gesture(
            DragGesture(minimumDistance: 0, coordinateSpace: .local)
                .updating($tracking) { _, active, _ in active = true }
                .onChanged { value in
                    if !motion.pressed { motion.pressedAt = Date() }
                    motion.pulse = nil
                    if !reduceMotion {
                        motion.pull = CGSize(width: Self.rubber(value.translation.width, limit: 34),
                                      height: Self.rubber(value.translation.height, limit: 22))
                    }
                }
                .onEnded { value in
                    if !reduceMotion {
                        let dx = value.predictedEndTranslation.width - value.translation.width
                        let dy = value.predictedEndTranslation.height - value.translation.height
                        motion.pulse = Pulse(displacement: motion.pull, flick: CGSize(width: Self.rubber(dx, limit: 35),
                                                                       height: Self.rubber(dy, limit: 18)),
                                      energy: 0.55 + 0.65 * min(1, -(motion.pressedAt?.timeIntervalSinceNow ?? 0) / 0.60))
                    }
                    motion.pressedAt = nil
                    motion.pull = .zero
                }
        )
        .onChange(of: tracking) { _, active in
            if !active && motion.pressed { motion.pressedAt = nil; motion.pull = .zero }
        }
        .onChange(of: reduceMotion) { _, reduced in
            if reduced { motion.pulse = nil; motion.pull = .zero }
        }
        .task(id: motion.pulse?.start) {
            guard motion.pulse != nil else { return }
            do { try await Task.sleep(nanoseconds: 1_100_000_000); motion.pulse = nil }
            catch { /* A fresh gesture superseded this release. */ }
        }
        .accessibilityHidden(true)
    }

    private var mascotPose: GlongPose {
        if acceptingFile { return .wave }
        if motion.pressed { return .listen }
        if motion.pulse != nil { return .jump }
        guard !reduceMotion, let point = motion.pointer else { return .idle }
        // Atlas bearings start straight up and increase clockwise.
        let angle = atan2(point.x - 52, 69.5 - point.y)
        return .look((Int((angle * 8 / .pi).rounded()) + 16) % 16)
    }

    private static func rubber(_ distance: CGFloat, limit: CGFloat) -> CGFloat {
        limit * distance / (abs(distance) + limit * 1.45)
    }

    private func draw(_ context: GraphicsContext, size: CGSize, offset: CGSize, spread: Double, elapsed: Double, charge: Double) {
        let center = CGPoint(x: size.width / 2, y: size.height / 2)
        if spread > 0.015 {
            let radius = 11 + 42 * (1 - exp(-elapsed * 5))
            let rect = CGRect(x: center.x + 26 + offset.width - radius, y: center.y + offset.height - radius * 0.66,
                              width: radius * 2, height: radius * 1.32)
            context.stroke(Path(ellipseIn: rect), with: .color(color.opacity(spread * 0.32)), lineWidth: 0.9)
        }
        let heights = [1, 2, 1, 3, 5, 3, 6, 8, 5, 3, 6, 4, 2, 3, 1, 2, 1]
        for (column, height) in heights.enumerated() {
            for row in -height...height {
                let x = Double(column - heights.count / 2) * 5.85
                let y = Double(row) * 3.8
                let weight = exp(-(x*x / 1900 + y*y / 1100))
                let seed = Double(column * 23 + (row + 8) * 79)
                let angle = atan2(y, x) + 0.3 * sin(seed)
                let radius = spread * (18 + 14 * (1 + sin(seed * 0.73)))
                var px = center.x + 26 + x * (1 - 0.20 * charge) + offset.width * weight + cos(angle) * radius
                var py = center.y + y * (1 - 0.16 * charge) + offset.height * weight + sin(angle) * radius
                    + spread * sin(x * 0.12 - elapsed * 16) * 5
                var proximity = 0.0
                if let pointer = motion.pointer {
                    let dx = px - pointer.x
                    let dy = py - pointer.y
                    proximity = exp(-(dx * dx + dy * dy) / 300)
                    if !reduceMotion && !motion.pressed {
                        px += dx * proximity * 0.65
                        py += dy * proximity * 0.65
                    }
                }
                let edge = Double(abs(row)) / Double(height + 1)
                let strength = max(0.16, 0.97 + 0.18 * charge - 0.62 * edge + (acceptingFile ? 0.14 : proximity * 0.2))
                let diameter = (motion.pressed || acceptingFile ? 3.10 : 2.88) * (1 - 0.20 * edge)
                let rect = CGRect(x: px - diameter / 2, y: py - diameter / 2, width: diameter, height: diameter)
                context.fill(Path(ellipseIn: rect), with: .color(color.opacity(strength)))
            }
        }
    }
}
