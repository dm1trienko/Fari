import Darwin
import Foundation

enum LegacyPreferences {
    private static let appIDs: Set<String> = ["local.eremey.fari", "local.eremey.fari.dev"]
    private static let previousID = "local.eremey.tinydictation"
    private static let marker = "didImportLegacyPreferencesV1"
    private static let keys = ["speechModel", "shortcut", "microphoneID", "microphoneGain", "placement",
                               "hotKeyPaused", "NSWindow Frame TinyDictationStudio"]

    static func migrateIfNeeded() {
        guard let currentID = Bundle.main.bundleIdentifier, appIDs.contains(currentID) else { return }
        let defaults = UserDefaults.standard
        guard !defaults.bool(forKey: marker),
              let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first else { return }
        let directory = support.appendingPathComponent("Fari", isDirectory: true)
        do { try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700]) }
        catch { return }
        // GUI and headless imports can both be the first Fari launch. Let just one migrate and flush
        // the defaults before the other starts reading or changing the new application's preferences.
        let lock = Darwin.open(directory.appendingPathComponent(".preferences-migration.lock").path,
                               O_WRONLY | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard lock >= 0 else { return }
        defer { Darwin.close(lock) }
        while flock(lock, LOCK_EX) != 0 { if errno != EINTR { return } }
        defaults.synchronize()
        let current = defaults.persistentDomain(forName: currentID) ?? [:]
        guard current[marker] as? Bool != true else { return }
        let legacy = defaults.persistentDomain(forName: previousID) ?? [:]
        for (key, value) in missingSettings(in: current, from: legacy) { defaults.set(value, forKey: key) }
        defaults.set(true, forKey: marker)
        defaults.synchronize()
    }

    static func missingSettings(in current: [String: Any], from legacy: [String: Any]) -> [String: Any] {
        var result: [String: Any] = [:]
        for key in keys where current[key] == nil { result[key] = legacy[key] }
        return result
    }
}
