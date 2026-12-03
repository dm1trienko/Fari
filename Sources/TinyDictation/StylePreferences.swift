import Foundation

enum TranscriptStyle: String, CaseIterable, Identifiable, Codable, Sendable {
    case original
    case clean
    case personal

    var id: String { rawValue }

    var title: String {
        switch self {
        case .original: return "Исходный текст"
        case .clean: return "Чистовая диктовка"
        case .personal: return "Мой стиль"
        }
    }
}

struct StyleProfile: Equatable, Codable, Sendable {
    var style: TranscriptStyle
    var rules: String
}

enum StylePreferences {
    private static let key = "transcriptStyling.profile.v1"

    static var current: StyleProfile { load(from: .standard) }

    static func save(_ profile: StyleProfile) { save(profile, in: .standard) }

    static func load(from defaults: UserDefaults) -> StyleProfile {
        let record = defaults.dictionary(forKey: key)
        let style = (record?["style"] as? String).flatMap(TranscriptStyle.init(rawValue:)) ?? .original
        return StyleProfile(style: style, rules: record?["rules"] as? String ?? "")
    }

    static func save(_ profile: StyleProfile, in defaults: UserDefaults) {
        defaults.set(["style": profile.style.rawValue, "rules": profile.rules], forKey: key)
    }
}
