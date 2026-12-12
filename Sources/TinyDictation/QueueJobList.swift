import AppKit
import SwiftUI

@MainActor
struct QueueJobList: NSViewRepresentable {
    let jobs: [TranscriptionJob]
    let selection: Set<UUID>
    let removing: Set<UUID>
    let accent: NSColor
    let status: (TranscriptionJob) -> String
    let icon: (QueueJobStatus) -> String
    var timingID: UUID? = nil
    let onSelect: (Set<UUID>, UUID?) -> Void
    let onRemove: (Set<UUID>) -> Void
    var onOpen: (UUID) -> Void = { _ in }

    func makeCoordinator() -> Coordinator { Coordinator(owner: self) }

    func makeNSView(context: Context) -> NSScrollView {
        let table = QueueTable()
        let column = NSTableColumn(identifier: .init("file"))
        column.resizingMask = .autoresizingMask
        table.addTableColumn(column)
        table.columnAutoresizingStyle = .lastColumnOnlyAutoresizingStyle
        table.headerView = nil
        table.style = .plain
        table.backgroundColor = .clear
        table.focusRingType = .none
        table.rowHeight = 46
        table.intercellSpacing = NSSize(width: 0, height: 2)
        table.allowsMultipleSelection = true
        table.allowsEmptySelection = true
        table.usesAlternatingRowBackgroundColors = false
        table.setAccessibilityLabel("Очередь аудио и видео")
        table.setAccessibilityIdentifier("fari.job-table")
        table.dataSource = context.coordinator
        table.delegate = context.coordinator
        table.removeSelection = { [weak coordinator = context.coordinator, weak table] in
            if let table { coordinator?.removeSelected(in: table) }
        }
        table.openRow = { [weak coordinator = context.coordinator] index in
            guard let owner = coordinator?.owner, owner.jobs.indices.contains(index) else { return }
            owner.onOpen(owner.jobs[index].id)
        }
        let scroll = NSScrollView()
        scroll.borderType = .noBorder
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.drawsBackground = false
        scroll.documentView = table
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        guard let table = scroll.documentView as? QueueTable else { return }
        context.coordinator.update(self, table: table)
    }

    @MainActor
    final class Coordinator: NSObject, NSTableViewDataSource, NSTableViewDelegate {
        var owner: QueueJobList
        private var ids: [UUID] = []
        private var selectedIDs: Set<UUID>
        private var pendingSelections: [Set<UUID>] = []
        private var updating = false
        init(owner: QueueJobList) {
            self.owner = owner
            selectedIDs = owner.selection
        }

        fileprivate func update(_ next: QueueJobList, table: QueueTable) {
            updating = true
            defer { updating = false }
            // Progress renders can carry old selection bindings or acknowledge an earlier click.
            if next.selection != owner.selection {
                if let acknowledged = pendingSelections.lastIndex(of: next.selection) {
                    pendingSelections.removeSubrange(...acknowledged)
                } else {
                    pendingSelections.removeAll()
                    selectedIDs = next.selection
                }
            }
            owner = next
            let current = next.jobs.map(\.id)
            if current != ids {
                let available = Set(current)
                selectedIDs.formIntersection(available)
                pendingSelections = pendingSelections.map { $0.intersection(available) }
                ids = current
                table.reloadData()
            }
            let desired = IndexSet(ids.indices.filter { selectedIDs.contains(ids[$0]) })
            if table.selectedRowIndexes != desired {
                table.selectRowIndexes(desired, byExtendingSelection: false)
            }
            table.enumerateAvailableRowViews { row, index in
                guard index >= 0, index < next.jobs.count else { return }
                if let row = row as? QueueRow {
                    row.accent = next.accent
                }
                if row.numberOfColumns > 0, let cell = row.view(atColumn: 0) as? QueueCell {
                    self.configure(cell, index: index)
                    cell.setSelected(table.isRowSelected(index))
                }
            }
        }

        func numberOfRows(in tableView: NSTableView) -> Int { owner.jobs.count }

        func tableView(_ tableView: NSTableView, rowViewForRow row: Int) -> NSTableRowView? {
            let item = QueueRow()
            item.accent = owner.accent
            return item
        }

