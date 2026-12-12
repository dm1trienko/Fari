import AppKit
import SwiftUI

@MainActor
struct StudioFilesView: View {
    @ObservedObject var state: StudioState
    let dropping: Bool
    let accent: Color
    @StateObject private var presentation = FilePresentation()

    private var selected: TranscriptionJob? { state.fileQueue.first { $0.id == state.selectedFileJobID } }
    private var readyCount: Int { state.fileQueue.filter { $0.status == .done }.count }
    private var hasWaiting: Bool { state.fileQueue.contains { $0.status == .waiting || $0.status == .running } }
    private var fraction: Double? {
        state.fileProgress.flatMap { $0.isFinite ? min(1, max(0, $0)) : nil }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack(spacing: 10) {
                Text("Файлы")
                    .font(.system(size: 28, weight: .semibold)).tracking(-0.65)
                    .accessibilityAddTraits(.isHeader)
                Spacer(minLength: 4)
                if state.fileQueue.isEmpty {
                    dictationStatus
                } else {
                    Button(action: state.onChooseFile) { Label("Добавить…", systemImage: "plus") }
                        .dictationButton(prominent: true)
                        .keyboardShortcut("o", modifiers: .command)
                        .help("Добавить аудио или видео в очередь")
                }
            }
            if let error = state.fileQueueError {
                HStack(spacing: 7) {
                    Label(error, systemImage: "exclamationmark.circle").font(.callout)
                    Spacer(minLength: 4)
                    Button("Обновить", action: state.onReloadFileQueue).dictationButton()
                    Button { state.fileQueueError = nil } label: { Image(systemName: "xmark") }
                        .buttonStyle(.plain).accessibilityLabel("Скрыть сообщение")
                }
            }
            if state.fileQueue.isEmpty {
                empty
            } else {
                GeometryReader { area in
                    if area.size.width >= 530 {
                        HStack(alignment: .top, spacing: 14) {
                            queue.frame(width: min(278, max(197, area.size.width * 0.354)))
                            selectedDetail
                                .padding(area.size.width < 690 ? 12 : 16)
                                .studioSurface()
                        }
                    } else if presentation.narrowDetail, selected != nil {
                        VStack(alignment: .leading, spacing: 6) {
                            Button { presentation.narrowDetail = false } label: { Label("К очереди", systemImage: "chevron.left") }
                                .dictationButton()
                            selectedDetail
                        }
                    } else { queue }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .onChange(of: state.fileQueue.map(\.id), initial: true) { reconcileSelection() }
        .task(id: selected.map(OverviewKey.init)) { await presentation.loadOverview(selected) }
        .task(id: selected?.historyID) { await presentation.loadTimecodeStatus(id: selected?.historyID) }
        .onReceive(DistributedNotificationCenter.default().publisher(for: .fariTranscriptHistoryChanged)) { _ in
            presentation.refreshTimecodeStatus(id: selected?.historyID)
        }
        .overlay {
            if dropping && !state.fileQueue.isEmpty {
                RoundedRectangle(cornerRadius: 16).strokeBorder(accent, style: StrokeStyle(lineWidth: 2, dash: [8, 5]))
                    .allowsHitTesting(false).accessibilityHidden(true)
            }
        }
    }

    private func reconcileSelection() {
        let ids = Set(state.fileQueue.map(\.id))
        let previous = presentation.selected
        presentation.selected.formIntersection(ids)
        if presentation.selected.isEmpty, !ids.isEmpty, !presentation.hasSelection || !previous.isEmpty {
            let first = selected?.id ?? state.fileQueue.first?.id
            if let first {
                presentation.selected = [first]
                if state.selectedFileJobID != first { state.onSelectQueuedFile(first) }
            }
        }
        if let detail = state.selectedFileJobID, !presentation.selected.isEmpty,
           !presentation.selected.contains(detail),
           let next = state.fileQueue.first(where: { presentation.selected.contains($0.id) }) {
            state.onSelectQueuedFile(next.id)
        }
        presentation.hasSelection = !ids.isEmpty
    }

    private var dictationStatus: some View {
        Button {
            if state.permissionsReady || state.hotKeyPaused { state.page = .settings } else { state.onPermissions() }
        } label: {
            HStack(spacing: 7) {
                Image(systemName: state.hotKeyPaused ? "pause.circle" : state.hotKeyReady ? "mic" : "keyboard")
                    .foregroundStyle(accent)
                Text(state.hotKeyPaused ? "Диктовка на паузе" : state.hotKeyReady ? "Диктовка" : "Настроить диктовку")
                if state.hotKeyReady, !state.hotKeyPaused {
                    Text(state.shortcutLabel)
                        .font(.system(size: 12, weight: .medium))
                        .padding(.horizontal, 7)
                        .frame(minHeight: 23)
                        .background(StudioColor.ink.opacity(0.065), in: RoundedRectangle(cornerRadius: 6))
                }
            }
            .font(.system(size: 13))
            .foregroundStyle(StudioColor.secondary)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("Открыть настройки диктовки")
    }

    private var empty: some View {
        VStack(spacing: 0) {
            SoundParticles(color: accent, acceptingFile: dropping)
                .padding(.bottom, 13)
            Text(dropping ? "Отпусти файлы для расшифровки" : "Перетащи сюда аудио или видео")
                .font(.system(size: 22, weight: .semibold))
                .tracking(-0.35)
            Text("Fari расшифрует файлы на этом Mac.")
                .font(.system(size: 14))
                .foregroundStyle(StudioColor.secondary)
                .padding(.top, 6)
            Button(action: state.onChooseFile) {
                Label("Выбрать файлы…", systemImage: "plus")
            }
            .dictationButton(prominent: true)
            .keyboardShortcut("o", modifiers: .command)
            .padding(.top, 22)
        }
        .multilineTextAlignment(.center)
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .studioSurface()
        .overlay {
            if dropping {
                RoundedRectangle(cornerRadius: 18, style: .continuous)
                    .fill(accent.opacity(0.065))
                    .strokeBorder(accent, style: StrokeStyle(lineWidth: 1.5, dash: [8, 5]))
                    .allowsHitTesting(false)
            }
        }
    }

    private var queue: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 5) {
                Text("Очередь").font(.headline).accessibilityAddTraits(.isHeader)
                Text(String(state.fileQueue.count)).font(.callout.monospacedDigit()).foregroundStyle(.secondary)
                Spacer(minLength: 2)
                Button("Очистить", action: state.onClearFileQueue)
                    .buttonStyle(.link)
                    .font(.callout)
                    .disabled(state.fileQueue.allSatisfy { state.removingFileJobs.contains($0.id) })
                    .help("Убрать все задания из очереди")
                    .fixedSize()
                if state.fileQueuePaused || hasWaiting { pauseButton.fixedSize() }
            }
            if state.fileQueuePaused {
                Text("Очередь на паузе").font(.caption).foregroundStyle(.secondary)
            }
            QueueJobList(jobs: state.fileQueue, selection: presentation.selected, removing: state.removingFileJobs,
                         accent: NSColor(accent), status: status, icon: symbol, timingID: state.timingFileID,
                         onSelect: { ids, primary in
                             presentation.selected = ids
                             if let primary, primary != state.selectedFileJobID { state.onSelectQueuedFile(primary) }
                         }, onRemove: state.onRemoveQueuedFiles, onOpen: show)
            if presentation.selected.count > 1 {
                Button {
                    state.onRemoveQueuedFiles(presentation.selected)
                } label: { Label("Убрать выбранные (\(presentation.selected.count))", systemImage: "minus.circle") }
                .dictationButton()
                .disabled(presentation.selected.isSubset(of: state.removingFileJobs))
            }
            if readyCount > 0 { batchExport }
        }
    }

