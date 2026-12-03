#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-queue-selection.XXXXXX")
trap '/bin/rm -f "$scratch/Probe.swift" "$scratch/probe"; /bin/rmdir "$scratch"' EXIT

/bin/cat "$project/Sources/TinyDictation/QueueJobList.swift" > "$scratch/Probe.swift"
/bin/cat >> "$scratch/Probe.swift" <<'SWIFT'

enum QueueJobStatus { case done, running, waiting, failed }
struct TranscriptionJob { let id = UUID(); let fileName: String; let status: QueueJobStatus }

@main struct QueueSelectionProbe {
    @MainActor static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.finishLaunching()
        let front = NSWorkspace.shared.frontmostApplication?.processIdentifier
        let jobs = [
            TranscriptionJob(fileName: "Готовый.wav", status: .done),
            TranscriptionJob(fileName: "Обработка.mp3", status: .running),
            TranscriptionJob(fileName: "Ожидает.m4a", status: .waiting),
            TranscriptionJob(fileName: "Сбой.ogg", status: .failed),
        ]
        let initial: Set<UUID> = [jobs[0].id]
        var selection = initial
        var opened: [UUID] = []
        func snapshot(_ binding: Set<UUID>, progress: Int = 0) -> QueueJobList {
            QueueJobList(jobs: jobs, selection: binding, removing: [], accent: .systemTeal,
                         status: { job in job.status == .running ? "Распознавание \(progress)%" : String(describing: job.status) },
                         icon: { _ in "waveform" }, onSelect: { ids, _ in selection = ids },
                         onRemove: { _ in })
        }

        let coordinator = QueueJobList.Coordinator(owner: snapshot(initial))
        let table = QueueTable()
        table.addTableColumn(NSTableColumn(identifier: .init("file")))
        table.columnAutoresizingStyle = .lastColumnOnlyAutoresizingStyle
        table.headerView = nil
        table.style = .plain
        table.rowHeight = 46
        table.allowsMultipleSelection = true
        table.allowsEmptySelection = true
        table.dataSource = coordinator
        table.delegate = coordinator
        table.openRow = { index in opened.append(jobs[index].id) }
        let scroll = NSScrollView(frame: NSRect(x: 0, y: 0, width: 345, height: 245))
        scroll.documentView = table
        let window = NSWindow(contentRect: scroll.frame, styleMask: [.titled], backing: .buffered, defer: false)
        window.contentView = scroll
        window.orderFrontRegardless()
        defer { window.orderOut(nil) }
        RunLoop.current.run(until: Date().addingTimeInterval(0.06))
        window.layoutIfNeeded()
        coordinator.update(snapshot(initial), table: table)
        window.displayIfNeeded()
        _ = table.view(atColumn: 0, row: 1, makeIfNecessary: true)
        expect(!window.isKeyWindow, "Test window must start inactive")
        expect(table.selectedRowIndexes == [0], "Initial selection")

        table.selectRowIndexes([2], byExtendingSelection: false)
        coordinator.update(snapshot(initial, progress: 13), table: table)
        expect(table.selectedRowIndexes == [2] && selection == [jobs[2].id],
               "Progress render must not restore the old binding")
        coordinator.update(snapshot(selection), table: table)

        var sequence = 0
        func click(_ row: Int, first: Bool = false) {
            let point = table.convert(NSPoint(x: 42, y: table.rect(ofRow: row).midY), to: nil)
            func mouse(_ type: NSEvent.EventType) -> NSEvent {
                sequence += 1
                return NSEvent.mouseEvent(with: type, location: point, modifierFlags: [],
                    timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: window.windowNumber,
                    context: nil, eventNumber: sequence, clickCount: 1,
                    pressure: type == .leftMouseDown ? 1 : 0)!
            }
            let down = mouse(.leftMouseDown)
            let up = mouse(.leftMouseUp)
            if first {
                let hit = table.hitTest(table.convert(point, from: nil))
                expect(hit?.acceptsFirstMouse(for: down) == true, "Label must accept the first mouse event")
            }
            app.postEvent(up, atStart: true)
            window.sendEvent(down)
            window.sendEvent(up)
            let current = jobs[row].id
            expect(selection == [current] && table.selectedRowIndexes == IndexSet(integer: row),
                   "One click must select the clicked row")
            expect(opened.last == current, "One click must open the clicked row")
        }

        click(1, first: true)
        var progress = 14
        for row in [2, 0, 1, 3, 2, 1, 0, 3, 1, 2, 0, 1] {
            let delayed = selection
            let openCount = opened.count
            click(row)
            expect(opened.count == openCount + 1, "The detail action must run once")
            for _ in 0..<20 {
                coordinator.update(snapshot(delayed, progress: progress), table: table)
                progress = (progress + 1) % 100
            }
            expect(table.selectedRowIndexes == IndexSet(integer: row), "Delayed progress changed the selected row")
            coordinator.update(snapshot(selection, progress: progress), table: table)
        }
        expect(NSWorkspace.shared.frontmostApplication?.processIdentifier == front, "Probe must not activate its app")
        print("PASS first mouse and 12 selections interleaved with 240 delayed progress renders")
    }

    static func expect(_ condition: @autoclosure () -> Bool, _ description: String) {
        guard condition() else {
            fputs("FAIL \(description)\n", stderr)
            exit(EXIT_FAILURE)
        }
    }
}
SWIFT

/usr/bin/swiftc -swift-version 5 -parse-as-library "$scratch/Probe.swift" -o "$scratch/probe"
"$scratch/probe"
