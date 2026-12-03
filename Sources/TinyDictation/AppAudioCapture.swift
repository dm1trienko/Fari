import AppKit
import AudioToolbox
import AVFoundation
import CoreAudio
import Darwin
import ScreenCaptureKit
import os

@MainActor
final class AppAudioCapture {
    static var isSupported: Bool { true }

    private let control = DispatchQueue(label: "fari.system-audio.control", qos: .userInitiated)
    private let gain = MicrophoneSignal()
    private var driver: AppAudioDriver?
    private var delivery: AppAudioDelivery?
    var onSourceUnavailable: (() -> Void)?

    static func availableApplications() -> [AudioApplication] {
        var catalog: [String: AudioApplication] = [:]
        for app in NSWorkspace.shared.runningApplications where app.activationPolicy != .prohibited && !app.isTerminated {
            guard let id = app.bundleIdentifier, id != Bundle.main.bundleIdentifier,
                  let name = app.localizedName, app.bundleURL?.pathExtension == "app" else { continue }
            catalog[id] = AudioApplication(id: id, name: name)
        }
        return catalog.values.sorted { left, right in
            let order = left.name.localizedStandardCompare(right.name)
            return order == .orderedSame ? left.id < right.id : order == .orderedAscending
        }
    }

    func setGain(_ linear: Float) { gain.setGain(linear) }

    /// Call only from an intentional capture action. Starting the native source may request permission.
    func start(source: LiveAudioSource, consume: @escaping ([Float], Float) -> Void) async throws {
        let selection = try AppAudioSelection(source)
        stop()
        let pending = AppAudioDelivery(gain: gain, consume: consume)
        delivery = pending
        let driver: AppAudioDriver
        do {
            if #available(macOS 14.2, *) {
                driver = try await withCheckedThrowingContinuation { continuation in
                    control.async {
                        continuation.resume(with: Result { try CoreAudioAppTap(selection: selection, delivery: pending) })
                    }
                }
            } else {
                driver = try await ScreenAppAudioTap.start(selection: selection, delivery: pending) { [weak self, weak pending] in
                    Task { @MainActor in
                        guard let self, let pending, self.delivery === pending else { return }
                        self.stop()
                        self.onSourceUnavailable?()
                    }
                }
            }
            guard delivery === pending, !Task.isCancelled else {
                control.async { driver.stop() }
                throw CancellationError()
            }
        } catch {
            if delivery === pending { stop() }
            throw error
        }
        self.driver = driver
        pending.activate()
    }

    func stop() {
        delivery?.cancel()
        delivery = nil
        if let driver {
            self.driver = nil
            control.async { driver.stop() }
        }
    }

    deinit {
        delivery?.cancel()
        if let driver { control.async { driver.stop() } }
    }
}

private struct AppAudioSelection: Sendable {
    let ids: Set<String>

    var isSystem: Bool { ids.isEmpty }

    @MainActor init(_ source: LiveAudioSource) throws {
        switch source {
        case .microphone:
            throw AppAudioError.unavailable
        case .system:
            ids = []
        case .applications(let requested):
            let selected = Set(requested.filter { !$0.isEmpty && $0 != Bundle.main.bundleIdentifier })
            let running = NSWorkspace.shared.runningApplications.filter {
                guard !$0.isTerminated, let id = $0.bundleIdentifier else { return false }
                return selected.contains(id)
            }
            guard !running.isEmpty else { throw AppAudioError.applicationNotRunning }
            ids = selected
        }
    }
}

private protocol AppAudioDriver: AnyObject, Sendable {
    func stop()
}

private final class AppAudioDelivery: @unchecked Sendable {
    private let state = OSAllocatedUnfairLock(initialState: State.pending)
    private let gain: MicrophoneSignal
    private let consume: ([Float], Float) -> Void

    private enum State { case pending, active, stopped }

    init(gain: MicrophoneSignal, consume: @escaping ([Float], Float) -> Void) {
        self.gain = gain
        self.consume = consume
    }

    func activate() { state.withLock { if $0 == .pending { $0 = .active } } }
    func cancel() { state.withLock { $0 = .stopped } }
    func check() throws {
        if state.withLock({ $0 == .stopped }) { throw CancellationError() }
    }

    func receive(_ buffer: AVAudioPCMBuffer, resampler: AudioResampler) {
        guard state.withLock({ $0 == .active }) else { return }
        var samples = resampler.samples(from: buffer)
        guard !samples.isEmpty else { return }
        let level = gain.amplifyAndMeasure(&samples)
        if state.withLock({ $0 == .active }) { consume(samples, level) }
    }
}