    private var batchExport: some View {
        let selection = presentation.selected
        let multiple = selection.count > 1
        let count = multiple ? state.fileQueue.filter { selection.contains($0.id) && $0.status == .done }.count : readyCount
        let label = multiple ? "Экспорт выбранных" : "Экспорт готовых"
        return Menu {
            ForEach(TranscriptExportFormat.allCases) { format in
                Button(format.title) {
                    if multiple { state.onExportSelectedQueue(selection, format) }
                    else { state.onExportQueue(format) }
                }
            }
        } label: { Label("\(label) (\(count))", systemImage: "square.and.arrow.up") }
        .fileMenuStyle()
        .disabled(count == 0)
        .help(multiple ? "Сохранить готовые расшифровки выделенных файлов" : "Сохранить все готовые расшифровки")
    }

    private var pauseButton: some View {
        Button(action: state.onToggleQueuePaused) {
            Image(systemName: state.fileQueuePaused ? "play.fill" : "pause.fill")
        }
        .dictationButton()
        .accessibilityLabel(state.fileQueuePaused ? "Возобновить очередь" : "Приостановить очередь после текущего файла")
        .help(state.fileQueuePaused ? "Возобновить очередь" : "Приостановить очередь после текущего файла")
    }

    private func show(_ id: UUID) {
        presentation.narrowDetail = true
        if id != state.selectedFileJobID { state.onSelectQueuedFile(id) }
    }

