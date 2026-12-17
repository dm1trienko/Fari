using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Fari;

public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>All expensive reads run off the UI thread. Metadata edits always merge
/// into the most recent session so a new bookmark or note cannot be overwritten.</summary>
public sealed class AudioJobs(MediaTools media, SpeechService speech, SpeakerService speakers, string temporary)
{
    private static IProgress<double> Part(IProgress<double> handler, double start, double size) =>
        new InlineProgress<double>(p => handler.Report(start + Math.Clamp(p, 0, 1) * size));

    public async Task<IReadOnlyList<RecorderPhrase>> FileAsync(string file, string model, IProgress<double> progress,
        CancellationToken ct, bool identify = false, Guid? id = null)
    {
        TranscriptModels.Validate(model, identify);
        if (identify && !speakers.Installed) throw new InvalidOperationException("Сначала загрузи модуль голосов в настройках.");
        Directory.CreateDirectory(temporary);
        var path = Path.Combine(temporary, Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            var info = await media.ProbeAsync(file, ct).ConfigureAwait(false);
            await media.EncodeAsync(media.DecodeAsync(file, ct: ct), path, RecorderQuality.Wav,
                info.Seconds, Part(progress, 0, .13), ct).ConfigureAwait(false);
            var phrases = await speech.RecognizeAsync(path, id ?? Guid.NewGuid(), model,
                Part(progress, .13, identify ? .56 : .87), ct).ConfigureAwait(false);
            if (identify && phrases.Count > 0) phrases = await speakers.AssignAsync(path, phrases, ct).ConfigureAwait(false);
            progress.Report(1);
            return phrases;
        }
        finally { MediaTools.TryRemove(path); }
    }