@available(macOS 14.2, *)
private final class CoreAudioAppTap: AppAudioDriver, @unchecked Sendable {
    private static let system = AudioObjectID(kAudioObjectSystemObject)
    private let hardware = DispatchQueue(label: "fari.system-audio.processes", qos: .userInitiated)
    private var tap = AudioObjectID(kAudioObjectUnknown)
    private var device = AudioObjectID(kAudioObjectUnknown)
    private var io: AudioDeviceIOProcID?
    private var listener: AudioObjectPropertyListenerBlock?
    private var formatListener: AudioObjectPropertyListenerBlock?

    init(selection: AppAudioSelection, delivery: AppAudioDelivery) throws {
        try delivery.check()
        do {
            let description = Self.description(for: selection)
            try Self.validate(AudioHardwareCreateProcessTap(description, &tap))
            let format = try Self.format(tap)
            let samples = try CoreAudioTapSamples(format: format, delivery: delivery)

            let config: [String: Any] = [
                kAudioAggregateDeviceNameKey: "Fari Audio",
                kAudioAggregateDeviceUIDKey: UUID().uuidString,
                kAudioAggregateDeviceIsPrivateKey: true,
                kAudioAggregateDeviceTapAutoStartKey: false,
                kAudioAggregateDeviceTapListKey: [[
                    kAudioSubTapUIDKey: description.uuid.uuidString,
                    kAudioSubTapDriftCompensationKey: true
                ]]
            ]
            try Self.validate(AudioHardwareCreateAggregateDevice(config as CFDictionary, &device))
            let audio = DispatchQueue(label: "fari.system-audio.samples", qos: .userInteractive)
            try Self.validate(AudioDeviceCreateIOProcIDWithBlock(&io, device, audio) { _, input, _, _, _ in
                samples.receive(input)
            }, starting: true)
            watchFormat(audio: audio, samples: samples)
            try delivery.check()
            guard let io else { throw AppAudioError.unavailable }
            try Self.validate(AudioDeviceStart(device, io), starting: true)
            watchProcesses(selection: selection, description: description)
        } catch {
            stop()
            throw error
        }
    }

    func stop() {
        hardware.sync {
            if let listener {
                var address = Self.address(kAudioHardwarePropertyProcessObjectList)
                AudioObjectRemovePropertyListenerBlock(Self.system, &address, hardware, listener)
                self.listener = nil
            }
            if let formatListener {
                var address = Self.address(kAudioTapPropertyFormat)
                AudioObjectRemovePropertyListenerBlock(tap, &address, hardware, formatListener)
                self.formatListener = nil
            }
            if let io {
                AudioDeviceStop(device, io)
                AudioDeviceDestroyIOProcID(device, io)
                self.io = nil
            }
            if device != kAudioObjectUnknown {
                AudioHardwareDestroyAggregateDevice(device)
                device = kAudioObjectUnknown
            }
            if tap != kAudioObjectUnknown {
                AudioHardwareDestroyProcessTap(tap)
                tap = kAudioObjectUnknown
            }
        }
    }

