import SwiftUI
import ImageIO

enum GlongPose: Equatable {
    case idle, runRight, runLeft, wave, jump, listen, review
    case look(Int)

    var row: Int {
        switch self {
        case .idle: return 0
        case .runRight: return 1
        case .runLeft: return 2
        case .wave: return 3
        case .jump: return 4
        case .listen: return 6
        case .review: return 8
        case .look(let sector): return 9 + min(15, max(0, sector)) / 8
        }
    }

    var durations: [Int] {
        switch self {
        case .idle: return [280, 110, 110, 140, 140, 320]
        case .runRight, .runLeft: return [120, 120, 120, 120, 120, 120, 120, 220]
        case .wave: return [140, 140, 140, 280]
        case .jump: return [140, 140, 140, 140, 280]
        case .listen: return [150, 150, 150, 150, 150, 260]
        case .review: return [150, 150, 150, 150, 150, 280]
        case .look: return []
        }
    }

    func column(_ frame: Int) -> Int {
        if case .look(let sector) = self { return min(15, max(0, sector)) % 8 }
        return max(0, min(durations.count - 1, frame))
    }
}

/// The October Glonk atlas has eight columns of 192 by 208 px, in top-down order.
private enum GlongAtlas {
    static let frames: [[CGImage?]] = {
        guard let url = Bundle.main.url(forResource: "Glong", withExtension: "png"),
              let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceThumbnailMaxPixelSize: 1144,
                kCGImageSourceShouldCacheImmediately: true
              ] as CFDictionary),
              image.width == 768, image.height == 1144 else { return [] }
        return (0..<11).map { row in
            (0..<8).map { col in image.cropping(to: CGRect(x: col * 96, y: row * 104, width: 96, height: 104)) }
        }
    }()
}

struct GlongSprite: View {
    let pose: GlongPose
    var animated = true
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    private final class Player: ObservableObject { @Published var frame = 0 }
    @StateObject private var player = Player()

    private struct Playback: Equatable {
        var pose: GlongPose
        var plays: Bool
    }

    var body: some View {
        let playback = Playback(pose: pose, plays: animated && !reduceMotion)
        Group {
            if GlongAtlas.frames.indices.contains(pose.row),
               let cell = GlongAtlas.frames[pose.row][pose.column(playback.plays ? player.frame : 0)] {
                Image(decorative: cell, scale: 2)
                    .interpolation(.high)
                    .resizable()
                    .aspectRatio(192.0 / 208.0, contentMode: .fit)
            } else {
                Color.clear
            }
        }
        .accessibilityHidden(true)
        .allowsHitTesting(false)
        .task(id: playback) {
            player.frame = 0
            let durations = playback.pose.durations
            guard playback.plays, !durations.isEmpty else { return }
            var index = 0
            while !Task.isCancelled {
                do { try await Task.sleep(nanoseconds: UInt64(durations[index]) * 1_000_000) }
                catch { return }
                index = (index + 1) % durations.count
                player.frame = index
            }
        }
    }
}
