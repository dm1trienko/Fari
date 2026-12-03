import Darwin
import Foundation

enum TranscriptionCLI {
    private struct ListedModel: Encodable {
        let id: String
        let name: String
        let installed: Bool
        let selected: Bool
    }

    private struct ModelList: Encodable { let models: [ListedModel] }
    private struct TranscriptResult: Encodable {
        let text: String
        let model: String
        let historyWarning: String?
    }

    static func handles(_ arguments: [String]) -> Bool {
        arguments.dropFirst().first.map { $0 == "--transcribe" || $0 == "--list-models" } ?? false
    }

    @MainActor
    static func run(_ arguments: [String]) -> Never {
        let args = Array(arguments.dropFirst())
        let models = SpeechModel.allCases
        let installed = Set(models.filter(isInstalled))
        let storedModel = UserDefaults.standard.string(forKey: "speechModel").flatMap(SpeechModel.init(rawValue:))
        let selected = storedModel.flatMap { installed.contains($0) ? $0 : nil } ?? .tiny

        if args == ["--list-models"] {
            write(ModelList(models: models.map {
                ListedModel(id: $0.rawValue, name: $0.title, installed: installed.contains($0), selected: $0 == selected)
            }))
        }

        guard args.first == "--transcribe", args.count == 2 || (args.count == 4 && args[2] == "--model"),
              !args[1].isEmpty else {
            fail("Использование: Fari --transcribe /путь/к/медиафайлу [--model ID] или Fari --list-models.", status: 2)
        }

        let model: SpeechModel
        if args.count == 4 {
            guard let requested = SpeechModel(rawValue: args[3]) else {
                fail("Неизвестный ID модели. Список: " + models.map(\.rawValue).joined(separator: ", ") + ".", status: 2)
            }
            model = requested
        } else {
            model = selected
        }
        guard installed.contains(model) else {
            if model == .tiny {
                fail("Файлы tinyASR отсутствуют. Запусти команду из исправного пакета Fari.app.")
            }
            fail("\(model.title) не установлена. Загрузи модель в настройках Fari или передай --model tiny.")
        }

        let submittedFile = URL(fileURLWithPath: args[1]).standardizedFileURL
        let file = submittedFile.resolvingSymlinksInPath()
        guard let info = try? file.resourceValues(forKeys: [.isRegularFileKey]), info.isRegularFile == true,
              FileManager.default.isReadableFile(atPath: file.path) else {
            fail("Не удалось прочитать файл. Проверь путь и доступ к файлу.")
        }
        guard let resources = Bundle.main.resourceURL else {
            fail("Не удалось открыть ресурсы приложения. Запусти команду из пакета Fari.app.")
        }
        let environment = ProcessInfo.processInfo.environment
        let viaMCP = environment["FARI_TRANSCRIPTION_SOURCE"] == "mcp"
        Import(model: model).run(file: file, displayName: submittedFile.lastPathComponent,
                                 resources: resources, viaMCP: viaMCP,
                                 watchMCP: viaMCP && environment["FARI_MCP_LIFELINE"] == "1")
    }

    private static func isInstalled(_ model: SpeechModel) -> Bool {
        guard model == .tiny else { return GigaPaths.isInstalled(model) }
        guard let resources = Bundle.main.resourceURL else { return false }
        return ["en-ru-uk.tzf", "silero_vad.onnx"].allSatisfy {
            FileManager.default.isReadableFile(atPath: resources.appendingPathComponent($0).path)
        }
    }

    private static func write<Value: Encodable>(_ value: Value) -> Never {
        do {
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
            var json = try encoder.encode(value)
            json.append(0x0a)
            try FileHandle.standardOutput.write(contentsOf: json)
            exit(EXIT_SUCCESS)
        } catch {
            fail("Не удалось вывести результат распознавания.")
        }
    }

    private static func fail(_ message: String, status: Int32 = EXIT_FAILURE) -> Never {
        diagnose(message)
        exit(status)
    }

    private static func diagnose(_ message: String) {
        try? FileHandle.standardError.write(contentsOf: Data((message + "\n").utf8))
    }

    @MainActor
    private final class Import {
        private let id = UUID()
        private let model: SpeechModel
        private let transcription = FileTranscription()
        private var signals: [DispatchSourceSignal] = []
        private var lifeline: DispatchSourceRead?
        private var cancelling = false

        init(model: SpeechModel) { self.model = model }

        func run(file: URL, displayName: String, resources: URL, viaMCP: Bool, watchMCP: Bool) -> Never {
            for number in [SIGINT, SIGTERM, SIGHUP] {
                let source = DispatchSource.makeSignalSource(signal: number, queue: .main)
                signal(number, SIG_IGN)
                // Signal handlers retain the command until it exits the process.
                source.setEventHandler { self.cancel(number) }
                signals.append(source)
                source.resume()
            }
            if watchMCP {
                let source = DispatchSource.makeReadSource(fileDescriptor: STDIN_FILENO, queue: .main)
                // This channel carries no data. Readability means its write end closed or the protocol failed.
                source.setEventHandler { [weak self] in self?.cancel(SIGTERM) }
                lifeline = source
                source.resume()
            }
            transcription.start(file: file, resources: resources, model: model, progress: { _, _ in }) { result in
                guard !self.cancelling else { return }
                switch result {
                case .success(let text):
                    let modelID = self.model.rawValue
                    var historyWarning: String?
                    do {
                        try TranscriptHistory.shared.append(text: text, source: viaMCP ? .mcp : .cli,
                                                            modelID: modelID, displayName: displayName, id: self.id)
                    } catch {
                        let warning = "Текст готов. Записать его в историю не удалось."
                        if viaMCP { historyWarning = warning }
                        else { diagnose(warning) }
                    }
                    write(TranscriptResult(text: text, model: modelID, historyWarning: historyWarning))
                case .failure(let error): fail(error.localizedDescription)
                }
            }
            dispatchMain()
        }

        private func cancel(_ number: Int32) {
            guard !cancelling else { return }
            cancelling = true
            lifeline?.cancel()
            lifeline = nil
            transcription.cancelAndDrain(model: model) {
                fail("Распознавание отменено.", status: 128 + number)
            }
        }
    }
}
