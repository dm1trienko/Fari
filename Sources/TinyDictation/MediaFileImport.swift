import AppKit
import UniformTypeIdentifiers

@MainActor
enum MediaFileImport {
    static func panel(replacing: Bool) -> NSOpenPanel {
        let panel = NSOpenPanel()
        panel.title = replacing ? "Выбрать файл для расшифровки" : "Открыть аудио или видео"
        panel.prompt = replacing ? "Повторить" : "Добавить в очередь"
        // A voice message can arrive without a media extension. Recognition checks the contents.
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = !replacing
        return panel
    }

    static func fileProviders(in providers: [NSItemProvider]) -> [NSItemProvider] {
        providers.filter { $0.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) }
    }

    static func urls(from providers: [NSItemProvider]) async -> [URL] {
        var urls: [URL] = []
        for provider in providers {
            let url: URL? = await withCheckedContinuation { result in
                provider.loadItem(forTypeIdentifier: UTType.fileURL.identifier, options: nil) { item, _ in
                    switch item {
                    case let url as URL: result.resume(returning: url)
                    case let data as Data: result.resume(returning: URL(dataRepresentation: data, relativeTo: nil))
                    case let string as String: result.resume(returning: URL(string: string))
                    default: result.resume(returning: nil)
                    }
                }
            }
            if let url, url.isFileURL { urls.append(url) }
        }
        return urls
    }
}
