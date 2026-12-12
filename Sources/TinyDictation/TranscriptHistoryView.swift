import AppKit
import SwiftUI

@MainActor
struct TranscriptHistoryView: View {
    @StateObject private var history: HistoryBrowser
    @ObservedObject private var studio: StudioState
    @AppStorage("fari.dictationStorage") private var storage: DictationStorage = .untilTranscribed

    init(history: HistoryBrowser? = nil, studio: StudioState? = nil) {
        self.studio = studio ?? StudioState()
        _history = StateObject(wrappedValue: history ?? HistoryBrowser())
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            HStack(spacing: 12) {
                Text("История")
                    .font(.system(size: 28, weight: .semibold)).tracking(-0.65)
                    .accessibilityAddTraits(.isHeader)
                Menu {
                    Picker("Хранить звук", selection: $storage) {
                        ForEach(DictationStorage.allCases) { mode in
                            Text(mode.title).tag(mode)
                        }
                    }.pickerStyle(.inline)
                } label: {
                    Label("Звук · " + storage.title, systemImage: storage == .textOnly ? "text.alignleft" : "waveform")
                }
                .menuStyle(.borderlessButton).fixedSize().font(.callout)
                .foregroundStyle(StudioColor.secondary)
                .help(storage.detail).accessibilityLabel("Хранить звук диктовок")
                .accessibilityValue(storage.title).disabled(studio.dictating)
                Spacer(minLength: 0)
                HStack(spacing: 7) {
                    Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                    TextField("Поиск по тексту и имени файла", text: $history.query)
                        .textFieldStyle(.plain)
                    if !history.query.isEmpty {
                        Button { history.query = "" } label: { Image(systemName: "xmark.circle.fill") }
                            .buttonStyle(.plain).foregroundStyle(.secondary)
                            .accessibilityLabel("Очистить поиск")
                    }
                }
                .padding(.horizontal, 10).frame(maxWidth: 270, minHeight: 30)
                .background(.secondary.opacity(0.085), in: Capsule())
            }
            if let error = history.error {
                HStack {
                    Label(error, systemImage: "exclamationmark.circle").font(.callout)
                    Spacer()
                    Button("Повторить") { history.refresh() }.dictationButton()
                }
            }
            GeometryReader { area in
                if history.rows.isEmpty {
                    emptyState
                } else if area.size.width >= 555 {
                    HStack(alignment: .top, spacing: 15) {
                        entries.frame(width: min(292, max(205, area.size.width * 0.35)))
                        detail
                            .padding(area.size.width < 690 ? 12 : 16)
                            .studioSurface()
                    }
                } else if history.narrowDetail {
                    VStack(alignment: .leading, spacing: 10) {
                        Button { history.narrowDetail = false } label: {
                            Label("К списку", systemImage: "chevron.left")
                        }.dictationButton()
                        detail
                    }
                } else {
                    entries
                }
            }
        }
        .onAppear { history.appear() }
        .onDisappear { history.disappear() }
        .alert("Удалить расшифровку?", isPresented: Binding(
            get: { history.deleteRequest != nil }, set: { if !$0 { history.deleteRequest = nil } }
        ), presenting: history.deleteRequest) { entry in
            Button("Удалить", role: .destructive) { history.delete(entry.id) }
            Button("Отмена", role: .cancel) {}
        } message: { entry in
            let hasAudio = entry.source == .dictation && history.store.recordingURL(id: entry.id) != nil
            Text(hasAudio ? "С этого Mac будут удалены текст и аудио от " + Self.date(entry.timestamp) + "."
                          : "Fari удалит сохраненный текст от " + Self.date(entry.timestamp) + " из истории на этом Mac.")
        }
    }

    private var emptyState: some View {
        VStack(spacing: 9) {
            if history.loading {
                ProgressView().controlSize(.small)
            } else if history.error == nil {
                Image(systemName: history.query.isEmpty ? "clock.arrow.circlepath" : "magnifyingglass")
                    .font(.system(size: 30, weight: .light)).foregroundStyle(.secondary).accessibilityHidden(true)
                Text(history.query.isEmpty ? "Пока нет расшифровок" : "Ничего не найдено")
                    .font(.headline)
                Text(history.query.isEmpty ? "Здесь появятся диктовки и расшифровки аудио и видео."
                                         : "Попробуй другое слово или имя файла.")
                    .foregroundStyle(.secondary).font(.callout)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var entries: some View {
        VStack(spacing: 7) {
            List(selection: Binding(get: { history.selectedID }, set: { id in
                if let id { history.select(id, fromUser: true) }
            })) {
                ForEach(history.rows) { row in
                    VStack(alignment: .leading, spacing: 4) {
                        HStack(spacing: 4) {
                            Image(systemName: Self.symbol(row.source)).accessibilityHidden(true)
                            Text(row.pendingAudio ? "Ждет расшифровки" : row.dictationState?.title ?? Self.sourceName(row.source))
                                .lineLimit(1)
                            Spacer(minLength: 2)
                            Text(Self.date(row.timestamp, short: true)).lineLimit(1)
                        }
                        .font(.caption).foregroundStyle(.secondary)
                        if let name = Self.fileName(row.displayName) {
                            Text(verbatim: name).font(.callout.weight(.semibold))
                                .lineLimit(1).truncationMode(.middle)
                        }
                        Text(verbatim: row.preview.isEmpty ? "Аудиозапись" : row.preview)
                            .font(.body).lineLimit(2)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.vertical, 5)
                    .contentShape(Rectangle())
                    .tag(row.id)
                    // Reopen the currently selected item after returning to a narrow list.
                    .simultaneousGesture(TapGesture().onEnded { history.select(row.id, fromUser: true) })
                }
            }
            .listStyle(.sidebar)
            .scrollContentBackground(.hidden)
            .accessibilityLabel("Список расшифровок")
            if history.hasMore {
                Button(history.loading ? "Загрузка…" : "Показать еще") { history.more() }
                    .dictationButton().disabled(history.loading)
            }
        }
    }

    @ViewBuilder private var detail: some View {
        if let entry = history.detail {
            VStack(alignment: .leading, spacing: 11) {
                Text(verbatim: Self.fileName(entry.displayName) ?? Self.sourceName(entry.source))
                    .font(.title3.weight(.semibold)).lineLimit(2).truncationMode(.middle)
                    .accessibilityAddTraits(.isHeader)
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 6) { metadata(entry) }
                    VStack(alignment: .leading, spacing: 3) { metadata(entry) }
                }
                .font(.callout).foregroundStyle(StudioColor.secondary)
                if entry.source == .dictation, let url = history.store.recordingURL(id: entry.id) {
                    DictationPlayback(url: url, timestamp: entry.timestamp).id(entry.id)
                }
                let job = studio.fileQueue.first { $0.historyID == entry.id && $0.status == .done }
                if entry.hasTimecodes || job != nil {
                    Button {
                        studio.showTimecodes(FileTimecodesTarget(id: entry.id,
                            filename: Self.fileName(entry.displayName) ?? Self.sourceName(entry.source),
                            queueID: job?.id, mediaURL: job?.fileURL, store: history.store))
                    } label: {
                        Label(entry.hasTimecodes || studio.timing?.target.id == entry.id ? "Таймкоды" : "Создать таймкоды…", systemImage: "captions.bubble")
                    }
                    .dictationButton()
                }
                Divider()
                if entry.pendingAudio {
                    PendingDictationView(entry: entry, studio: studio, deferred: studio.deferred)
                    if !entry.text.isEmpty {
                        Text("Черновик").font(.caption).foregroundStyle(StudioColor.secondary)
                        HistoryText(id: entry.id, text: entry.text).frame(maxWidth: .infinity, maxHeight: .infinity)
                    } else { Spacer(minLength: 0) }
                    actions(entry, text: entry.text)
                } else {
                    StyleTranscriptView(id: entry.id, original: entry.text, entry: entry, store: history.store,
                                        settings: studio.styleSettings, preferOriginal: studio.preferOriginal(entry.id)) { text, comparing in
                        if comparing {
                            TranscriptChangesView(original: entry.text, revised: text)
                                .frame(maxWidth: .infinity, maxHeight: .infinity)
                        } else {
                            HistoryText(id: entry.id, text: text).frame(maxWidth: .infinity, maxHeight: .infinity)
                        }
                        actions(entry, text: text)
                    }
                    .id(entry.id)
                }
            }
            .padding(.trailing, 2)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        } else {
            VStack {
                if history.loadingDetail { ProgressView().controlSize(.small) }
                else { Text("Выбери запись").foregroundStyle(.secondary) }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func actions(_ entry: TranscriptEntry, text: String) -> some View {
        HStack(spacing: 8) {
            if !text.isEmpty {
                Button { history.copy(text: text) } label: {
                    Label(history.copiedID == entry.id ? "Скопировано" : "Скопировать",
                          systemImage: history.copiedID == entry.id ? "checkmark" : "doc.on.doc")
                }
                .dictationButton()
                Menu {
                    Button("Текст (.txt)") { history.export(entry, text: text, format: .text) }
                    Button("Markdown (.md)") { history.export(entry, text: text, format: .markdown) }
                    Button("JSON (.json)") { history.export(entry, text: text, format: .json) }
                } label: { Image(systemName: "square.and.arrow.up") }
                .menuStyle(.borderlessButton).fixedSize()
                .accessibilityLabel("Экспорт выбранной версии").help("Экспорт выбранной версии")
            }
            Spacer()
            Button { history.deleteRequest = entry } label: {
                Label("Удалить", systemImage: "trash")
            }
            .dictationButton()
            .disabled(history.deleting)
        }
    }

    @ViewBuilder private func metadata(_ entry: TranscriptEntry) -> some View {
        Label(Self.date(entry.timestamp), systemImage: "calendar")
        Text([entry.dictationState?.title, SpeechModel(rawValue: entry.modelID)?.title ?? entry.modelID]
            .compactMap { $0 }.joined(separator: " · "))
    }

    private static func sourceName(_ source: HistorySource) -> String {
        switch source {
        case .dictation: return "Диктовка"
        case .file: return "Файл"
        case .cli: return "CLI"
        case .mcp: return "MCP"
        }
    }

    private static func symbol(_ source: HistorySource) -> String {
        switch source {
        case .dictation: return "mic"
        case .file: return "waveform"
        case .cli: return "terminal"
        case .mcp: return "point.3.connected.trianglepath.dotted"
        }
    }

    private static func fileName(_ value: String?) -> String? {
        value?.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init)
    }

    private static func date(_ date: Date, short: Bool = false) -> String {
        let locale = Locale(identifier: "ru_RU")
        if short {
            if Calendar.autoupdatingCurrent.isDateInToday(date) {
                return date.formatted(Date.FormatStyle(date: .omitted, time: .shortened, locale: locale))
            }
            return date.formatted(Date.FormatStyle(date: .numeric, time: .omitted, locale: locale))
        }
        return date.formatted(Date.FormatStyle(date: .abbreviated, time: .shortened, locale: locale))
    }
}

@MainActor
final class HistoryBrowser: ObservableObject {
    @Published var query = "" { didSet { if query != oldValue { searchChanged() } } }
    @Published private(set) var rows: [TranscriptSummary] = []
    @Published private(set) var detail: TranscriptEntry?
    @Published private(set) var selectedID: UUID?
    @Published private(set) var loading = false
    @Published private(set) var loadingDetail = false
    @Published private(set) var hasMore = false
    @Published private(set) var error: String?
    @Published private(set) var copiedID: UUID?
    @Published private(set) var deleting = false
    @Published var deleteRequest: TranscriptEntry?
    @Published var narrowDetail = false

    let store: TranscriptHistory
    private let pasteboard: NSPasteboard
    private let pageSize = 32
    private var pageTask: Task<Void, Never>?
    private var detailTask: Task<Void, Never>?
    private var clearCopy: Task<Void, Never>?
    private var changes: NSObjectProtocol?
    private var activation: NSObjectProtocol?

    init(store: TranscriptHistory = .shared, pasteboard: NSPasteboard = .general) {
        self.store = store
        self.pasteboard = pasteboard
    }

    func appear() {
        guard changes == nil else { return }
        changes = DistributedNotificationCenter.default().addObserver(
            forName: .fariTranscriptHistoryChanged, object: nil, queue: .main
        ) { [weak self] _ in Task { @MainActor in self?.refresh(delay: 90_000_000) } }
        activation = NotificationCenter.default.addObserver(
            forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main
        ) { [weak self] _ in Task { @MainActor in self?.refresh(delay: 90_000_000) } }
        refresh()
    }

    func disappear() {
        if let changes { DistributedNotificationCenter.default().removeObserver(changes) }
        if let activation { NotificationCenter.default.removeObserver(activation) }
        changes = nil
        activation = nil
        pageTask?.cancel()
        detailTask?.cancel()
        loading = false
        loadingDetail = false
    }

    private func searchChanged() {
        pageTask?.cancel()
        select(nil)
        rows = []
        hasMore = false
        narrowDetail = false
        load(before: nil, count: pageSize, delay: 180_000_000)
    }

    func refresh(delay: UInt64 = 0) {
        load(before: nil, count: max(pageSize, rows.count), delay: delay)
    }

    func more() {
        guard !loading, hasMore, let last = rows.last else { return }
        load(before: last, count: pageSize, delay: 0)
    }

    private func load(before cursor: TranscriptSummary?, count: Int, delay: UInt64) {
        guard changes != nil else { return }
        let phrase = query.trimmingCharacters(in: .whitespacesAndNewlines)
        let store = self.store
        pageTask?.cancel()
        loading = true
        pageTask = Task { [weak self] in
            if delay > 0 { try? await Task.sleep(nanoseconds: delay) }
            guard !Task.isCancelled else { return }
            let read = await Task.detached(priority: .userInitiated) { () throws -> ([TranscriptSummary], Bool) in
                var batch: [TranscriptSummary] = []
                var after = cursor
                var more = false
                repeat {
                    // A refresh preserves as much of the list as the user has already opened.
                    let take = min(100, count - batch.count)
                    let part = try store.page(query: phrase, limit: take + 1, before: after)
                    batch.append(contentsOf: part.prefix(take))
                    more = part.count > take
                    after = batch.last
                } while more && batch.count < count
                return (batch, more)
            }.result
            guard let self, !Task.isCancelled else { return }
            self.loading = false
            switch read {
            case .success(let (items, more)):
                self.error = nil
                self.hasMore = more
                if cursor == nil { self.rows = items } else { self.rows.append(contentsOf: items) }
                if let id = self.selectedID, self.rows.contains(where: { $0.id == id }) {
                    if cursor == nil || self.detail?.id != id { self.select(id, reload: true) }
                } else {
                    self.narrowDetail = false
                    self.select(self.rows.first?.id)
                }
            case .failure(let failure):
                self.error = failure.localizedDescription
            }
        }
    }

    func select(_ id: UUID?, fromUser: Bool = false, reload: Bool = false) {
        if fromUser { narrowDetail = id != nil }
        if id == selectedID && !reload && (id == nil || detail != nil || loadingDetail) { return }
        detailTask?.cancel()
        if selectedID != id { detail = nil; copiedID = nil }
        selectedID = id
        loadingDetail = id != nil
        guard let id else { return }
        let store = self.store
        detailTask = Task { [weak self] in
            let read = await Task.detached(priority: .userInitiated) { try store.fetch(id: id) }.result
            guard let self, !Task.isCancelled, self.selectedID == id else { return }
            self.loadingDetail = false
            switch read {
            case .success(let entry):
                self.detail = entry
                if entry == nil { self.refresh() }
            case .failure(let failure):
                self.error = failure.localizedDescription
            }
        }
    }

    private let exporter = TranscriptExporter()

    func export(_ entry: TranscriptEntry, text: String, format: TranscriptExportFormat) {
        let filename = entry.displayName ?? "Расшифровка"
        let item = TranscriptExportItem(filename: filename, text: text, modelID: entry.modelID, date: entry.timestamp)
        exporter.present(items: [item], format: format, in: NSApp.keyWindow)
    }

    func copy(text: String? = nil) {
        guard let detail else { return }
        pasteboard.clearContents()
        guard pasteboard.setString(text ?? detail.text, forType: .string) else { return }
        copiedID = detail.id
        clearCopy?.cancel()
        clearCopy = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_500_000_000)
            if !Task.isCancelled { self?.copiedID = nil }
        }
    }

    func delete(_ id: UUID) {
        guard !deleting else { return }
        deleting = true
        let store = self.store
        Task { [weak self] in
            let deletion = await Task.detached(priority: .userInitiated) { try store.delete(id: id) }.result
            guard let self else { return }
            self.deleting = false
            if case .failure(let failure) = deletion { self.error = failure.localizedDescription; return }
            if self.selectedID == id { self.select(nil); self.narrowDetail = false }
            self.refresh()
        }
    }
}

/// A native text view gives long transcripts standard macOS scrolling, selection and copy.
private struct HistoryText: NSViewRepresentable {
    let id: UUID
    let text: String
    final class Coordinator { var id: UUID?; var previous = "" }
    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSTextView.scrollableTextView()
        scroll.drawsBackground = false
        scroll.autohidesScrollers = true
        if let text = scroll.documentView as? NSTextView {
            text.isEditable = false
            text.isSelectable = true
            text.isRichText = false
            text.drawsBackground = false
            text.font = .systemFont(ofSize: 15)
            text.textColor = .labelColor
            text.textContainerInset = NSSize(width: 0, height: 5)
            text.setAccessibilityLabel("Текст расшифровки")
        }
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        let coordinator = context.coordinator
        guard coordinator.id != id || coordinator.previous != text, let view = scroll.documentView as? NSTextView else { return }
        coordinator.id = id
        coordinator.previous = text
        view.string = text
        view.setSelectedRange(NSRange(location: 0, length: 0))
        scroll.contentView.scroll(to: .zero)
        scroll.reflectScrolledClipView(scroll.contentView)
    }
}
