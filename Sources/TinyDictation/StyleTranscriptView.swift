import SwiftUI

@MainActor
struct StyleTranscriptView<Content: View>: View {
    let id: UUID
    let original: String
    let store: TranscriptHistory
    @ObservedObject var settings: StyleSettingsState
    @Binding var preferOriginal: Bool
    @StateObject private var editing: StyleRecordEditing
    private let content: (String, Bool) -> Content

    init(id: UUID, original: String, entry: TranscriptEntry? = nil, store: TranscriptHistory = .shared,
         settings: StyleSettingsState, preferOriginal: Binding<Bool>, @ViewBuilder content: @escaping (String, Bool) -> Content) {
        self.id = id
        self.original = original
        self.store = store
        self.settings = settings
        self._preferOriginal = preferOriginal
        self.content = content
        self._editing = StateObject(wrappedValue: StyleRecordEditing(entry: entry))
    }

    private var showEdited: Bool { !preferOriginal && editing.styledText != nil }
    private var versionTitle: String {
        if showEdited { return editing.comparing ? "Изменения" : editing.styleName }
        return TranscriptStyle.original.title
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 8) {
                Menu {
                    Section("Версия") {
                        Button { editing.cancel(); editing.comparing = false; preferOriginal = true } label: {
                            option(TranscriptStyle.original.title, selected: !showEdited)
                        }
                        if editing.styledText != nil {
                            Button { editing.cancel(); editing.comparing = false; preferOriginal = false } label: {
                                option(editing.styleName, selected: showEdited && !editing.comparing)
                            }
                            Button { editing.cancel(); editing.comparing = true; preferOriginal = false } label: {
                                option("Изменения", selected: showEdited && editing.comparing)
                            }
                        }
                    }
                    Section("Обработать исходник") {
                        ForEach(TranscriptStyle.allCases.filter { $0 != .original }) { style in
                            Button(style.title) { apply(style) }
                                .disabled(editing.workingStyle != nil || settings.removing)
                        }
                    }
                    Divider()
                    Button("Настроить стиль…", action: settings.open)
                } label: {
                    Label(versionTitle, systemImage: showEdited ? "wand.and.stars" : "text.alignleft")
                        .lineLimit(1)
                }
                .menuStyle(.borderlessButton).menuIndicator(.visible)
                .font(.system(size: 12, weight: .medium)).padding(.horizontal, 9)
                .frame(height: 27).modifier(StudioControlGlass(selected: false)).fixedSize()
                .accessibilityLabel("Версия текста").accessibilityValue(versionTitle)
                .accessibilityIdentifier("fari.style.versions")
                Spacer(minLength: 0)
                if editing.workingStyle != nil {
                    Button("Отменить", action: editing.cancel).dictationButton()
                        .accessibilityIdentifier("fari.style.cancelEdit")
                }
            }
            if let working = editing.workingStyle {
                HStack(spacing: 7) {
                    ProgressView().controlSize(.small)
                    Text(working.title + (editing.progress > 0 ? " · \(Int(editing.progress * 100))%" : "…"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                .accessibilityElement(children: .combine)
            } else if let pending = editing.needsModel {
                VStack(alignment: .leading, spacing: 5) {
                    if settings.installed {
                        Button("Применить «\(pending.title)»") { apply(pending) }.dictationButton()
                    } else {
                        Text("Для обработки нужна локальная модель Gemma.").font(.callout).foregroundStyle(.secondary)
                        Button("Настроить модель…", action: settings.open).dictationButton()
                    }
                }
            } else if let error = editing.error {
                Label(error, systemImage: "exclamationmark.circle").font(.callout).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else if let feedback = editing.feedback {
                Label(feedback, systemImage: "info.circle").font(.callout).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            content(showEdited ? editing.styledText ?? original : original, showEdited && editing.comparing)
        }
        .task(id: id) { await editing.reload(id: id, store: store) }
        .onReceive(DistributedNotificationCenter.default().publisher(for: .fariTranscriptHistoryChanged)) { _ in
            editing.refresh(id: id, store: store)
        }
        .onDisappear { editing.disappear() }
    }

    @ViewBuilder private func option(_ title: String, selected: Bool) -> some View {
        if selected { Label(title, systemImage: "checkmark") } else { Text(title) }
    }

    private func apply(_ style: TranscriptStyle) {
        let profile = StyleProfile(style: style, rules: StylePreferences.current.rules)
        editing.apply(original: original, id: id, store: store, profile: profile) { preferOriginal = false }
    }
}

@MainActor
private final class StyleRecordEditing: ObservableObject {
    @Published var comparing = false
    @Published private(set) var styledText: String?
    @Published private(set) var styleName: String
    @Published private(set) var workingStyle: TranscriptStyle?
    @Published private(set) var progress = 0.0
    @Published private(set) var needsModel: TranscriptStyle?
    @Published private(set) var error: String?
    @Published private(set) var feedback: String?
    private var editTask: Task<Void, Never>?
    private var readTask: Task<Void, Never>?
    private var generation: UUID?
    private var readID: UUID?

    init(entry: TranscriptEntry?) {
        styledText = entry?.styledText
        styleName = entry?.styleName ?? TranscriptStyle.clean.title
    }

    func reload(id: UUID, store: TranscriptHistory) async {
        guard workingStyle == nil else { return }
        let token = UUID()
        readID = token
        do {
            let entry = try await Task.detached(priority: .userInitiated) { try store.fetch(id: id) }.value
            guard readID == token, !Task.isCancelled else { return }
            styledText = entry?.styledText
            styleName = entry?.styleName ?? TranscriptStyle.clean.title
        } catch {
            if readID == token, !Task.isCancelled { self.error = error.localizedDescription }
        }
    }

    func refresh(id: UUID, store: TranscriptHistory) {
        readTask?.cancel()
        readTask = Task { await reload(id: id, store: store) }
    }

    func apply(original: String, id: UUID, store: TranscriptHistory, profile: StyleProfile,
               didSave: @escaping () -> Void) {
        cancel()
        guard StyleRuntime.isInstalled else { needsModel = profile.style; return }
        let token = UUID()
        generation = token
        readID = nil
        workingStyle = profile.style
        progress = 0
        let receive: @Sendable (Double) -> Void = { [weak self] fraction in
            guard let owner = self, fraction.isFinite else { return }
            Task { @MainActor in
                guard owner.generation == token else { return }
                owner.progress = min(1, max(0, fraction))
            }
        }
        editTask = Task { [weak self] in
            do {
                let edit = try await TranscriptStyling.edit(original, profile: profile, progress: receive)
                try Task.checkCancellation()
                guard self?.generation == token else { return }
                // An unchanged or rejected response must not replace a previous successful edit.
                if edit.text != original {
                    let write = Task.detached(priority: .userInitiated) {
                        try Task.checkCancellation()
                        try store.saveStyle(id: id, text: edit.text, styleName: profile.style.title)
                    }
                    try await withTaskCancellationHandler(operation: { try await write.value }, onCancel: { write.cancel() })
                    guard let self, self.generation == token, !Task.isCancelled else { return }
                    self.styledText = edit.text
                    self.styleName = profile.style.title
                    self.comparing = false
                    didSave()
                }
                self?.feedback = edit.feedback
            } catch {
                if !Task.isCancelled, self?.generation == token { self?.error = error.localizedDescription }
            }
            guard let self, self.generation == token else { return }
            self.generation = nil
            self.workingStyle = nil
            self.editTask = nil
        }
    }

    func cancel() {
        generation = nil
        editTask?.cancel()
        editTask = nil
        workingStyle = nil
        needsModel = nil
        error = nil
        feedback = nil
    }

    func disappear() {
        cancel()
        readID = nil
        readTask?.cancel()
        readTask = nil
    }
}