    private func watchFormat(audio: DispatchQueue, samples: CoreAudioTapSamples) {
        var address = Self.address(kAudioTapPropertyFormat)
        let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self, self.tap != kAudioObjectUnknown else { return }
            let format = try? Self.format(self.tap)
            audio.async { samples.update(format: format) }
        }
        if AudioObjectAddPropertyListenerBlock(tap, &address, hardware, listener) == noErr {
            formatListener = listener
        }
    }

    private func watchProcesses(selection: AppAudioSelection, description: CATapDescription) {
        var address = Self.address(kAudioHardwarePropertyProcessObjectList)
        let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self, self.tap != kAudioObjectUnknown else { return }
            let objects = Self.processObjects(selection)
            let previous = description.processes
            guard previous != objects else { return }
            description.processes = objects
            var update = Self.address(kAudioTapPropertyDescription)
            var value = Unmanaged.passUnretained(description)
            if AudioObjectSetPropertyData(self.tap, &update, 0, nil, UInt32(MemoryLayout.size(ofValue: value)), &value) != noErr {
                description.processes = previous
            }
        }
        if AudioObjectAddPropertyListenerBlock(Self.system, &address, hardware, listener) == noErr {
            self.listener = listener
        }
    }

    private static func description(for selection: AppAudioSelection) -> CATapDescription {
        let description: CATapDescription
        let processes = processObjects(selection)
        if selection.isSystem {
            description = CATapDescription(monoGlobalTapButExcludeProcesses: processes)
            if #available(macOS 26, *), let id = Bundle.main.bundleIdentifier {
                description.bundleIDs = [id]
            }
        } else {
            description = CATapDescription(monoMixdownOfProcesses: processes)
            if #available(macOS 26, *) {
                description.bundleIDs = selection.ids.sorted()
                description.isProcessRestoreEnabled = true
            }
        }
        description.name = "Fari Audio"
        description.isPrivate = true
        description.muteBehavior = .unmuted
        return description
    }

    private static func processObjects(_ selection: AppAudioSelection) -> [AudioObjectID] {
        if selection.isSystem { return processObject(pid: getpid()).map { [$0] } ?? [] }
        let paths = selection.ids.flatMap { NSRunningApplication.runningApplications(withBundleIdentifier: $0) }
            .filter { !$0.isTerminated }
            .compactMap { $0.bundleURL?.resolvingSymlinksInPath().path.appending("/") }
        guard !paths.isEmpty else { return [] }
        var address = Self.address(kAudioHardwarePropertyProcessObjectList)
        var size: UInt32 = 0
        let stride = MemoryLayout<AudioObjectID>.stride
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr, size >= stride else { return [] }
        var processes = [AudioObjectID](repeating: kAudioObjectUnknown, count: Int(size) / stride)
        let status = processes.withUnsafeMutableBytes { bytes in
            AudioObjectGetPropertyData(system, &address, 0, nil, &size, bytes.baseAddress!)
        }
        guard status == noErr else { return [] }
        return processes.prefix(Int(size) / stride).filter { object in
            guard let pid = processPID(object), pid != getpid(), let path = executablePath(pid) else { return false }
            return paths.contains { path.hasPrefix($0) }
        }.sorted()
    }

    private static func processObject(pid: pid_t) -> AudioObjectID? {
        var address = Self.address(kAudioHardwarePropertyTranslatePIDToProcessObject)
        var value = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout.size(ofValue: value))
        var pid = pid
        let status = AudioObjectGetPropertyData(system, &address, UInt32(MemoryLayout.size(ofValue: pid)), &pid, &size, &value)
        return status == noErr && value != kAudioObjectUnknown ? value : nil
    }

    private static func processPID(_ object: AudioObjectID) -> pid_t? {
        var address = Self.address(kAudioProcessPropertyPID)
        var pid: pid_t = 0
        var size = UInt32(MemoryLayout.size(ofValue: pid))
        guard AudioObjectGetPropertyData(object, &address, 0, nil, &size, &pid) == noErr, pid > 0 else { return nil }
        return pid
    }

    private static func executablePath(_ pid: pid_t) -> String? {
        var buffer = [CChar](repeating: 0, count: 4096)
        guard proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 else { return nil }
        return URL(fileURLWithPath: String(cString: buffer)).resolvingSymlinksInPath().path
    }

    private static func format(_ tap: AudioObjectID) throws -> AVAudioFormat {
        var address = Self.address(kAudioTapPropertyFormat)
        var format = AudioStreamBasicDescription()
        var size = UInt32(MemoryLayout.size(ofValue: format))
        try validate(AudioObjectGetPropertyData(tap, &address, 0, nil, &size, &format))
        guard let value = AVAudioFormat(streamDescription: &format) else { throw AppAudioError.unavailable }
        return value
    }

    private static func address(_ selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                   mElement: kAudioObjectPropertyElementMain)
    }

    private static func validate(_ code: OSStatus, starting: Bool = false) throws {
        if code == noErr { return }
        if code == kAudioDevicePermissionsError || (starting && code == kAudioHardwareIllegalOperationError) {
            throw AppAudioError.permission
        }
        throw AppAudioError.coreAudio(code)
    }
}

/// Both methods are dispatched to the same serial audio queue.
private final class CoreAudioTapSamples: @unchecked Sendable {
    private let delivery: AppAudioDelivery
    private var adapter: (AVAudioFormat, AudioResampler)?

    init(format: AVAudioFormat, delivery: AppAudioDelivery) throws {
        self.delivery = delivery
        update(format: format)
        guard adapter != nil else { throw AppAudioError.unavailable }
    }

