import AudioToolbox
import AVFoundation
import CoreAudio
import Foundation
import os

struct MicrophoneDevice: Identifiable, Equatable {
    let id: String
    let name: String

    static func available() -> [MicrophoneDevice] {
        inputs().map(\.device).sorted { left, right in
            let order = left.name.localizedStandardCompare(right.name)
            return order == .orderedSame ? left.id < right.id : order == .orderedAscending
        }
    }

    static func defaultInputID() -> String? {
        guard let device = scalarProperty(kAudioHardwarePropertyDefaultInputDevice, of: AudioObjectID(kAudioObjectSystemObject)),
              device != kAudioObjectUnknown else { return nil }
        return stringProperty(kAudioDevicePropertyDeviceUID, of: device)
    }

    fileprivate static func hardwareID(for uid: String) -> AudioDeviceID? {
        // This is on the hotkey path. Resolve one UID, avoiding a scan of all
        // input and output devices (some Bluetooth and network devices respond slowly).
        var address = propertyAddress(kAudioHardwarePropertyTranslateUIDToDevice)
        var device = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout.size(ofValue: device))
        let qualifier = uid as CFString
        let status = withExtendedLifetime(qualifier) {
            var value = Unmanaged.passUnretained(qualifier)
            return AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address,
                                              UInt32(MemoryLayout.size(ofValue: value)), &value, &size, &device)
        }
        guard status == noErr, device != kAudioObjectUnknown, isAvailableInput(device) else { return nil }
        return device
    }

    fileprivate static func isBluetooth(_ device: AudioDeviceID) -> Bool {
        guard let transport = scalarProperty(kAudioDevicePropertyTransportType, of: device) else { return false }
        return transport == kAudioDeviceTransportTypeBluetooth || transport == kAudioDeviceTransportTypeBluetoothLE
    }

    fileprivate static func matchesInput(_ actual: AudioDeviceID, expected: AudioDeviceID) -> Bool {
        if actual == expected { return true }
        guard scalarProperty(kAudioObjectPropertyClass, of: actual) == kAudioAggregateDeviceClassID else { return false }
        var address = propertyAddress(kAudioAggregateDevicePropertyActiveSubDeviceList)
        var bytes: UInt32 = 0
        let stride = MemoryLayout<AudioDeviceID>.stride
        guard AudioObjectGetPropertyDataSize(actual, &address, 0, nil, &bytes) == noErr, bytes >= stride else { return false }
        var members = [AudioDeviceID](repeating: kAudioObjectUnknown, count: Int(bytes) / stride)
        let status = members.withUnsafeMutableBytes {
            AudioObjectGetPropertyData(actual, &address, 0, nil, &bytes, $0.baseAddress!)
        }
        guard status == noErr else { return false }
        return members.prefix(Int(bytes) / stride).filter(hasInput) == [expected]
    }

    private static func inputs() -> [(device: MicrophoneDevice, hardwareID: AudioDeviceID)] {
        let systemObject = AudioObjectID(kAudioObjectSystemObject)
        var devices = propertyAddress(kAudioHardwarePropertyDevices)
        var byteCount: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(systemObject, &devices, 0, nil, &byteCount) == noErr,
              byteCount > 0 else { return [] }

        let stride = MemoryLayout<AudioDeviceID>.stride
        var identifiers = [AudioDeviceID](repeating: kAudioObjectUnknown, count: Int(byteCount) / stride)
        guard !identifiers.isEmpty else { return [] }
        let status = identifiers.withUnsafeMutableBytes { bytes in
            guard let base = bytes.baseAddress else { return kAudioHardwareBadObjectError }
            return AudioObjectGetPropertyData(systemObject, &devices, 0, nil, &byteCount, base)
        }
        guard status == noErr else { return [] }

        return identifiers.prefix(Int(byteCount) / stride).compactMap { device in
            guard isAvailableInput(device),
                  let uid = stringProperty(kAudioDevicePropertyDeviceUID, of: device),
                  let name = stringProperty(kAudioObjectPropertyName, of: device) else { return nil }
            return (MicrophoneDevice(id: uid, name: name), device)
        }
    }

    private static func isAvailableInput(_ device: AudioDeviceID) -> Bool {
        hasInput(device)
            && (scalarProperty(kAudioDevicePropertyDeviceIsAlive, of: device) ?? 1) != 0
            && (scalarProperty(kAudioDevicePropertyIsHidden, of: device) ?? 0) == 0
    }

    private static func hasInput(_ device: AudioDeviceID) -> Bool {
        var streams = propertyAddress(kAudioDevicePropertyStreams, scope: kAudioObjectPropertyScopeInput)
        var bytes: UInt32 = 0
        return AudioObjectGetPropertyDataSize(device, &streams, 0, nil, &bytes) == noErr && bytes > 0
    }

    private static func propertyAddress(_ selector: AudioObjectPropertySelector,
                                        scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
    }

    private static func scalarProperty(_ selector: AudioObjectPropertySelector, of device: AudioDeviceID) -> UInt32? {
        var address = propertyAddress(selector)
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value
    }

    private static func stringProperty(_ selector: AudioObjectPropertySelector, of device: AudioDeviceID) -> String? {
        var address = propertyAddress(selector)
        var value: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout.size(ofValue: value))
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value?.takeRetainedValue() as String?
    }
}

