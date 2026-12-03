import AVFoundation
import Foundation

struct LiveAudioRoute: Equatable {
    let source: LiveAudioSource
    let microphoneID: String?

    init(source: LiveAudioSource, microphoneID: String? = nil) {
        self.source = source
        self.microphoneID = source == .microphone ? microphoneID : nil
    }
}

@MainActor
final class LiveAudioRouting {
    typealias Samples = ([Float], Float) -> Void

    struct Endpoint {
        let start: (@escaping Samples, @escaping () -> Void) async throws -> Void
        let stop: () -> Void
        let microphoneID: () -> String?
        let setGain: (Float) -> Void
    }

    private struct Input {
        let token = UUID()
        let route: LiveAudioRoute
        let endpoint: Endpoint
    }

    private let gate = AudioInputGate()
    private let makeEndpoint: (LiveAudioRoute) -> Endpoint
    private var active: Input?
    private var candidate: Input?
    private var opening: Task<Void, Never>?

    var route: LiveAudioRoute? { active?.route }
    var liveMicrophoneID: String? { active?.endpoint.microphoneID() }
    var pendingRoute: LiveAudioRoute? { candidate?.route }

    init(makeEndpoint: ((LiveAudioRoute) -> Endpoint)? = nil) {
        self.makeEndpoint = makeEndpoint ?? Self.endpoint
    }

    deinit {
        gate.select(nil)
        opening?.cancel()
    }

    func replace(with route: LiveAudioRoute, gain: Float, submit: @escaping ([Float]) -> Void,
                 level: @escaping (Float) -> Void, unavailable: @escaping () -> Void,
                 completion: @escaping (Result<Void, Error>) -> Void) {
        cancelPending()
        let input = Input(route: route, endpoint: makeEndpoint(route))
        candidate = input
        input.endpoint.setGain(gain)
        let token = input.token
        let gate = self.gate
        // A device can produce its first buffers before its async start returns.
        // During a handover the existing source keeps the gate until the new one succeeds.
        if active == nil { gate.select(token) }
        opening = Task { [weak self] in
            guard !Task.isCancelled else { return }
            do {
                try await input.endpoint.start({ samples, value in
                    guard gate.submit(from: token, samples: samples, to: submit) else { return }
                    DispatchQueue.main.async {
                        if gate.isSelected(token) { level(value) }
                    }
                }, { [weak self] in
                    guard let self else { return }
                    if self.active?.token == token {
                        unavailable()
                    } else if self.candidate?.token == token {
                        self.cancelPending()
                        completion(.failure(LiveInputError.sourceUnavailable))
                    }
                })
                guard let self, self.candidate?.token == token, !Task.isCancelled else {
                    input.endpoint.stop()
                    return
                }
                let previous = self.active
                self.active = input
                self.candidate = nil
                self.opening = nil
                gate.select(token)
                previous?.endpoint.stop()
                completion(.success(()))
            } catch {
                gate.deselect(token)
                guard let self, self.candidate?.token == token, !Task.isCancelled else {
                    input.endpoint.stop()
                    return
                }
                self.candidate = nil
                self.opening = nil
                input.endpoint.stop()
                completion(.failure(error))
            }
        }
    }

    func setMicrophoneGain(_ gain: Float) {
        active?.endpoint.setGain(gain)
        candidate?.endpoint.setGain(gain)
    }

    func stop() {
        gate.select(nil)
        let previous = active
        active = nil
        cancelPending()
        previous?.endpoint.stop()
    }

    func discardActive() {
        gate.select(candidate?.token)
        let previous = active
        active = nil
        previous?.endpoint.stop()
    }

    func cancelPending() {
        let pending = candidate
        if let pending { gate.deselect(pending.token) }
        candidate = nil
        opening?.cancel()
        opening = nil
        pending?.endpoint.stop()
    }

    private static func endpoint(_ route: LiveAudioRoute) -> Endpoint {
        switch route.source {
        case .microphone:
            let microphone = RoutedMicrophone()
            return Endpoint(
                start: { consume, unavailable in
                    try await microphone.start(preferredID: route.microphoneID, consume: consume, unavailable: unavailable)
                },
                stop: { microphone.stop() },
                microphoneID: { microphone.activeID },
                setGain: { microphone.setGain($0) }
            )
        case .system, .applications:
            let capture = AppAudioCapture()
            return Endpoint(
                start: { consume, unavailable in
                    capture.onSourceUnavailable = unavailable
                    try await capture.start(source: route.source, consume: consume)
                },
                stop: { capture.stop() },
                microphoneID: { nil },
                setGain: { _ in }
            )
        }
    }
}

private final class AudioInputGate: @unchecked Sendable {
    private let lock = NSLock()
    private var selected: UUID?

    func select(_ token: UUID?) { lock.withLock { selected = token } }
    func deselect(_ token: UUID) { lock.withLock { if selected == token { selected = nil } } }
    func isSelected(_ token: UUID) -> Bool { lock.withLock { selected == token } }

    func submit(from token: UUID, samples: [Float], to submit: ([Float]) -> Void) -> Bool {
        lock.withLock {
            guard selected == token else { return false }
            submit(samples)
            return true
        }
    }
}

private enum LiveInputError: LocalizedError {
    case microphonePermission, microphoneMissing, sourceUnavailable

    var errorDescription: String? {
        switch self {
        case .microphonePermission: return "Разреши Fari доступ к микрофону в настройках macOS."
        case .microphoneMissing: return "Микрофон недоступен. Выбери другой источник звука."
        case .sourceUnavailable: return "Источник звука отключен. Выбери другой источник."
        }
    }
}

@MainActor
private final class RoutedMicrophone {
    private final class Capture: @unchecked Sendable {
        let device = MicrophoneCapture()
    }

    nonisolated private static let queue = DispatchQueue(label: "fari.live-microphone", qos: .userInitiated)
    private let capture = Capture()
    private(set) var activeID: String?

    func start(preferredID: String?, consume: @escaping LiveAudioRouting.Samples, unavailable: @escaping () -> Void) async throws {
        let status = AVCaptureDevice.authorizationStatus(for: .audio)
        if status == .notDetermined {
            guard await AVCaptureDevice.requestAccess(for: .audio) else { throw LiveInputError.microphonePermission }
        } else if status != .authorized {
            throw LiveInputError.microphonePermission
        }
        try Task.checkCancellation()
        guard let id = preferredID ?? MicrophoneDevice.defaultInputID() else { throw LiveInputError.microphoneMissing }
        let capture = self.capture
        try await withCheckedThrowingContinuation { (result: CheckedContinuation<Void, Error>) in
            Self.queue.async {
                result.resume(with: Result {
                    try capture.device.start(deviceID: id, onUnavailable: {
                        Task { @MainActor in unavailable() }
                    }, consume: consume)
                })
            }
        }
        try Task.checkCancellation()
        activeID = id
    }

    func stop() {
        activeID = nil
        let capture = self.capture
        Self.queue.async { capture.device.stop() }
    }

    func setGain(_ gain: Float) { capture.device.setGain(gain) }

    deinit {
        let capture = self.capture
        Self.queue.async { capture.device.stop() }
    }
}
