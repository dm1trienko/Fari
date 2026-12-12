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

    var hasRules: Bool { !rules.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
}

enum StylePreferences {
    private static let key = "transcriptStyling.profile.v1"
    private static let hintKey = "transcriptStyling.inactiveRulesHint.v1"

    static var current: StyleProfile { load(from: .standard) }

    static func save(_ profile: StyleProfile) { save(profile, in: .standard) }

    static func load(from defaults: UserDefaults) -> StyleProfile {
        let record = defaults.dictionary(forKey: key)
        let style = (record?["style"] as? String).flatMap(TranscriptStyle.init(rawValue:)) ?? .original
        return StyleProfile(style: style, rules: record?["rules"] as? String ?? "")
    }

    static func save(_ profile: StyleProfile, in defaults: UserDefaults) {
        defaults.set(["style": profile.style.rawValue, "rules": profile.rules], forKey: key)
        defaults.set(true, forKey: hintKey)
    }

    // Older versions permitted saving personal rules without switching on the editor.
    // Keep an intentional opt-out intact. Explain the dormant rules just once.
    static func takeLegacyHint(for profile: StyleProfile, in defaults: UserDefaults = .standard) -> String? {
        guard profile.style == .original, profile.hasRules, !defaults.bool(forKey: hintKey),
              profile == load(from: defaults) else { return nil }
        defaults.set(true, forKey: hintKey)
        return "Личные правила выключены. Включи «Мой стиль» в настройках."
    }
}
