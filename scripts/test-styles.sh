#!/bin/bash
# Add --model to run the real local Gemma editor. This script never downloads a model.
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d "${TMPDIR:-/tmp}/fari-style-check.XXXXXX")
trap '/bin/rm -rf "$scratch"' EXIT
cd "$project"
app="$scratch/Check.app/Contents"
mkdir -p "$app/Helpers" "$app/MacOS"
cp Info.plist "$app/Info.plist"
plutil -replace CFBundleIdentifier -string local.fari.style-check "$app/Info.plist"
plutil -replace CFBundleExecutable -string Check "$app/Info.plist"
clang -O2 Sources/MediaToolGuard/main.c -o "$app/Helpers/fari-media"
cat > "$scratch/Probe.swift" <<'SWIFT'
import Foundation

@main enum Check {
    static func main() async throws {
        let suite = "local.fari.styletest." + UUID().uuidString
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }
        let rules = "Пиши вежливо, обращайся на вы."
        defaults.set(["style": "original", "rules": rules], forKey: "transcriptStyling.profile.v1")
        let legacy = StylePreferences.load(from: defaults)
        precondition(legacy.style == .original)
        precondition(StylePreferences.takeLegacyHint(for: legacy, in: defaults) != nil)
        precondition(StylePreferences.takeLegacyHint(for: legacy, in: defaults) == nil)
        let personal = StyleProfile(style: .personal, rules: rules)
        StylePreferences.save(personal, in: defaults)
        precondition(StylePreferences.load(from: defaults) == personal)
        StylePreferences.save(legacy, in: defaults)
        let unedited = try await TranscriptStyling.edit("тест", profile: legacy, progress: { _ in }) { _,_ in
            fatalError("Original mode should not start the editor")
        }
        precondition(unedited.text == "тест" && unedited.feedback == nil)
        let clean = StyleProfile(style: .clean, rules: rules)
        let request = "привет можешь отправить мне отчет до завтра"
        let polite = "Здравствуйте! Не могли бы Вы, пожалуйста, отправить мне отчет до завтра?"
        let sample = "ну я я завтра приду к девяти а потом мы посмотрим черновик"
        func test(_ source: String, _ response: String, accept: Bool, profile: StyleProfile) async throws {
            let edit = try await TranscriptStyling.edit(source, profile: profile, progress: { _ in }) { _, json in
                let payload = try JSONSerialization.jsonObject(with: Data(json.utf8)) as! [String: String]
                precondition(payload["text"] == source)
                precondition(payload["styleRules"] == (profile.style == .personal ? rules : nil))
                return response
            }
            precondition(edit.text == (accept ? response : source) && (edit.feedback == nil) == accept)
        }
        try await test(request, polite, accept: true, profile: personal)
        try await test(request, polite, accept: false, profile: clean)
        try await test("мне нужно чтобы ты сделал это", "Мне нужно, чтобы вы сделали это.", accept: true, profile: personal)
        try await test(sample, "Я завтра приду к девяти, а потом мы посмотрим черновик.", accept: true, profile: clean)
        let facts = "Я не отправлю Анне 550 рублей, если встречу отменят."
        for reply in [facts, "", facts.replacingOccurrences(of: "не ", with: ""),
                      facts.replacingOccurrences(of: "550", with: "560"),
                      facts.replacingOccurrences(of: "Анне", with: "Ивану"),
                      facts.replacingOccurrences(of: "если", with: "когда")] {
            try await test(facts, reply, accept: false, profile: personal)
        }
        print("PASS style settings, opt-out, courtesy, protected facts, no-op feedback")
        guard CommandLine.arguments.contains("--model") else { return }
        guard StyleRuntime.isInstalled else { print("Local Gemma editor is not installed."); exit(1) }
        let polished = try await TranscriptStyling.edit(sample, profile: clean, progress: { _ in })
        precondition(polished.text != sample && polished.feedback == nil)
        let addressed = try await TranscriptStyling.edit(request, profile: personal, progress: { _ in })
        precondition(addressed.text != request && addressed.feedback == nil)
        print("PASS local Gemma:", polished.text, addressed.text)
    }
}
SWIFT
/usr/bin/swiftc -swift-version 5 Sources/TinyDictation/{StylePreferences,StyleRuntime,TranscriptStyling}.swift \
    "$scratch/Probe.swift" -o "$app/MacOS/Check"
"$app/MacOS/Check" "$@"
