import Foundation

enum DictationStorage: String, CaseIterable, Identifiable {
    case untilTranscribed, always, textOnly
    var id: String { rawValue }
    static var current: Self {
        Self(rawValue: UserDefaults.standard.string(forKey: "fari.dictationStorage") ?? "") ?? .untilTranscribed
    }

    var title: String {
        switch self {
        case .untilTranscribed: return "До расшифровки"
        case .always: return "Всегда"
        case .textOnly: return "Только текст"
        }
    }

    var detail: String {
        switch self {
        case .untilTranscribed: return "Звук хранится на Mac до успешной расшифровки. При сбое запись останется в истории для повтора."
        case .always: return "Аудио можно слушать и сохранять из истории. Оно останется на Mac до удаления записи. Один час занимает около 115 МБ."
        case .textOnly: return "В истории останется только текст. При сбое модели восстановить звук и повторить распознавание не получится."
        }
    }
}

enum DictationState: String, Hashable, Sendable {
    case cancelled, interrupted

    var title: String { self == .cancelled ? "Отменено" : "Прервано" }
}
