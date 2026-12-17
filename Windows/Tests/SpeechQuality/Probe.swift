import Foundation

// Run the actual macOS file decoder twice with explicit modes, independent
// of the user's saved app setting. Automatic mode keeps the OS locale hint.
@main enum Probe {
    static func main() throws {
        for name in CommandLine.arguments.dropFirst() {
            let file = URL(fileURLWithPath: name)
            let key = file.deletingPathExtension().lastPathComponent
            for language in [TinyLanguage.automatic, .russianEnglish] {
                if language == .russianEnglish && key.hasPrefix("uk") { continue }
                let start = ProcessInfo.processInfo.systemUptime
                let text = try FileTranscription.recognize(
                    file: file, resources: Bundle.main.resourceURL!, model: .tiny, job: MediaAudioCancellation(),
                    language: language
                ) { _, _ in }
                let elapsed = Int((ProcessInfo.processInfo.systemUptime - start) * 1000)
                let row: [String: Any] = [
                    "sample": key, "mode": "swift-" + language.rawValue, "result": text, "ms": elapsed
                ]
                print(String(decoding: try JSONSerialization.data(withJSONObject: row), as: UTF8.self))
                fflush(stdout)
            }
        }
    }
}
