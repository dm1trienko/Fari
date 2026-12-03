import Foundation

enum TimedTranscription {
    /// Each engine supplies finalized word times on its own acoustic frame grid.
    /// The optional speaker lookup uses the same decoded audio's clock.
    static func generate(file: URL, model: SpeechModel,
                         speakerForWord: (@Sendable (TimeInterval, TimeInterval) -> Int?)? = nil,
                         progress: @escaping @Sendable (Double) -> Void) async throws -> [TranscriptSegment] {
        let job = MediaAudioCancellation()
        let resources = Bundle.main.resourceURL ?? Bundle.main.bundleURL
        let timeline = TranscriptTimeline(offset: model == .tiny ? TinySession.timestampOffset : 0,
                                          speakerForWord: speakerForWord)
        try Task.checkCancellation()
        progress(0)
        return try await withTaskCancellationHandler {
            let segments = try await Task.detached(priority: .userInitiated) {
                try job.check()
                _ = try FileTranscription.recognize(file: file, resources: resources, model: model,
                                                    job: job, timeline: timeline) { fraction, _ in
                    if let fraction { progress(fraction) }
                }
                let result = try timeline.finish()
                try job.check()
                return result
            }.value
            try Task.checkCancellation()
            progress(1)
            return segments
        } onCancel: { job.cancel() }
    }
}

/// Keeps only concluded phrases and one in progress. Both recognizers publish word events in order.
final class TranscriptTimeline: @unchecked Sendable {
    private let offset: TimeInterval
    private let speakerForWord: (@Sendable (TimeInterval, TimeInterval) -> Int?)?
    private let lock = NSLock()
    private var duration: TimeInterval = 0
    private var segments: [TranscriptSegment] = []
    private var start: TimeInterval = 0
    private var end: TimeInterval = 0
    private var text = ""
    private var speaker: Int?
    private var lastWordEndedSentence = false
    private var missingTime = false

    init(offset: TimeInterval, speakerForWord: (@Sendable (TimeInterval, TimeInterval) -> Int?)? = nil) {
        self.offset = offset
        self.speakerForWord = speakerForWord
    }

    func setDuration(_ seconds: TimeInterval) { lock.withLock { duration = seconds } }

    func append(_ words: [RecognitionWord]) {
        lock.withLock {
            for word in words {
                let piece = word.text.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !piece.isEmpty else { continue }
                guard let rawStart = word.start, let rawEnd = word.end,
                      rawStart.isFinite, rawEnd.isFinite, rawEnd >= rawStart else {
                    missingTime = true
                    continue
                }
                let nextStart = max(0, rawStart - offset)
                let nextEnd = max(nextStart, rawEnd - offset)
                let nextSpeaker = speakerForWord?(nextStart, nextEnd)
                if !text.isEmpty {
                    let pause = nextStart - end
                    let length = nextEnd - start
                    let boundary = speaker != nextSpeaker || pause >= 0.7 || length >= 18 ||
                        (lastWordEndedSentence && length >= 7)
                    // Some decoders emit adjacent words on the same acoustic frame.
                    // Such a frame cannot support a new, nonoverlapping phrase.
                    if boundary && nextEnd > end && end > start { flush() }
                    else if speaker != nextSpeaker { speaker = nil }
                }
                if text.isEmpty {
                    start = max(segments.last?.end ?? 0, nextStart)
                    end = nextEnd
                    speaker = nextSpeaker
                } else {
                    if word.join != true { text.append(" ") }
                    end = max(end, nextEnd)
                }
                text.append(piece)
                lastWordEndedSentence = Self.endsSentence(piece)
            }
        }
    }

    private func flush() {
        segments.append(TranscriptSegment(start: start, end: end, text: text, speaker: speaker))
        text = ""
    }

    private static func endsSentence(_ word: String) -> Bool {
        let closers = CharacterSet(charactersIn: "\"'»”’)]}")
        let tail = word.unicodeScalars.last(where: { !closers.contains($0) })
        return tail.map { ".!?…。！？".unicodeScalars.contains($0) } ?? false
    }

    func finish() throws -> [TranscriptSegment] {
        try lock.withLock {
            if !text.isEmpty { flush() }
            guard !missingTime, !segments.isEmpty, duration > 0 else { throw TimelineError() }
            // The final model frame may extend into padding; never export time beyond decoded PCM.
            var result: [TranscriptSegment] = []
            for segment in segments {
                let end = min(segment.end, duration)
                if segment.start < end {
                    result.append(TranscriptSegment(start: segment.start, end: end, text: segment.text, speaker: segment.speaker))
                } else if let last = result.popLast() {
                    result.append(TranscriptSegment(start: last.start, end: last.end,
                                                    text: last.text + " " + segment.text,
                                                    speaker: last.speaker == segment.speaker ? last.speaker : nil))
                } else { throw TimelineError() }
            }
            return result
        }
    }

    private struct TimelineError: LocalizedError {
        var errorDescription: String? { "Модель не вернула временные границы для всей распознанной речи." }
    }
}
