import SwiftUI

struct AudioFileOverview: Sendable {
    let duration: Double
    let levels: [CGFloat]

    /// Sample a bounded set of short seek windows. A long recording never needs a second full decode.
    static func read(_ url: URL) async -> Self? {
        let cancellation = MediaAudioCancellation()
        let task = Task.detached(priority: .utility) { () -> Self? in
            guard !Task.isCancelled,
                  let decoder = try? MediaAudioDecoder(file: url, cancellation: cancellation),
                  let duration = decoder.duration, duration.isFinite, duration > 0 else { return nil }
            let windows = duration <= 8 ? 1 : 8
            let bins = max(1, min(72, Int(ceil(min(8, duration) * 16)))) / windows
            let span = windows == 1 ? duration : min(0.35, duration / Double(windows))
            var levels: [CGFloat] = []
            do {
                for window in 0..<windows {
                    try Task.checkCancellation()
                    let center = duration * (Double(window) + 0.5) / Double(windows)
                    let start = max(0, center - span / 2)
                    var energy = [Double](repeating: 0, count: bins)
                    var counts = [Int](repeating: 0, count: bins)
                    let expected = max(1, Int((span * 16_000).rounded()))
                    var index = 0
                    try decoder.stream(startTime: start, duration: span) { samples, _ in
                        try Task.checkCancellation()
                        for sample in samples {
                            let bin = min(bins - 1, index * bins / expected)
                            if sample.isFinite {
                                energy[bin] += Double(sample) * Double(sample)
                                counts[bin] += 1
                            }
                            index += 1
                        }
                    }
                    guard index > 0 else { return Self(duration: duration, levels: []) }
                    levels += zip(energy, counts).map { CGFloat(sqrt($0 / Double(max(1, $1)))) }
                }
            } catch {
                return Task.isCancelled ? nil : Self(duration: duration, levels: [])
            }
            let peak = max(0.01, levels.max() ?? 1)
            return Self(duration: duration, levels: levels.map { sqrt(min(1, $0 / peak)) })
        }
        return await withTaskCancellationHandler(operation: { await task.value }, onCancel: {
            task.cancel()
            cancellation.cancel()
        })
    }
}

