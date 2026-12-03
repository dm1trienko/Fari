import AppKit
import SwiftUI

@MainActor
struct ModelStorageView: View {
    let entries: [ModelStorageEntry]
    let installed: Set<SpeechModel>
    let selected: SpeechModel
    let removing: SpeechModel?
    let canRemove: Bool
    let onRemove: (SpeechModel) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            Text("tinyASR встроена в Fari")
                .font(.system(size: 12))
                .foregroundStyle(.secondary)

            ForEach(entries) { entry in
                HStack(spacing: 7) {
                    VStack(alignment: .leading, spacing: 3) {
                        Text(entry.model.title)
                            .font(.system(size: 12, weight: .medium))
                        Text(status(for: entry))
                            .font(.system(size: 11))
                            .foregroundStyle(.secondary)
                    }
                    Spacer(minLength: 2)
                    Button {
                        NSWorkspace.shared.open(entry.directory)
                    } label: {
                        Label("Finder", systemImage: "folder")
                    }
                    .dictationButton()
                    .disabled(removing == entry.model)
                    .accessibilityLabel("Показать \(entry.model.title) в Finder")
                    .help("Показать в Finder\n\(entry.directory.path)")

                    Button {
                        confirmRemoval(entry)
                    } label: {
                        Label("Удалить…", systemImage: "trash")
                            .labelStyle(.iconOnly)
                    }
                    .dictationButton()
                    .disabled(!canRemove)
                    .accessibilityLabel("Удалить \(entry.model.title)…")
                    .help(canRemove ? "Удалить…" : "Дождись завершения текущей операции")
                }
            }
            if !entries.isEmpty {
                Text("У моделей GigaAM общая среда выполнения.")
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)
            }
        }
    }

    private func confirmRemoval(_ entry: ModelStorageEntry) {
        guard let window = NSApplication.shared.keyWindow else { return }
        let alert = NSAlert()
        alert.messageText = "Удалить \(entry.model.title)?"
        let switchModel = entry.model == selected ? " Fari переключится на tinyASR." : ""
        alert.informativeText = "Файлы модели занимают \(entry.formattedSize).\(switchModel) Для повторной загрузки понадобится интернет."
        let cancel = alert.addButton(withTitle: "Отмена")
        cancel.keyEquivalent = "\u{1B}"
        let delete = alert.addButton(withTitle: "Удалить")
        delete.hasDestructiveAction = true
        alert.beginSheetModal(for: window) { response in
            if response == .alertSecondButtonReturn { onRemove(entry.model) }
        }
    }

    private func status(for entry: ModelStorageEntry) -> String {
        if removing == entry.model { return "Удаление…" }
        if installed.contains(entry.model) { return entry.formattedSize }
        return "Локальные файлы · \(entry.formattedSize)"
    }
}
