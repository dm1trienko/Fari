#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-dictation-audio.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
cat > "$scratch/Probe.swift" <<'SWIFT'
import AVFoundation
import Darwin
import Foundation

@main struct DictationAudioProbe {
    static let directory = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true).appendingPathComponent("Audio")
    static let crashID = UUID(uuidString: "3fc57d35-d776-440c-8585-486d63bbb07a")!
    static let fm = FileManager.default

    static func check(_ condition: Bool, _ why: String) {
        if !condition { fatalError(why) }
    }

    static func validate(_ url: URL, frames: Int) throws {
        let data = try Data(contentsOf: url)
        check(data.count == 44 + frames * 2, "Wrong length")
        let field = { (offset: Int) in data.withUnsafeBytes { Int($0.loadUnaligned(fromByteOffset: offset, as: UInt32.self)) } }
        check(field(4) == data.count - 8 && field(40) == frames * 2, "Incorrect RIFF lengths")
        let player = try AVAudioPlayer(contentsOf: url)
        check(player.numberOfChannels == 1 && player.format.sampleRate == 16_000, "Not 16 kHz mono")
        check(abs(player.duration - Double(frames) / 16_000) < 0.0001, "Wrong playback duration")
    }

    static func main() throws {
        let crashURL = DictationAudio.url(id: crashID, directory: directory)
        if CommandLine.arguments.count > 2 {
            let live = try DictationAudio(id: crashID, directory: directory)
            live.append(Array(repeating: 0.25, count: 16_000))
            // Wait for the periodic checkpoint, then leave a second packet with a stale header.
            let deadline = Date().addingTimeInterval(6)
            while try Data(contentsOf: crashURL)[40..<44] != Data([0, 125, 0, 0]) {
                check(Date() < deadline, "No checkpoint while recording")
                usleep(20_000)
            }
            live.append(Array(repeating: -0.5, count: 8_000))
            while try Data(contentsOf: crashURL).count != 48_044 {
                check(Date() < deadline, "Second packet not written")
                usleep(1_000)
            }
            withExtendedLifetime(live) { _ = kill(getpid(), SIGKILL) }
            fatalError("SIGKILL did not terminate writer")
        }
        check(try !DictationAudio.repair(id: crashID, directory: directory), "Missing file")
        let emptyID = UUID()
        let empty = try DictationAudio(id: emptyID, directory: directory)
        let emptyURL = DictationAudio.url(id: emptyID, directory: directory)
        check(emptyURL.lastPathComponent == emptyID.uuidString.lowercased() + ".wav", "Wrong filename")
        for (url, expected) in [(directory, 0o700), (emptyURL, 0o600)] {
            let attributes = try fm.attributesOfItem(atPath: url.path)
            check((attributes[.posixPermissions] as? NSNumber)?.intValue == expected, "Wrong permissions")
        }
        do {
            _ = try DictationAudio.repair(id: emptyID, directory: directory)
            fatalError("Repair touched live file")
        } catch let error as POSIXError where error.code == .EWOULDBLOCK {}
        check(try !empty.finish(), "Empty file kept")
        check(!fm.fileExists(atPath: emptyURL.path), "Empty WAV left on disk")

        let id = UUID()
        let url = DictationAudio.url(id: id, directory: directory)
        let audio = try DictationAudio(id: id, directory: directory)
        audio.append([])
        audio.append([1, -1, .nan, .infinity, -2, 2, 0.5, -0.5])
        for packet in 0..<100 { audio.append(Array(repeating: Float(packet) / 256, count: 160)) }
        check(try audio.finish(), "Missing samples")
        audio.append([1])
        try validate(url, frames: 16_008)
        let saved = try Data(contentsOf: url)
        let pcm = saved.dropFirst(44).withUnsafeBytes { Array($0.bindMemory(to: Int16.self)) }
        check(Array(pcm.prefix(8)) == [32767, -32768, 0, 0, -32768, 32767, 16384, -16384], "Invalid clipping")
        for i in 0..<100 { check(pcm[8 + 160 * i] == i * 128, "Packet ordering") }
        do { _ = try DictationAudio(id: id, directory: directory); fatalError("Existing archive replaced") }
        catch let e as POSIXError where e.code == .EEXIST {}
        check(try DictationAudio.repair(id: id, directory: directory), "Valid recording dropped")
        check(try Data(contentsOf: url) == saved, "Repair changed valid data")

        let fullID = UUID()
        let warning = DispatchSemaphore(value: 0)
        let full = try DictationAudio(id: fullID, directory: directory) { warning.signal() }
        full.append(Array(repeating: 0.75, count: 1_600))
        full.append(Array(repeating: 0.5, count: 200_000))
        full.append([0.75])
        check(warning.wait(timeout: .now() + 1) == .success, "Missing warning while recording")
        do { _ = try full.finish(); fatalError("Overload went unnoticed") }
        catch let e as POSIXError where e.code == .ENOBUFS {}
        check(warning.wait(timeout: .now() + 0.05) == .timedOut, "Duplicate backlog warning")
        try validate(DictationAudio.url(id: fullID, directory: directory), frames: 1_600)

        let child = Process()
        child.executableURL = URL(fileURLWithPath: CommandLine.arguments[0])
        child.arguments = [CommandLine.arguments[1], "crash"]
        try child.run()
        child.waitUntilExit()
        check(child.terminationReason == .uncaughtSignal && child.terminationStatus == SIGKILL, "Unexpected child exit")
        check(try DictationAudio.repair(id: crashID, directory: directory), "Killed writer lost")
        try validate(crashURL, frames: 24_000)
        let repaired = try Data(contentsOf: crashURL)
        check(repaired.suffix(2) == Data([0, 192]), "Missing pre-crash samples")
        let truncated = try FileHandle(forWritingTo: crashURL)
        try truncated.write(contentsOf: Data(repeating: 0, count: 44))
        try truncated.seekToEnd()
        try truncated.write(contentsOf: Data([77]))
        try truncated.close()
        check(try DictationAudio.repair(id: crashID, directory: directory), "Torn header lost")
        check(try Data(contentsOf: crashURL) == repaired, "Repair damaged samples")
        try validate(crashURL, frames: 24_000)
        print("OK: WAV/AVAudioPlayer, permissions, busy archive, empty capture, bounded backlog, SIGKILL, checkpoints, torn header")
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 -parse-as-library "$project/Sources/TinyDictation/DictationAudio.swift" "$scratch/Probe.swift" -o "$scratch/probe"
"$scratch/probe" "$scratch"