        func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
            guard owner.jobs.indices.contains(row) else { return nil }
            let id = NSUserInterfaceItemIdentifier("fari.queue.cell")
            let cell = (tableView.makeView(withIdentifier: id, owner: self) as? QueueCell) ?? QueueCell()
            cell.identifier = id
            configure(cell, index: row)
            cell.setSelected(tableView.isRowSelected(row))
            return cell
        }

        private func configure(_ cell: QueueCell, index: Int) {
            let job = owner.jobs[index]
            let timing = job.id == owner.timingID
            cell.update(name: job.fileName, status: owner.status(job),
                        symbol: timing ? "captions.bubble" : owner.icon(job.status),
                        color: job.status == .failed ? .systemRed : timing || job.status == .running ? owner.accent : .secondaryLabelColor,
                        deleting: owner.removing.contains(job.id), id: job.id)
            cell.remove = { [weak self] in self?.owner.onRemove([job.id]) }
        }

        func tableViewSelectionDidChange(_ notification: Notification) {
            guard !updating, let table = notification.object as? NSTableView else { return }
            let indexes = table.selectedRowIndexes.filter { ids.indices.contains($0) }
            let chosen = Set(indexes.map { ids[$0] })
            guard chosen != selectedIDs else { return }
            let clicked = table.clickedRow
            let added = indexes.filter { !selectedIDs.contains(ids[$0]) }
            let primary = indexes.contains(clicked) ? clicked : added.last ?? indexes.last
            selectedIDs = chosen
            pendingSelections.append(chosen)
            if pendingSelections.count > 16 { pendingSelections.removeFirst() }
            owner.onSelect(chosen, primary.map { ids[$0] })
        }

        fileprivate func removeSelected(in table: NSTableView) {
            let chosen = Set(table.selectedRowIndexes.compactMap { ids.indices.contains($0) ? ids[$0] : nil })
                .subtracting(owner.removing)
            if !chosen.isEmpty { owner.onRemove(chosen) }
        }
    }
}

private final class QueueTable: NSTableView {
    var removeSelection: (() -> Void)?
    var openRow: ((Int) -> Void)?

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseDown(with event: NSEvent) {
        let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
        let target = row(at: convert(event.locationInWindow, from: nil))
        if modifiers.isEmpty, target >= 0 {
            window?.makeFirstResponder(self)
            if selectedRowIndexes != IndexSet(integer: target) {
                selectRowIndexes([target], byExtendingSelection: false)
            }
        }
        super.mouseDown(with: event)
        if modifiers.isEmpty, target >= 0, isRowSelected(target) { openRow?(target) }
    }

    override func keyDown(with event: NSEvent) {
        guard window?.firstResponder === self else { super.keyDown(with: event); return }
        let mods = event.modifierFlags.intersection([.command, .option, .control, .shift])
        if [51, 117].contains(Int(event.keyCode)), mods.isEmpty {
            removeSelection?()
        } else if event.charactersIgnoringModifiers?.lowercased() == "a", mods == .command {
            selectAll(nil)
        } else {
            super.keyDown(with: event)
        }
    }

    override func becomeFirstResponder() -> Bool {
        let accepted = super.becomeFirstResponder()
        if accepted { refreshRings() }
        return accepted
    }

    override func resignFirstResponder() -> Bool {
        let resigned = super.resignFirstResponder()
        if resigned { refreshRings() }
        return resigned
    }

    private func refreshRings() {
        DispatchQueue.main.async { [weak self] in
            self?.enumerateAvailableRowViews { row, _ in row.needsDisplay = true }
        }
    }
}

private final class QueueRow: NSTableRowView {
    var accent = NSColor.controlAccentColor {
        didSet { if oldValue != accent { needsDisplay = true } }
    }
    override var interiorBackgroundStyle: NSView.BackgroundStyle { .normal }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override var isSelected: Bool {
        didSet { if numberOfColumns > 0 { (view(atColumn: 0) as? QueueCell)?.setSelected(isSelected) } }
    }

    override func drawSelection(in dirtyRect: NSRect) {
        let focused = window?.isKeyWindow == true && window?.firstResponder === superview
        let box = bounds.insetBy(dx: 2, dy: 1.5)
        let path = NSBezierPath(roundedRect: box, xRadius: 9, yRadius: 9)
        accent.withAlphaComponent(focused ? 0.21 : 0.14).setFill()
        path.fill()
        accent.withAlphaComponent(focused ? 0.68 : 0.40).setStroke()
        path.lineWidth = NSWorkspace.shared.accessibilityDisplayShouldIncreaseContrast ? 1.75 : 0.9
        path.stroke()
    }
}