    @ViewBuilder private var selectedDetail: some View {
        if let selected { fileDetail(selected) } else {
            Text("Выбери файл в очереди").foregroundStyle(.secondary)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func fileDetail(_ job: TranscriptionJob) -> some View {
        let ownText = job.id == state.selectedFileJobID ? state.fileText : ""
        let problem = job.errorMessage ?? state.timingError[job.id] ?? (job.id == state.selectedFileJobID ? state.fileError : nil)
        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 7) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(verbatim: job.fileName).font(.title3.weight(.semibold))
                        .lineLimit(1).truncationMode(.middle).accessibilityAddTraits(.isHeader)
                    Text(status(job) + " · " + job.model.title).font(.callout).foregroundStyle(.secondary)
                }
                Spacer(minLength: 2)
                Menu { jobActions(job) } label: { Image(systemName: "ellipsis") }
                    .fileMenuStyle()
                    .accessibilityLabel("Действия с файлом").help("Действия с файлом")
            }
            if let problem {
                Label(problem, systemImage: "exclamationmark.circle")
                    .font(.callout).foregroundStyle(Color(nsColor: .systemRed)).fixedSize(horizontal: false, vertical: true)
            }
            AudioFileTimeline(overview: presentation.overviewID == job.id ? presentation.overview : nil,
                              fraction: job.status == .running ? fraction : nil, completed: job.status == .done, processing: job.status == .running, accent: accent)
                .id(job.id)
            Divider()
            if !ownText.isEmpty, let historyID = job.historyID {
                StyleTranscriptView(id: historyID, original: ownText, settings: state.styleSettings,
                                    preferOriginal: state.preferOriginal(job.id)) { text, comparing in
                    if comparing {
                        TranscriptChangesView(original: ownText, revised: text)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                    } else {
                        QueueTranscriptText(id: job.id, text: text, live: false)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                    }
                    fileActions(job, text: text)
                }
                .id(historyID)
            } else {
                if ownText.isEmpty {
                    Text(placeholder(job.status))
                        .font(.callout).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                        .padding(.top, 5)
                } else {
                    QueueTranscriptText(id: job.id, text: ownText, live: job.status == .running)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
                fileActions(job, text: ownText)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private func fileActions(_ job: TranscriptionJob, text: String) -> some View {
        HStack(spacing: 7) {
            if !text.isEmpty {
                Button {
                    state.onCopyFile(text)
                    presentation.didCopy(job.id)
                } label: { Label(presentation.copied == job.id ? "Скопировано" : "Скопировать", systemImage: presentation.copied == job.id ? "checkmark" : "doc.on.doc") }
                .dictationButton()
                if state.fileQueue.count == 1, job.status == .done {
                    Menu {
                        Button("Сохранить TXT…") { state.onExportFile(text, .text) }
                        ForEach(TranscriptExportFormat.allCases.filter { $0 == .markdown || $0 == .json }) { format in
                            Button(format.title) { state.onExportFile(text, format) }
                        }
                    } label: { Label("Экспорт…", systemImage: "square.and.arrow.up") }
                    .fileMenuStyle()
                } else {
                    Button { state.onExportFile(text, .text) } label: { Label("Экспорт TXT…", systemImage: "square.and.arrow.up") }
                        .dictationButton()
                }
            } else if job.status == .failed || job.status == .cancelled {
                Button { state.onRetryFile(job.id) } label: { Label("Повторить", systemImage: "arrow.clockwise") }
                    .dictationButton()
            } else if job.status == .running || job.status == .waiting {
                Button("Отменить задачу") { state.onCancelQueuedFile(job.id) }.dictationButton()
            }
            Spacer(minLength: 0)
        }
    }

    @ViewBuilder private func jobActions(_ job: TranscriptionJob) -> some View {
        switch job.status {
        case .running, .waiting:
            Button("Отменить задачу") { state.onCancelQueuedFile(job.id) }
        case .cancelled, .failed:
            Button("Повторить") { state.onRetryFile(job.id) }
            if job.status == .failed {
                Button("Выбрать другой файл…") { state.onReplaceQueuedFile(job.id) }
            }
        case .done:
            if let historyID = job.historyID {
                Button(state.timingFileID == job.id || presentation.timedID == historyID ? "Открыть таймкоды…" : "Создать таймкоды…") {
                    state.showTimecodes(FileTimecodesTarget(id: historyID, filename: job.fileName,
                                                           queueID: job.id, mediaURL: job.fileURL, store: .shared))
                }
            }
        }
        Button("Убрать из очереди") { state.onRemoveQueuedFile(job.id) }
            .disabled(state.removingFileJobs.contains(job.id))
    }

    private func placeholder(_ status: QueueJobStatus) -> String {
        switch status {
        case .waiting: return "Расшифровка появится, когда подойдет очередь."
        case .running: return "Текст появится по мере распознавания."
        case .failed: return "Расшифровка не завершена."
        case .cancelled: return "Обработка остановлена."
        case .done: return "Загрузка расшифровки…"
        }
    }

    private func symbol(_ status: QueueJobStatus) -> String {
        switch status {
        case .waiting: return "clock"
        case .running: return "waveform"
        case .done: return "checkmark.circle"
        case .failed: return "exclamationmark.circle"
        case .cancelled: return "stop.circle"
        }
    }

    private func status(_ job: TranscriptionJob) -> String {
        if let timing = state.timing, timing.target.queueID == job.id { return timing.status }
        if state.timingError[job.id] != nil { return "Ошибка таймкодов" }
        switch job.status {
        case .waiting: return "В очереди"
        case .running: return fraction.map { "Обработка · \(Int($0 * 100))%" } ?? "Обработка"
        case .done: return "Готово"
        case .failed: return "Ошибка"
        case .cancelled: return "Остановлено"
        }
    }
}

private struct OverviewKey: Hashable {
    let id: UUID
    let url: URL

    init(_ job: TranscriptionJob) { id = job.id; url = job.fileURL }
}

@MainActor
private final class FilePresentation: ObservableObject {
    @Published var narrowDetail = false
    @Published var selected: Set<UUID> = []
    var hasSelection = false
    @Published var copied: UUID?
    @Published var overview: AudioFileOverview?
    @Published var overviewID: UUID?
    private var cache: [OverviewKey: AudioFileOverview] = [:]
    private var copyReset: Task<Void, Never>?
    @Published private(set) var timedID: UUID?
    private var timecodeCheck: Task<Void, Never>?
    private var timecodeReadID: UUID?

    func loadTimecodeStatus(id: UUID?) async {
        let token = UUID()
        timecodeReadID = token
        guard let id else { timedID = nil; return }
        let found = await Task.detached(priority: .utility) { (try? TranscriptHistory.shared.hasTimecodes(id: id)) == true }.value
        guard !Task.isCancelled, timecodeReadID == token else { return }
        timedID = found ? id : nil
    }

    func refreshTimecodeStatus(id: UUID?) {
        timecodeCheck?.cancel()
        timecodeCheck = Task { await loadTimecodeStatus(id: id) }
    }

    func loadOverview(_ job: TranscriptionJob?) async {
        overviewID = job?.id
        overview = nil
        guard let job else { return }
        let key = OverviewKey(job)
        if let cached = cache[key] { overview = cached; return }
        let value = await AudioFileOverview.read(job.fileURL)
        guard !Task.isCancelled, overviewID == job.id, let value else { return }
        if cache.count >= 48 { cache.removeAll(keepingCapacity: true) }
        cache[key] = value
        overview = value
    }

    func didCopy(_ id: UUID) {
        copied = id
        copyReset?.cancel()
        copyReset = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_500_000_000)
            if !Task.isCancelled { self?.copied = nil }
        }
    }
}