    public async Task<RecorderSession> ImportAsync(RecordingLibrary library, string sourcePath, Guid? folderId,
        bool separate, IProgress<double> progress, CancellationToken ct)
    {
        var path = MediaTools.FileInput(sourcePath);
        // Both FFmpeg passes must refer to the same stereo file. Windows also
        // enforces this read lease for writers that would replace the path.
        await using var importLease = File.OpenRead(path);
        var sourceHash = separate ? await MediaTools.HashAsync(path,ct).ConfigureAwait(false) : null;
        var info = await media.ProbeAsync(path, ct).ConfigureAwait(false);
        if (separate && info.Channels != 2) throw new InvalidDataException("Для разделения каналов нужен стереофайл.");
        int n = separate ? 2 : 1;
        string title = Path.GetFileNameWithoutExtension(sourcePath);
        var item = new RecorderSession { Title = title, ManuallyNamed = true, FolderId = folderId,
            Mode = RecorderMode.Custom, Quality = RecorderQuality.Wav };
        for (int i = 0; i < n; i++)
        {
            var s = RecorderSource.App("import", n == 1 ? title : i == 0 ? "Левый канал" : "Правый канал");
            item.Tracks.Add(new RecorderTrack { Source = s, File = s.Filename });
        }
        Directory.CreateDirectory(temporary);
        var staging = Directory.CreateTempSubdirectory("FariImport-");
        try
        {
            // Complete each conversion before publishing the directory. Cancellation
            // never removes anything from the chosen file's original location.
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                var track = item.Tracks[i];
                var file = Path.Combine(staging.FullName, track.File);
                if (info.Seconds * 96000 * n > library.GetFreeBytes() - library.MinimumFreeBytes)
                    throw new IOException("Недостаточно места в библиотеке для исходных дорожек.");
                await media.EncodeAsync(media.DecodeAsync(path, channel: separate ? i : null, ct: ct),
                    file, RecorderQuality.Wav, info.Seconds, Part(progress, i * .9 / n, .7 / n), ct).ConfigureAwait(false);
                var stats = await media.AnalyzeAsync(file, ct).ConfigureAwait(false);
                track.Bytes = new FileInfo(file).Length;
                track.Duration = stats.Seconds;
                track.Waveform = stats.Peaks;
                track.Sha256 = stats.Digest;
                item.Duration = Math.Max(item.Duration, stats.Seconds);
                progress.Report((i+1)*.9/n);
            }
            ct.ThrowIfCancellationRequested();
            if (sourceHash != null && sourceHash != await MediaTools.HashAsync(path,ct).ConfigureAwait(false))
                throw new IOException("Во время разделения каналов файл изменился. Импорт остановлен.");
            string dir = library.Create(item);
            try
            {
                foreach (var track in item.Tracks)
                {
                    string destination = Path.Combine(dir, track.File);
                    string temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".copy");
                    try
                    {
                        await using (var from = File.OpenRead(Path.Combine(staging.FullName, track.File)))
                        await using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            await from.CopyToAsync(to, ct).ConfigureAwait(false);
                            to.Flush(true);
                        }
                        if (await MediaTools.HashAsync(temp, ct).ConfigureAwait(false) != track.Sha256)
                            throw new IOException("Контрольная сумма дорожки не совпала.");
                        File.Move(temp, destination);
                    }
                    finally { MediaTools.TryRemove(temp); }
                }
                item.Finished = true;
                library.Save(item);
            }
            catch
            {
                foreach (var track in item.Tracks)
                    await RemoveUnchangedAsync(Path.Combine(dir,track.File), track.Sha256).ConfigureAwait(false);
                library.AbandonEmpty(item.Id);
                throw;
            }
            finally { library.Release(item.Id); }
            progress.Report(1);
            return item;
        }
        finally
        {
            try { staging.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<RecorderSession> PrepareAsync(RecordingLibrary library, Guid id, string? model,
        IReadOnlySet<Guid>? selected, bool smartName, bool separateSpeakers, bool convert,
        IProgress<double> progress, CancellationToken ct)
    {
        if (model != null) TranscriptModels.Validate(model, separateSpeakers);
        var item = library.Update(id, s =>
        {
            s.Pending = new RecorderPreparation { Convert = convert, Model = model, SmartName = smartName, Speakers = separateSpeakers };
            if (selected is not null)
                foreach (var track in s.Tracks) track.Source.Transcribe = selected.Contains(track.Id);
        });
        var directory = library.DirectoryFor(id);
        var inputs = item.Tracks.Where(t => t.Duration > 0 && (selected?.Contains(t.Id) ?? t.Source.Transcribe)).ToArray();
        if (model != null && inputs.Length == 0) throw new InvalidOperationException("Нет выбранных звуковых дорожек.");
        double work = Math.Max(1, (convert ? item.Tracks.Count : 0) + (model == null ? 0 : inputs.Length * 4));
        int done = 0;
        if (convert)
        {
            foreach (var source in item.Tracks)
            {
                ct.ThrowIfCancellationRequested();
                if (source.Duration > 0)
                    await ConvertTrackAsync(library, item, source, directory, Part(progress, done/work, 1/work), ct).ConfigureAwait(false);
                progress.Report(++done/work);
            }
            item = library.Update(id, s => { if (s.Pending is { } p) p.Convert = false; });
        }
        var phrases = new List<RecorderPhrase>();
        if (model is not null)
        {
            foreach (var input in inputs)
            {
                ct.ThrowIfCancellationRequested();
                var track = item.Tracks.Single(t => t.Id == input.Id);
                var path = MediaTools.TrackPath(directory, track);
                var fingerprint = await MediaTools.HashAsync(path,ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(track.Sha256) && !StringComparer.OrdinalIgnoreCase.Equals(track.Sha256,fingerprint))
                    throw new IOException("Звук изменился после сохранения. Расшифровка остановлена.");
                var result = await FileAsync(path, model, Part(progress, done/work, 4/work), ct, separateSpeakers, track.Id)
                    .ConfigureAwait(false);
                if (fingerprint != await MediaTools.HashAsync(path,ct).ConfigureAwait(false))
                    throw new IOException("Дорожка изменилась во время расшифровки.");
                phrases.AddRange(result.Where(p => !string.IsNullOrWhiteSpace(p.Text)));
                done += 4;
            }
        }
        ct.ThrowIfCancellationRequested();
        return library.Update(id, s =>
        {
            if (model != null)
            {
                var ids = inputs.Select(t => t.Id).ToHashSet();
                // A recognizer can finish normally without finding speech.
                // Commit the selected tracks as a group only once every
                // existing transcript has a replacement. Keep Pending on
                // failure so a retry can use the same set of tracks.
                var recognized = phrases.Select(p => p.SourceId).ToHashSet();
                if (s.Phrases.Any(p => ids.Contains(p.SourceId) && !recognized.Contains(p.SourceId) &&
                                       !string.IsNullOrWhiteSpace(p.Text)))
                    throw new InvalidDataException("Для одной из дорожек не получен новый текст. Прежняя расшифровка сохранена.");
                s.Phrases = s.Phrases.Where(p => !ids.Contains(p.SourceId)).Concat(phrases)
                    .OrderBy(p => p.Start).ThenBy(p => p.End).ToList();
                s.Model = model;
                if (smartName && !s.ManuallyNamed && SpeechService.SuggestTitle(s.Phrases) is { Length: >0 } title)
                    s.Title = title;
            }
            s.Pending = null;
        });
    }

    private async Task ConvertTrackAsync(RecordingLibrary library, RecorderSession item, RecorderTrack source,
        string directory, IProgress<double> progress, CancellationToken ct)
    {
        var original = MediaTools.TrackPath(directory, source);
        bool change = source.File.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && item.Quality != RecorderQuality.Wav;
        var target = change ? Path.ChangeExtension(original, MediaTools.Extension(item.Quality)) : original;
        var digest = await MediaTools.HashAsync(original, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(source.Sha256) && !StringComparer.OrdinalIgnoreCase.Equals(source.Sha256,digest))
            throw new IOException("Дорожка была изменена. Исходный файл сохранен.");
        // Verify a unique staging file first. Cancellation must not reserve the
        // final track name or remove an unrelated recording put there by a user.
        var stage = change ? Path.Combine(directory, "fari-" + Guid.NewGuid().ToString("N") +
            MediaTools.Extension(item.Quality)) : original;
        bool ownsTarget = false, ownsStage = false;
        string? targetHash = null;
        try
        {
            if (change)
            {
                await media.EncodeAsync(media.DecodeAsync(original, ct: ct), stage, item.Quality,
                    source.Duration, Part(progress,0,.7),ct,encodedDigest: hash => targetHash = hash).ConfigureAwait(false);
                ownsStage = true;
            }
            var analysis = await media.AnalyzeAsync(stage, ct).ConfigureAwait(false);
            if (analysis.Digest != (change ? targetHash : digest))
                throw new IOException("Временная дорожка изменилась. Исходный звук сохранен.");
            targetHash = analysis.Digest;
            if (Math.Abs(analysis.Seconds - source.Duration) > .15)
                throw new IOException("Длительность дорожки изменилась. Оригинал сохранен.");
            if (change && item.Quality == RecorderQuality.Lossless &&
                !await SameSamplesAsync(original, stage, ct).ConfigureAwait(false))
                throw new IOException("После сжатия изменился звук. Оригинал сохранен.");
            if (digest != await MediaTools.HashAsync(original, ct).ConfigureAwait(false))
                throw new IOException("Дорожка была изменена во время обработки.");
            ct.ThrowIfCancellationRequested();
            if (change)
            {
                File.Move(stage, target);
                ownsStage = false;
                ownsTarget = true;
            }
            // Keep a read lease until the manifest commit and removal of the
            // original. On Windows this denies a concurrent replace or write.
            await using var saved = File.OpenRead(target);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(saved,ct).ConfigureAwait(false)) != targetHash)
                throw new IOException("Файл подменен после обработки. Исходный звук сохранен.");
            long bytes = saved.Length;
            library.Update(item.Id, s =>
            {
                var track = s.Tracks.Single(t => t.Id == source.Id);
                if (track.File != source.File) throw new IOException("Дорожка уже обновлена.");
                track.File = Path.GetFileName(target);
                track.Bytes = bytes;
                track.Waveform = analysis.Peaks;
                track.Sha256 = targetHash;
            });
            ownsTarget = false;
            if (change) await RemoveUnchangedAsync(original, digest).ConfigureAwait(false);
            progress.Report(1);
        }
        finally
        {
            if (ownsTarget) await RemoveUnchangedAsync(target,targetHash).ConfigureAwait(false);
            if (ownsStage) await RemoveUnchangedAsync(stage,targetHash).ConfigureAwait(false);
        }
    }

    private async Task<bool> SameSamplesAsync(string original, string converted, CancellationToken ct)
    {
        await using var a = media.DecodeAsync(original,ct:ct).GetAsyncEnumerator(ct);
        await using var b = media.DecodeAsync(converted,ct:ct).GetAsyncEnumerator(ct);
        while (await a.MoveNextAsync().ConfigureAwait(false))
            if (!await b.MoveNextAsync().ConfigureAwait(false) || !a.Current.AsSpan().SequenceEqual(b.Current)) return false;
        return !await b.MoveNextAsync().ConfigureAwait(false);
    }

    // Delete by an open Windows handle, with concurrent renames and writes denied.
    // A replacement WAV with the same duration must never be treated as our staging file.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint method, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte info, int size);

    private static async Task RemoveUnchangedAsync(string path, string? digest)
    {
        if (string.IsNullOrEmpty(digest)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = CreateFileW(path, 0x80010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
                if (handle.IsInvalid) return;
                RecordingWav.ValidateSingleLink(handle);
                using var stream = new FileStream(handle, FileAccess.Read);
                var check = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
                if (Convert.ToHexStringLower(check) == digest)
                {
                    byte remove = 1;
                    _ = SetFileInformationByHandle(handle, 4, ref remove, 1);
                }
            }
            else if (File.Exists(path) && new FileInfo(path).LinkTarget == null &&
                     await MediaTools.HashAsync(path, CancellationToken.None).ConfigureAwait(false) == digest)
                File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