/// A time inspector. Its marker is independent of the recognizer's actual file-read progress.
@MainActor
struct AudioFileTimeline: View {
    let overview: AudioFileOverview?
    let fraction: Double?
    var completed = false
    var processing = false
    var accent: Color = .accentColor
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.layoutDirection) private var direction
    @StateObject private var probe = TimeProbe()
    @GestureState private var drag: DragGesture.Value?

    private var read: Double? { fraction.flatMap { $0.isFinite ? min(1, max(0, $0)) : nil } }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            GeometryReader { area in
                let width = max(1, area.size.width)
                let pointer = drag?.location ?? probe.hover
                let slot = pointer.map { fractionAt($0.x, width: width) } ?? probe.pinned
                let x = direction == .rightToLeft ? 1 - (slot ?? 0) : slot ?? 0
                let strength = reduceMotion || pointer == nil ? 0.0 : (drag == nil ? 0.42 : 1)
                let offset = (!reduceMotion && drag != nil) ? min(1, max(-1, (drag?.translation.height ?? 0) / 24)) : 0
                let bars = TimelineBars(levels: overview?.levels ?? [], marker: x, strength: strength,
                                        pull: offset, rtl: direction == .rightToLeft)
                let rest = completed ? 1 : read ?? 0
                let location = drag.map { fractionAt($0.location.x, width: width) } ?? probe.landing ?? rest
                let spriteX = 21 + max(0, width - 42) * (direction == .rightToLeft ? 1 - location : location)
                let pose: GlongPose = drag != nil ? (probe.facingRight ? .runRight : .runLeft)
                    : probe.releasePose ?? (processing ? .listen : completed ? .review : .idle)
                ZStack {
                    ZStack(alignment: .leading) {
                        bars.fill(.secondary.opacity(0.31))
                        if let read {
                            bars.fill(accent)
                                .mask(alignment: .leading) { Rectangle().frame(width: width * read) }
                        }
                        if let slot {
                            Capsule().fill(.primary.opacity(0.72)).frame(width: 1.5, height: 25)
                                .position(x: min(width - 1, max(1, direction == .rightToLeft ? (1 - slot) * width : slot * width)), y: 14)
                        }
                    }
                    .frame(height: 28)
                    .position(x: width / 2, y: area.size.height - 14)
                    GlongSprite(pose: pose, animated: !reduceMotion && (drag != nil || probe.releasePose != nil || processing))
                        .frame(width: 40, height: 42)
                        .position(x: spriteX, y: 21)
                        .animation(reduceMotion || drag != nil ? nil : .spring(response: 0.38, dampingFraction: 0.75), value: spriteX)
                        .allowsHitTesting(false)
                }
                .animation(reduceMotion ? nil : .spring(response: 0.23, dampingFraction: 0.78), value: strength)
                .animation(reduceMotion ? nil : .interactiveSpring(response: 0.12, dampingFraction: 0.8), value: offset)
                .contentShape(Rectangle())
                .onContinuousHover { phase in
                    switch phase {
                    case .active(let point): probe.hover = point
                    case .ended: probe.hover = nil
                    }
                }
                .gesture(DragGesture(minimumDistance: 0)
                    .updating($drag) { value, state, _ in state = value }
                    .onChanged { value in probe.moving(to: value.location.x) }
                    .onEnded { value in
                        probe.released(at: fractionAt(value.location.x, width: width), tapped: abs(value.translation.width) < 4)
                    })
                .onChange(of: slot) { _, value in probe.displayPosition = value }
            }
            .frame(height: 68)
            HStack(spacing: 6) {
                if processing && read == nil {
                    ProgressView().controlSize(.small)
                    Text("Чтение файла…")
                } else if let read {
                    Text("Прочитано \(Int(read * 100))%")
                } else { Text("Звуковая дорожка") }
                Spacer(minLength: 4)
                if let duration = overview?.duration {
                    if let position = probe.displayPosition {
                        Text("Позиция \(Self.clock(duration * position)) / \(Self.clock(duration))")
                    } else if let read {
                        Text(Self.clock(read * duration) + " / " + Self.clock(duration))
                    } else { Text(Self.clock(duration)) }
                }
            }
            .font(.caption.monospacedDigit()).foregroundStyle(.secondary)
        }
        .focusable()
        .onMoveCommand { move in
            switch move {
            case .left: moveProbe(direction == .rightToLeft ? 1 : -1)
            case .right: moveProbe(direction == .rightToLeft ? -1 : 1)
            default: break
            }
        }
        .onExitCommand { probe.clear() }
        .help("Веди мышью по шкале, чтобы посмотреть время записи. Щелчок закрепляет метку, Esc снимает ее.")
        .accessibilityRepresentation {
            if overview?.duration == nil {
                Text(processing ? "Чтение звуковой дорожки" : "Звуковая дорожка")
            } else {
                Slider(value: Binding(
                    get: { probe.displayPosition ?? probe.pinned ?? read ?? 0 },
                    set: { setProbe($0) }
                ), in: 0...1, step: 1 / max(1, overview?.duration ?? 100)) {
                    Text("Время звуковой дорожки")
                }
                .accessibilityValue(accessibilityValue)
            }
        }
    }

    private func fractionAt(_ x: CGFloat, width: CGFloat) -> Double {
        let value = min(1, max(0, x / width))
        return direction == .rightToLeft ? 1 - value : value
    }

    private func moveProbe(_ step: Double) {
        let span = max(1, overview?.duration ?? 100)
        setProbe((probe.pinned ?? read ?? 0) + step / span)
    }

    private func setProbe(_ position: Double) {
        probe.hover = nil
        probe.pinned = min(1, max(0, position))
        probe.displayPosition = probe.pinned
    }

    private var accessibilityValue: String {
        var parts: [String] = []
        if let read { parts.append("Прочитано \(Int(read * 100)) процентов") }
        if let duration = overview?.duration {
            if let position = probe.displayPosition { parts.append("Метка " + Self.clock(position * duration)) }
            parts.append("Длительность " + Self.clock(duration))
        }
        return parts.joined(separator: ", ")
    }

    private static func clock(_ seconds: Double) -> String {
        let time = max(0, Int(seconds))
        if time >= 3600 { return String(format: "%d:%02d:%02d",time / 3600,time / 60 % 60,time % 60) }
        return String(format: "%d:%02d",time / 60,time % 60)
    }

    private final class TimeProbe: ObservableObject {
        @Published var hover: CGPoint?
        @Published var pinned: Double?
        @Published var displayPosition: Double?
        @Published var facingRight = true
        @Published var landing: Double?
        @Published var releasePose: GlongPose?
        private var previousX: CGFloat?
        private var settle: Task<Void, Never>?

        func moving(to x: CGFloat) {
            if previousX == nil {
                settle?.cancel()
                landing = nil
                releasePose = nil
            }
            if let previousX, abs(x - previousX) > 0.6 { facingRight = x > previousX }
            previousX = x
        }

        func released(at slot: Double, tapped: Bool) {
            previousX = nil
            hover = nil
            pinned = slot
            displayPosition = slot
            landing = slot
            releasePose = tapped ? .wave : .jump
            settle?.cancel()
            settle = Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: 420_000_000)
                guard !Task.isCancelled else { return }
                self?.landing = nil
                try? await Task.sleep(nanoseconds: 380_000_000)
                if !Task.isCancelled { self?.releasePose = nil }
            }
        }

        func clear() { hover = nil; pinned = nil; displayPosition = nil }
    }
}

private struct TimelineBars: Shape {
    let levels: [CGFloat]
    var marker: CGFloat
    var strength: CGFloat
    var pull: CGFloat
    let rtl: Bool

    var animatableData: AnimatablePair<CGFloat, CGFloat> {
        get { .init(strength, pull) }
        set { strength = newValue.first; pull = newValue.second }
    }

    func path(in rect: CGRect) -> Path {
        var path = Path()
        guard !levels.isEmpty else {
            path.addRoundedRect(in: CGRect(x: 0, y: rect.midY - 1, width: rect.width, height: 2), cornerSize: CGSize(width: 1,height: 1))
            return path
        }
        let step = rect.width / CGFloat(levels.count)
        let barWidth = min(5, step * 0.62)
        for i in levels.indices {
            let x = step * (CGFloat(i) + 0.5)
            let delta = (x - marker * rect.width) / 32
            let influence = exp(-1.6 * delta * delta) * strength
            let amplitude = levels[rtl ? levels.count - 1 - i : i]
            let h = min(rect.height - 4, max(2, 2 + amplitude * (rect.height * 0.57) * (1 + 0.65 * influence)))
            let y = rect.midY + pull * 3 * influence - h / 2
            let bar = CGRect(x: x - barWidth / 2, y: y, width: barWidth, height: h)
            path.addRoundedRect(in: bar, cornerSize: CGSize(width: barWidth / 2, height: barWidth / 2))
        }
        return path
    }
}