private struct QueueTranscriptText: NSViewRepresentable {
    let id: UUID
    let text: String
    let live: Bool

    final class Coordinator { var id: UUID?; var previous = "" }
    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSScrollView {
        let scroll = NSTextView.scrollableTextView()
        scroll.drawsBackground = false
        scroll.autohidesScrollers = true
        if let view = scroll.documentView as? NSTextView {
            view.isEditable = false
            view.isSelectable = true
            view.isRichText = false
            view.drawsBackground = false
            view.textContainerInset = NSSize(width: 0, height: 5)
            view.font = .systemFont(ofSize: 15)
            view.textColor = .labelColor
            view.setAccessibilityLabel("Текст расшифровки")
        }
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        let cache = context.coordinator
        guard let view = scroll.documentView as? NSTextView, cache.id != id || cache.previous != text else { return }
        let newFile = cache.id != id
        let followTail = live && !newFile && view.selectedRange().length == 0 &&
            scroll.contentView.bounds.maxY >= view.bounds.maxY - 5
        let oldSelection = view.selectedRange()
        let origin = scroll.contentView.bounds.origin
        let next = text as NSString
        if live, !newFile, let storage = view.textStorage {
            // Recognition revises the tail. Keep the existing layout for the rest of a long recording.
            let previous = cache.previous as NSString
            let prefix = (previous.commonPrefix(with: text, options: .literal) as NSString).length
            storage.replaceCharacters(in: NSRange(location: prefix, length: previous.length - prefix),
                                      with: next.substring(from: prefix))
        } else {
            view.string = text
        }
        cache.id = id
        cache.previous = text
        let length = next.length
        if newFile { scroll.contentView.scroll(to: .zero) }
        else if followTail { view.scrollRangeToVisible(NSRange(location: length, length: 0)) }
        else {
            let start = min(oldSelection.location, length)
            view.setSelectedRange(NSRange(location: start, length: min(oldSelection.length, length - start)))
            scroll.contentView.scroll(to: origin)
        }
        scroll.reflectScrolledClipView(scroll.contentView)
    }
}

private extension View {
    func fileMenuStyle() -> some View {
        menuStyle(.borderlessButton)
            .menuIndicator(.visible)
            .font(.system(size: 12, weight: .medium))
            .padding(.horizontal, 10)
            .frame(height: 29)
            .modifier(StudioControlGlass(selected: false))
            .fixedSize()
    }
}