private final class QueueCell: NSTableCellView {
    var remove: (() -> Void)?
    private let symbol = NSImageView()
    private let name = NSTextField(labelWithString: "")
    private let status = NSTextField(labelWithString: "")
    private let cross = NSButton()
    private var tracking: NSTrackingArea?
    private var selected = false
    private var hovering = false
    private var symbolName: String?
    private var jobID: UUID?

    override init(frame: NSRect) {
        super.init(frame: frame)
        symbol.imageScaling = .scaleProportionallyDown
        symbol.setAccessibilityElement(false)
        name.font = .systemFont(ofSize: 13, weight: .medium)
        status.font = .systemFont(ofSize: 11)
        status.textColor = .secondaryLabelColor
        for field in [name, status] {
            field.lineBreakMode = .byTruncatingMiddle
            field.maximumNumberOfLines = 1
            field.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        }
        let labels = NSStackView(views: [name, status])
        labels.orientation = .vertical
        labels.alignment = .leading
        labels.spacing = 2
        cross.isBordered = false
        cross.bezelStyle = .inline
        cross.image = NSImage(systemSymbolName: "xmark.circle.fill", accessibilityDescription: nil)
        cross.contentTintColor = .secondaryLabelColor
        cross.isHidden = true
        cross.target = self
        cross.action = #selector(removeRow)
        cross.setButtonType(.momentaryPushIn)
        cross.imagePosition = .imageOnly
        for view in [symbol, labels, cross] { view.translatesAutoresizingMaskIntoConstraints = false; addSubview(view) }
        NSLayoutConstraint.activate([
            symbol.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 10), symbol.widthAnchor.constraint(equalToConstant: 16),
            symbol.heightAnchor.constraint(equalToConstant: 16), symbol.centerYAnchor.constraint(equalTo: centerYAnchor),
            labels.leadingAnchor.constraint(equalTo: symbol.trailingAnchor, constant: 7), labels.centerYAnchor.constraint(equalTo: centerYAnchor),
            labels.trailingAnchor.constraint(lessThanOrEqualTo: cross.leadingAnchor, constant: -3),
            cross.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -5), cross.widthAnchor.constraint(equalToConstant: 24),
            cross.heightAnchor.constraint(equalToConstant: 26), cross.centerYAnchor.constraint(equalTo: centerYAnchor)
        ])
    }

    required init?(coder: NSCoder) { fatalError("QueueCell is created programmatically") }

    func update(name filename: String, status detail: String, symbol systemName: String, color: NSColor, deleting: Bool, id: UUID) {
        if name.stringValue != filename { name.stringValue = filename }
        let statusText = deleting ? "Удаление…" : detail
        if status.stringValue != statusText { status.stringValue = statusText }
        if symbolName != systemName {
            symbolName = systemName
            symbol.image = NSImage(systemSymbolName: systemName, accessibilityDescription: nil)
        }
        if symbol.contentTintColor != color { symbol.contentTintColor = color }
        if cross.isEnabled == deleting { cross.isEnabled = !deleting }
        if jobID != id || toolTip != filename {
            jobID = id
            toolTip = filename
            cross.toolTip = "Убрать из очереди"
            cross.setAccessibilityLabel("Убрать " + filename + " из очереди")
            cross.setAccessibilityIdentifier("fari.remove." + id.uuidString)
        }
    }

    func setSelected(_ value: Bool) {
        guard selected != value else { return }
        selected = value
        updateCross()
    }
    @objc private func removeRow() { remove?() }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func hitTest(_ point: NSPoint) -> NSView? {
        // Labels and icons are parts of the row. The remove button keeps its own mouse handling.
        guard let hit = super.hitTest(point) else { return nil }
        return hit === cross || hit.isDescendant(of: cross) ? cross : self
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking { removeTrackingArea(tracking) }
        let area = NSTrackingArea(rect: .zero, options: [.inVisibleRect, .mouseEnteredAndExited, .activeInKeyWindow], owner: self)
        addTrackingArea(area)
        tracking = area
    }

    override func mouseEntered(with event: NSEvent) { hovering = true; updateCross() }
    override func mouseExited(with event: NSEvent) { hovering = false; updateCross() }
    private func updateCross() { cross.isHidden = !selected && !hovering }
}