final class AudioResampler {
    static let sampleRate = 16_000.0
    private let converter: AVAudioConverter
    private let inputFormat: AVAudioFormat
    private let outputFormat: AVAudioFormat
    private var output: AVAudioPCMBuffer?

    init?(input: AVAudioFormat) {
        guard input.sampleRate > 0, input.channelCount > 0,
              let target = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: Self.sampleRate,
                                         channels: 1, interleaved: false),
              let converter = AVAudioConverter(from: input, to: target) else { return nil }
        self.inputFormat = input
        self.converter = converter
        outputFormat = target
    }

    func samples(from input: AVAudioPCMBuffer) -> [Float] {
        guard input.format == inputFormat else { return [] }
        let frames = AVAudioFrameCount(ceil(Double(input.frameLength) * outputFormat.sampleRate / input.format.sampleRate)) + 32
        guard let output = buffer(capacity: frames) else { return [] }
        output.frameLength = 0
        var sent = false
        let status = converter.convert(to: output, error: nil) { _, flag in
            if sent {
                flag.pointee = .noDataNow
                return nil
            }
            sent = true
            flag.pointee = .haveData
            return input
        }
        guard status != .error else { return [] }
        return samples(in: output)
    }

    func finish() -> [Float] {
        guard let output = buffer(capacity: 256) else { return [] }
        var remaining = [Float]()
        var status: AVAudioConverterOutputStatus
        repeat {
            output.frameLength = 0
            status = converter.convert(to: output, error: nil) { _, flag in
                flag.pointee = .endOfStream
                return nil
            }
            if status != .error { remaining.append(contentsOf: samples(in: output)) }
        } while status == .haveData && output.frameLength > 0
        return remaining
    }

    private func buffer(capacity: AVAudioFrameCount) -> AVAudioPCMBuffer? {
        if (output?.frameCapacity ?? 0) < capacity {
            output = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: capacity)
        }
        return output
    }

    private func samples(in buffer: AVAudioPCMBuffer) -> [Float] {
        guard let channel = buffer.floatChannelData?[0] else { return [] }
        return Array(UnsafeBufferPointer(start: channel, count: Int(buffer.frameLength)))
    }
}

final class MicrophoneSignal {
    private let gain = OSAllocatedUnfairLock(initialState: Float(1))

    func setGain(_ linear: Float) {
        let bounded = linear.isNaN ? 1 : min(max(linear, 0.25), 2)
        gain.withLock { $0 = bounded }
    }

    func amplifyAndMeasure(_ samples: inout [Float]) -> Float {
        guard !samples.isEmpty else { return 0 }
        let multiplier = gain.withLock { $0 }
        var energy: Float = 0
        for index in samples.indices {
            let sample = min(max(samples[index] * multiplier, -1), 1)
            samples[index] = sample
            energy += sample * sample
        }
        let db = 10 * log10(max(energy / Float(samples.count), 0.0000001))
        return min(max((db + 52) / 40, 0), 1)
    }
}

final class MicrophoneCapture: @unchecked Sendable {
    private let control = DispatchQueue(label: "fari.microphone.control", qos: .userInitiated)
    private let signal = MicrophoneSignal()
    private var request: Request?
    private var session: Session?
    private var retry: DispatchWorkItem?

    private struct Request {
        let id = UUID()
        let deviceID: String
        let onUnavailable: () -> Void
        let consume: ([Float], Float) -> Void
    }

    private final class Session: @unchecked Sendable {
        let engine: AVAudioEngine
        let samples: MicrophoneSamples
        let usesDefault: Bool
        let attempt: Int
        var engineObserver: NSObjectProtocol?
        var defaultObserver: AudioObjectPropertyListenerBlock?
        var watchdog: DispatchSourceTimer?

        init(engine: AVAudioEngine, samples: MicrophoneSamples, usesDefault: Bool, attempt: Int) {
            self.engine = engine
            self.samples = samples
            self.usesDefault = usesDefault
            self.attempt = attempt
        }
    }