    func update(format: AVAudioFormat?) {
        if let format, let converter = AudioResampler(input: format) { adapter = (format, converter) }
        else { adapter = nil }
    }

    func receive(_ input: UnsafePointer<AudioBufferList>) {
        guard let (format, resampler) = adapter, input.pointee.mNumberBuffers == 1,
              input.pointee.mBuffers.mData != nil, input.pointee.mBuffers.mDataByteSize > 0,
              input.pointee.mBuffers.mNumberChannels == format.channelCount,
              let buffer = AVAudioPCMBuffer(pcmFormat: format, bufferListNoCopy: input, deallocator: nil) else { return }
        delivery.receive(buffer, resampler: resampler)
    }
}

private final class ScreenAppAudioTap: NSObject, AppAudioDriver, SCStreamDelegate, SCStreamOutput, @unchecked Sendable {
    private let delivery: AppAudioDelivery
    private let unavailable: @Sendable () -> Void
    private var stream: SCStream?
    private var format: AVAudioFormat?
    private var resampler: AudioResampler?

    private init(delivery: AppAudioDelivery, unavailable: @escaping @Sendable () -> Void) {
        self.delivery = delivery
        self.unavailable = unavailable
    }

    static func start(selection: AppAudioSelection, delivery: AppAudioDelivery,
                      unavailable: @escaping @Sendable () -> Void) async throws -> ScreenAppAudioTap {
        try delivery.check()
        let content: SCShareableContent
        do { content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false) }
        catch { throw AppAudioError.screenPermission }
        try delivery.check()
        guard let display = content.displays.first(where: { $0.displayID == CGMainDisplayID() }) ?? content.displays.first else {
            throw AppAudioError.unavailable
        }
        let filter: SCContentFilter
        if selection.isSystem {
            filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: [])
        } else {
            let selected = content.applications.filter { selection.ids.contains($0.bundleIdentifier) }
            guard !selected.isEmpty else { throw AppAudioError.applicationNotRunning }
            filter = SCContentFilter(display: display, including: selected, exceptingWindows: [])
        }
        let adapter = ScreenAppAudioTap(delivery: delivery, unavailable: unavailable)
        let config = SCStreamConfiguration()
        config.capturesAudio = true
        config.excludesCurrentProcessAudio = true
        config.sampleRate = 48_000
        config.channelCount = 1
        config.width = 2
        config.height = 2
        config.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        config.showsCursor = false
        let stream = SCStream(filter: filter, configuration: config, delegate: adapter)
        try stream.addStreamOutput(adapter, type: .audio, sampleHandlerQueue: DispatchQueue(label: "fari.system-audio.screen", qos: .userInteractive))
        adapter.stream = stream
        do { try await stream.startCapture() }
        catch {
            adapter.stop()
            throw AppAudioError.screenPermission
        }
        return adapter
    }

    func stop() {
        guard let stream else { return }
        self.stream = nil
        stream.stopCapture { _ in try? stream.removeStreamOutput(self, type: .audio) }
    }

    func stream(_ stream: SCStream, didStopWithError error: any Error) { unavailable() }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, let description = sample.formatDescription,
              let streamFormat = CMAudioFormatDescriptionGetStreamBasicDescription(description),
              let format = AVAudioFormat(streamDescription: streamFormat) else { return }
        if self.format != format {
            self.format = format
            resampler = AudioResampler(input: format)
        }
        guard let resampler else { return }
        try? sample.withAudioBufferList { buffers, _ in
            guard let buffer = AVAudioPCMBuffer(pcmFormat: format, bufferListNoCopy: buffers.unsafePointer, deallocator: nil) else { return }
            delivery.receive(buffer, resampler: resampler)
        }
    }
}

private enum AppAudioError: LocalizedError {
    case unavailable, applicationNotRunning, permission, screenPermission, coreAudio(OSStatus)

    var errorDescription: String? {
        switch self {
        case .unavailable: return "Системный звук сейчас недоступен."
        case .applicationNotRunning: return "Открой одно из выбранных приложений и попробуй снова."
        case .permission: return "Разреши Fari запись системного звука в Системных настройках и попробуй снова."
        case .screenPermission: return "Разреши Fari запись экрана и системного звука в Системных настройках. Fari получит только аудио."
        case .coreAudio(let code): return "Не удалось подключиться к системному звуку Mac (Core Audio \(code))."
        }
    }
}
