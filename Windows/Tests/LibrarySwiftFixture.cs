namespace Fari.Tests;

// Synthetic session emitted by Sources/TinyDictation/RecorderModels.swift
// using RecorderCodec.encode, then indented for readability.
internal static class LibrarySwiftFixture
{
    internal const string Manifest = """
    {
      "bookmarks": [
        {
          "id": "E2345678-ABCD-EF01-2345-6789ABCDEF00",
          "time": 0.5,
          "title": "Тезис"
        }
      ],
      "date": 1790000123456,
      "duration": 1,
      "events": [
        {
          "id": "F2345678-ABCD-EF01-2345-6789ABCDEF00",
          "message": "Подключен вход",
          "sourceID": "B2345678-ABCD-EF01-2345-6789ABCDEF00",
          "time": 0.25
        }
      ],
      "finished": true,
      "folderID": "D2345678-ABCD-EF01-2345-6789ABCDEF00",
      "id": "A2345678-ABCD-EF01-2345-6789ABCDEF00",
      "interrupted": false,
      "manuallyNamed": false,
      "mode": "conversation",
      "model": "test-model",
      "notes": "Заметка",
      "phrases": [
        {
          "end": 0.7,
          "id": "12345678-ABCD-EF01-2345-6789ABCDEF00",
          "sourceID": "B2345678-ABCD-EF01-2345-6789ABCDEF00",
          "speaker": 2,
          "start": 0.1,
          "text": "Ёмкость системы"
        }
      ],
      "pinned": true,
      "quality": "wav",
      "title": "Разговор о физике",
      "tracks": [
        {
          "bytes": 96080,
          "duration": 1,
          "file": "b2345678-abcd-ef01-2345-6789abcdef00.wav",
          "source": {
            "effects": {
              "bass": 0,
              "compression": true,
              "enabled": true,
              "highPass": true,
              "noiseReduction": true,
              "treble": 0
            },
            "excludeIDs": [
              "private.exclude.uid"
            ],
            "gain": 1,
            "id": "B2345678-ABCD-EF01-2345-6789ABCDEF00",
            "kind": "application",
            "muted": false,
            "name": "Конференция",
            "outputUIDs": [
              "private.output.uid"
            ],
            "record": true,
            "redirect": false,
            "transcribe": true,
            "uid": "private.application.uid"
          },
          "waveform": [
            0.1,
            0.9
          ]
        }
      ],
      "version": 1
    }
    """;

    internal const string Folders = """
    [
      {
        "id": "C2345678-ABCD-EF01-2345-6789ABCDEF00",
        "name": "Обучение"
      },
      {
        "id": "D2345678-ABCD-EF01-2345-6789ABCDEF00",
        "name": "Механика",
        "parentID": "C2345678-ABCD-EF01-2345-6789ABCDEF00"
      }
    ]
    """;

    internal static readonly Guid Id = Guid.Parse("a2345678-abcd-ef01-2345-6789abcdef00");
    internal static string Create(string root)
    {
        string directory = Path.Combine(root, "2026", "09", Id.ToString("D"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(root, "folders.json"), Folders);
        File.WriteAllText(Path.Combine(directory, "session.json"), Manifest);
        using var audio = new RecordingWav(Path.Combine(directory, "b2345678-abcd-ef01-2345-6789abcdef00.wav"));
        audio.Resize(AudioClock.Rate);
        return directory;
    }
}