    func setGain(_ linear: Float) {
        signal.setGain(linear)
    }

    func start(deviceID: String? = nil, onUnavailable: @escaping () -> Void = {},
               consume: @escaping ([Float], Float) -> Void) throws {
        try control.sync {
            reset()
            guard let id = deviceID ?? MicrophoneDevice.defaultInputID() else { throw CaptureError.unavailable }
            let request = Request(deviceID: id, onUnavailable: onUnavailable, consume: consume)
            self.request = request
            do { try open(request, attempt: 0) }
            catch { self.request = nil; throw error }
        }
    }

    func stop() { control.sync { reset() } }

    deinit { reset() }

    private func open(_ request: Request, attempt: Int) throws {
        guard var hardwareID = MicrophoneDevice.hardwareID(for: request.deviceID) else { throw CaptureError.deviceMissing }
        let usesDefault = MicrophoneDevice.defaultInputID() == request.deviceID
        let engine = AVAudioEngine()
        let input = engine.inputNode
        if !usesDefault {
            guard let unit = input.audioUnit else { throw CaptureError.unavailable }
            let status = AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                              &hardwareID, UInt32(MemoryLayout<AudioDeviceID>.size))
            guard status == noErr else { throw CaptureError.deviceSetupFailed }
        }
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else { throw CaptureError.unavailable }
        let samples = MicrophoneSamples(signal: signal, consume: request.consume)
        input.installTap(onBus: 0, bufferSize: 512, format: nil) { buffer, _ in samples.receive(buffer) }
        do {
            engine.prepare()
            try engine.start()
            if usesDefault {
                guard MicrophoneDevice.defaultInputID() == request.deviceID else { throw CaptureError.deviceSetupFailed }
            } else {
                guard usesDevice(engine, uid: request.deviceID) else { throw CaptureError.deviceSetupFailed }
            }
            let session = Session(engine: engine, samples: samples, usesDefault: usesDefault, attempt: attempt)
            self.session = session
            samples.activate()
            watch(session, startupGrace: MicrophoneDevice.isBluetooth(hardwareID) ? 4.5 : 0.85)
        } catch {
            samples.cancel()
            engine.stop()
            input.removeTap(onBus: 0)
            throw error
        }
    }

    private func usesDevice(_ engine: AVAudioEngine, uid: String) -> Bool {
        guard let expected = MicrophoneDevice.hardwareID(for: uid), let unit = engine.inputNode.audioUnit else { return false }
        var actual = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        let status = AudioUnitGetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &actual, &size)
        return status == noErr && MicrophoneDevice.matchesInput(actual, expected: expected)
    }

    private func watch(_ session: Session, startupGrace: TimeInterval) {
        session.engineObserver = NotificationCenter.default.addObserver(forName: .AVAudioEngineConfigurationChange,
                                                                         object: session.engine, queue: nil) { [weak self, weak session] _ in
            self?.control.async { [weak self, weak session] in
                guard let self, let session, let request = self.request, self.session === session else { return }
                let matches = session.usesDefault ? MicrophoneDevice.defaultInputID() == request.deviceID
                    : self.usesDevice(session.engine, uid: request.deviceID)
                if !session.engine.isRunning || !matches { self.recover(session) }
            }
        }
        if session.usesDefault {
            var address = Self.defaultInputAddress
            let observer: AudioObjectPropertyListenerBlock = { [weak self, weak session] _, _ in
                guard let self, let session, let request = self.request, self.session === session else { return }
                if MicrophoneDevice.defaultInputID() != request.deviceID { self.recover(session) }
            }
            if AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, control, observer) == noErr {
                session.defaultObserver = observer
            }
        }
        let watchdog = DispatchSource.makeTimerSource(queue: control)
        let startedAt = ProcessInfo.processInfo.systemUptime
        watchdog.schedule(deadline: .now() + min(startupGrace, 1.0), repeating: 0.5)
        watchdog.setEventHandler { [weak self, weak session] in
            guard let self, let session, let request = self.request, self.session === session else { return }
            let now = ProcessInfo.processInfo.systemUptime
            let stalled = session.samples.lastDelivery.map { now - $0 > 1.3 } ?? (now - startedAt >= startupGrace)
            if !session.engine.isRunning || stalled || (session.usesDefault && MicrophoneDevice.defaultInputID() != request.deviceID) {
                self.recover(session)
            }
        }
        session.watchdog = watchdog
        watchdog.resume()
    }

    private static var defaultInputAddress: AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultInputDevice, mScope: kAudioObjectPropertyScopeGlobal,
                                   mElement: kAudioObjectPropertyElementMain)
    }

    private func recover(_ session: Session) {
        guard self.session === session, let request else { return }
        let neverStarted = session.samples.lastDelivery == nil
        let attempt = neverStarted ? session.attempt + 1 : 1
        close(session)
        // One clean restart is enough to renegotiate a device that never
        // delivered PCM. Do not silently wait for three Bluetooth timeouts.
        if neverStarted && attempt > 1 { giveUp(request) }
        else { tryAgain(request, attempt: attempt) }
    }

    private func giveUp(_ request: Request) {
        self.request = nil
        DispatchQueue.main.async(execute: request.onUnavailable)
    }

    private func tryAgain(_ request: Request, attempt: Int) {
        guard attempt <= 2 else { giveUp(request); return }
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.request?.id == request.id else { return }
            self.retry = nil
            do { try self.open(request, attempt: attempt) }
            catch { self.tryAgain(request, attempt: attempt + 1) }
        }
        retry = work
        control.asyncAfter(deadline: .now() + 0.15, execute: work)
    }

    private func reset() {
        request = nil
        retry?.cancel()
        retry = nil
        if let session { close(session) }
    }

    private func close(_ session: Session) {
        self.session = nil
        session.samples.cancel()
        session.watchdog?.cancel()
        if let observer = session.engineObserver { NotificationCenter.default.removeObserver(observer) }
        if let observer = session.defaultObserver {
            var address = Self.defaultInputAddress
            AudioObjectRemovePropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, control, observer)
        }
        session.engine.stop()
        session.engine.inputNode.removeTap(onBus: 0)
    }

    private enum CaptureError: LocalizedError {
        case deviceMissing
        case deviceSetupFailed
        case unavailable

        var errorDescription: String? {
            switch self {
            case .deviceMissing: return "Выбранный микрофон отключен. Выбери другой в настройках."
            case .deviceSetupFailed: return "Не удалось переключиться на выбранный микрофон."
            case .unavailable: return "Микрофон недоступен."
            }
        }
    }
}

