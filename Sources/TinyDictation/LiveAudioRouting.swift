import AVFoundation
import Foundation
import os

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
        let start: @MainActor (@escaping Samples, @escaping () -> Void) async throws -> Void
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
        gate.reset(to: nil)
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
        gate.begin(token, microphone: route.source == .microphone)
        let start: @MainActor () async -> Void = { [weak self] in
            guard !Task.isCancelled else { return }
            do {
                try await input.endpoint.start({ [weak self] samples, value in
                    let delivery = gate.submit(from: token, samples: samples, to: submit)
                    guard delivery != .ignored else { return }
                    DispatchQueue.main.async { [weak self] in
                        if delivery == .connected { self?.connected(token, completion: completion) }
                        if gate.isSelected(token) { level(value) }
                    }
                }, { [weak self] in
                    guard let self else { return }
                    if self.active?.token == token {
                        unavailable()
                    } else if self.candidate?.token == token {
                        self.cancelPending()
                        completion(.failure(route.source == .microphone ? LiveInputError.noMicrophoneData
                                                                      : LiveInputError.sourceUnavailable))
                    }
                })
                guard let self, self.candidate?.token == token, !Task.isCancelled else {
                    input.endpoint.stop()
                    return
                }
                if gate.opened(token) {
                    self.connected(token, completion: completion)
                }
            } catch {
                guard let self, self.candidate?.token == token, !Task.isCancelled else {
                    input.endpoint.stop()
                    return
                }
                self.cancelPending()
                completion(.failure(error))
            }
        }
        // On current systems enqueue microphone setup before SwiftUI renders
        // the HUD. Hardware operations themselves run off the main actor.
        #if compiler(>=6.2)
        if #available(macOS 26, *), route.source == .microphone {
            let task = Task.immediate { await start() }
            if candidate?.token == token { opening = task }
            return
        }
        #endif
        opening = Task { await start() }
    }

    private func connected(_ token: UUID, completion: (Result<Void, Error>) -> Void) {
        guard let input = candidate, input.token == token else { return }
        let previous = active
        active = input
        candidate = nil
        opening = nil
        previous?.endpoint.stop()
        completion(.success(()))
    }

    func setMicrophoneGain(_ gain: Float) {
        active?.endpoint.setGain(gain)
        candidate?.endpoint.setGain(gain)
    }

    func stop() {
        gate.reset(to: nil)
        let previous = active
        active = nil
        cancelPending()
        previous?.endpoint.stop()
    }

    func discardActive() {
        gate.discardActive(keeping: candidate?.token)
        let previous = active
        active = nil
        previous?.endpoint.stop()
    }

    func cancelPending() {
        let pending = candidate
        if pending != nil { gate.reset(to: active?.token) }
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
    enum Delivery { case ignored, accepted, connected }

    private struct Pending {
        let token: UUID
        var opened = false
        var hasSamples: Bool
    }

    private let lock = NSLock()
    private var selected: UUID?
    private var pending: Pending?

    func begin(_ token: UUID, microphone: Bool) {
        lock.withLock {
            // A silent application can legitimately have no audio callbacks.
            pending = Pending(token: token, hasSamples: !microphone)
            if selected == nil { selected = token }
        }
    }

    func reset(to token: UUID?) { lock.withLock { selected = token; pending = nil } }
    func discardActive(keeping token: UUID?) { lock.withLock { selected = token } }
    func isSelected(_ token: UUID) -> Bool { lock.withLock { selected == token } }

    // engine.start() and the first verified PCM block may arrive in either
    // order. Only the second event completes the microphone handover.
    func opened(_ token: UUID) -> Bool {
        lock.withLock {
            guard pending?.token == token else { return false }
            pending?.opened = true
            guard pending?.hasSamples == true else { return false }
            selected = token
            pending = nil
            return true
        }
    }

    func submit(from token: UUID, samples: [Float], to submit: ([Float]) -> Void) -> Delivery {
        guard !samples.isEmpty else { return .ignored }
        return lock.withLock {
            var delivery = Delivery.accepted
            if pending?.token == token {
                pending?.hasSamples = true
                if pending?.opened == true {
                    selected = token
                    pending = nil
                    delivery = .connected
                }
            }
            guard selected == token else { return .ignored }
            submit(samples)
            return delivery
        }
    }
}

private enum LiveInputError: LocalizedError {
    case microphonePermission, microphoneMissing, noMicrophoneData, sourceUnavailable

    var errorDescription: String? {
        switch self {
        case .microphonePermission: return "Разреши Fari доступ к микрофону в настройках macOS."
        case .microphoneMissing: return "Микрофон недоступен. Выбери другой источник звука."
        case .noMicrophoneData: return "Микрофон не передает звук. Проверь вход в настройках звука."
        case .sourceUnavailable: return "Источник звука отключен. Выбери другой источник."
        }
    }
}

@MainActor
private final class RoutedMicrophone {
    private final class Capture: @unchecked Sendable {
        let device = MicrophoneCapture()
        let stopped = OSAllocatedUnfairLock(initialState: false)

        func stop() {
            let firstStop = stopped.withLock { flag in
                guard !flag else { return false }
                flag = true
                return true
            }
            if firstStop { RoutedMicrophone.queue.async { [device] in device.stop() } }
        }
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
        let capture = self.capture
        let id = try await Self.openWithRetry {
            try await withCheckedThrowingContinuation { (result: CheckedContinuation<String, Error>) in
                Self.queue.async {
                    result.resume(with: Result {
                        guard !capture.stopped.withLock({ $0 }) else { throw CancellationError() }
                        guard let id = preferredID ?? MicrophoneDevice.defaultInputID() else {
                            throw LiveInputError.microphoneMissing
                        }
                        try capture.device.start(deviceID: id, onUnavailable: {
                            Task { @MainActor in unavailable() }
                        }, consume: consume)
                        return id
                    })
                }
            }
        }
        try Task.checkCancellation()
        activeID = id
    }

    // AirPods, device changes and other clients releasing the input can make
    // the initial format unavailable briefly, before any watchdog is running.
    static func openWithRetry(_ open: () async throws -> String) async throws -> String {
        for delay in [120, 280] {
            try Task.checkCancellation()
            do { return try await open() }
            catch is CancellationError { throw CancellationError() }
            catch { try await Task.sleep(for: .milliseconds(delay)) }
        }
        try Task.checkCancellation()
        return try await open()
    }

    func stop() {
        activeID = nil
        capture.stop()
    }

    func setGain(_ gain: Float) { capture.device.setGain(gain) }

    deinit { capture.stop() }
}