/// Sample formats are taken from the tap buffers, after the Bluetooth profile has negotiated.
private final class MicrophoneSamples {
    private let state = OSAllocatedUnfairLock(initialState: State())
    private let signal: MicrophoneSignal
    private let consume: ([Float], Float) -> Void
    private var sourceFormat: AVAudioFormat?
    private var converter: AudioResampler?

    // Keep the first device callbacks private until the requested hardware UID is verified.
    // At 16 kHz, five seconds of mono Float PCM costs at most 320 KB.
    private static let startupLimit = Int(AudioResampler.sampleRate) * 5
    private enum Phase { case verifying, draining, active, stopped }
    private struct State {
        var phase = Phase.verifying
        var pending: [Float] = []
        var pendingLevel: Float = 0
        var lastDelivery: TimeInterval?
    }

    init(signal: MicrophoneSignal, consume: @escaping ([Float], Float) -> Void) {
        self.signal = signal
        self.consume = consume
    }

    var lastDelivery: TimeInterval? { state.withLock { $0.lastDelivery } }
    func activate() {
        guard state.withLock({ state in
            guard state.phase == .verifying else { return false }
            state.phase = .draining
            return true
        }) else { return }
        // A callback arriving during the flush joins the next batch before live delivery opens.
        while let batch = state.withLock({ state -> ([Float], Float)? in
            guard state.phase == .draining else { return nil }
            guard !state.pending.isEmpty else { state.phase = .active; return nil }
            let batch = (state.pending, state.pendingLevel)
            state.pending = []
            state.lastDelivery = ProcessInfo.processInfo.systemUptime
            return batch
        }) {
            consume(batch.0, batch.1)
        }
    }

    func cancel() {
        state.withLock { $0.phase = .stopped; $0.pending = [] }
    }

    func receive(_ buffer: AVAudioPCMBuffer) {
        guard buffer.frameLength > 0, state.withLock({ $0.phase != .stopped }) else { return }
        if sourceFormat != buffer.format {
            converter = AudioResampler(input: buffer.format)
            sourceFormat = buffer.format
        }
        guard var samples = converter?.samples(from: buffer), !samples.isEmpty else { return }
        let level = signal.amplifyAndMeasure(&samples)
        let pcm = samples
        let deliver = state.withLock {
            switch $0.phase {
            case .verifying, .draining:
                let space = Self.startupLimit - $0.pending.count
                $0.pending.append(contentsOf: pcm.prefix(space))
                $0.pendingLevel = level
                return false
            case .active:
                $0.lastDelivery = ProcessInfo.processInfo.systemUptime
                return true
            case .stopped:
                return false
            }
        }
        if deliver { consume(samples, level) }
    }
}
