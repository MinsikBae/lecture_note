using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LectureNotes.Core.Services;

public sealed class LectureArchiveStore(string? indexRoot = null, string? documentsRoot = null)
{
    private readonly string _indexRoot = Path.GetFullPath(indexRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lecture Notes"));
    private readonly string _documentsRoot = documentsRoot is null ? DefaultDocumentsFolder : Path.GetFullPath(documentsRoot);
    private static readonly SemaphoreSlim WriteGate = new(1);

    public static string DefaultDocumentsFolder => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Lecture Notes"));

    public static string DefaultExportFallbackFolder
    {
        get
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : DefaultDocumentsFolder;
        }
    }

    public static string ResolveExportDirectory(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ExportFolder))
        {
            try
            {
                var folder = Path.GetFullPath(settings.ExportFolder);
                if (Directory.Exists(folder))
                    return folder;

                var parent = Directory.GetParent(folder);
                if (parent is not null && parent.Exists)
                {
                    Directory.CreateDirectory(folder);
                    return folder;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // An unavailable configured directory should still let the export dialog open.
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.LastExportFolder) && Directory.Exists(settings.LastExportFolder))
        {
            return Path.GetFullPath(settings.LastExportFolder);
        }

        return DefaultExportFallbackFolder;
    }

    private string Sessions => Path.Combine(_indexRoot, "Sessions");
    private string Deleted => Path.Combine(_indexRoot, "Deleted Sessions");
    private string IndexPath(Guid id)
    {
        var path = Path.Combine(Sessions, $"{id:D}.json");
        if (File.Exists(path))
            return path;
        var uppercase = Path.Combine(Sessions, id.ToString("D").ToUpperInvariant() + ".json");
        return File.Exists(uppercase) ? uppercase : path;
    }

    public string GetSessionFolder(SavedLecture lecture)
    {
        var local = lecture.CreatedAt.ToLocalTime();
        var title = Regex.Replace(lecture.Title.Trim(), @"^(?:\d{4}-\d{2}-\d{2}|\d{6})_", "");
        return Path.Combine(_documentsRoot, local.ToString("yyyy", CultureInfo.InvariantCulture),
            $"{local.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture)}_{SanitizeTitle(title)}_{lecture.Id.ToString("N")[..8]}");
    }

    public static string SanitizeTitle(string title)
    {
        var safe = Regex.Replace(title, "[<>:\"/\\\\|?*\\x00-\\x1F]", "_").Trim().TrimEnd('.');
        if (safe.Length > 80)
            safe = safe[..(char.IsHighSurrogate(safe[79]) ? 79 : 80)].TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(safe))
            return "제목 없음";
        if (Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])\s*(\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            var prefixLength = Math.Min(safe.Length, 79);
            if (char.IsHighSurrogate(safe[prefixLength - 1]))
                prefixLength--;
            safe = "_" + safe[..prefixLength].TrimEnd(' ', '.');
        }
        return safe;
    }

    public async Task<BackupSummary> ExportBackupAsync(string destinationZipPath, string appVersion, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await WorkspaceBackupService.ExportZipAsync(
                destinationZipPath, _documentsRoot, _indexRoot, appVersion, DeletedSessionIds(), ct).ConfigureAwait(false);
        }
        finally { WriteGate.Release(); }
    }

    private HashSet<Guid> DeletedSessionIds()
    {
        var ids = new HashSet<Guid>();
        if (!Directory.Exists(Deleted)) return ids;
        foreach (var path in Directory.EnumerateFiles(Deleted, "*.json"))
        {
            var name = Path.GetFileName(path);
            if (name.Length > 36 && name[36] == '-' && Guid.TryParseExact(name.AsSpan(0, 36), "D", out var id))
                ids.Add(id);
        }
        return ids;
    }

    public async Task<BackupSummary> RestoreBackupAsync(string sourceZipPath, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var deleted = DeletedSessionIds();
            var (summary, sessionFiles, sourceDeleted) = await WorkspaceBackupService.RestoreFilesAsync(
                sourceZipPath, _documentsRoot, _indexRoot, ct, readDeletedSessions: true).ConfigureAwait(false);
            foreach (var path in sessionFiles)
            {
                // Once files are committed, keep the index consistent even if the dialog closes.
                var lecture = await ReadAsync(path).ConfigureAwait(false);
                if (deleted.Contains(lecture.Id)) continue;
                var indexPath = IndexPath(lecture.Id);
                if (sourceDeleted.Contains(lecture.Id))
                {
                    if (!File.Exists(indexPath))
                    {
                        var marker = Path.Combine(Deleted, $"{lecture.Id:D}-{Guid.NewGuid():D}.json");
                        await AtomicFile.WriteJsonAsync(marker, lecture, CancellationToken.None).ConfigureAwait(false);
                        deleted.Add(lecture.Id);
                    }
                    continue;
                }

                await AtomicFile.WriteJsonAsync(indexPath, lecture, CancellationToken.None).ConfigureAwait(false);
            }

            return summary;
        }
        finally { WriteGate.Release(); }
    }

    public async Task<SavedLecture> SaveAsync(SavedLecture lecture, CancellationToken cancellationToken = default)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(Deleted) && Directory.EnumerateFiles(Deleted, "*.json").Any(path =>
                    Path.GetFileName(path).StartsWith($"{lecture.Id:D}-", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("This session has been deleted.");

            var previous = File.Exists(IndexPath(lecture.Id))
                ? await ReadAsync(IndexPath(lecture.Id), cancellationToken).ConfigureAwait(false) : null;
            var folder = GetSessionFolder(lecture);
            var oldFolder = previous?.SessionFolderPath;
            var audio = lecture.AudioPath;
            if (oldFolder is not null && audio is not null && IsInside(oldFolder, audio))
                audio = Path.Combine(folder, Path.GetRelativePath(oldFolder, audio));
            else if (audio is null || !Path.IsPathFullyQualified(audio) || !File.Exists(audio))
                audio = FindAdjacentAudio(lecture.SessionFolderPath ?? folder, audio);

            var saved = lecture with { SessionFolderPath = folder, AudioPath = audio };
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var moved = oldFolder is not null && !string.Equals(oldFolder, folder, comparison) && Directory.Exists(oldFolder);
            if (moved)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
                Directory.Move(oldFolder!, folder);
            }
            else if (oldFolder is not null && string.Equals(oldFolder, folder, comparison)
                     && !string.Equals(oldFolder, folder, StringComparison.Ordinal))
            {
                saved = saved with
                {
                    SessionFolderPath = oldFolder,
                    AudioPath = audio is not null && IsInside(folder, audio)
                        ? Path.Combine(oldFolder, Path.GetRelativePath(folder, audio)) : audio
                };
            }

            try
            {
                if (saved.AudioPath is { } source && File.Exists(source) && !IsInside(saved.SessionFolderPath!, source))
                {
                    var extension = Path.GetExtension(source).ToLowerInvariant();
                    var name = string.Equals(Path.GetFileName(source), "recording.wav", StringComparison.OrdinalIgnoreCase)
                        ? "recording.wav" : "source-audio" + extension;
                    var target = Path.Combine(saved.SessionFolderPath!, name);
                    await AtomicFile.CopyAsync(source, target, cancellationToken).ConfigureAwait(false);
                    saved = saved with { AudioPath = target };
                }
                await WriteCopiesAsync(saved, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (moved)
                {
                    Directory.Move(folder, oldFolder!);
                    await WriteCopiesAsync(previous!, CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }

            return saved;
        }
        finally { WriteGate.Release(); }
    }

    public async Task<IReadOnlyList<SavedLecture>> ListAsync(CancellationToken cancellationToken = default)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(Sessions))
                return [];
            var sessions = new List<SavedLecture>();
            foreach (var file in Directory.EnumerateFiles(Sessions, "*.json"))
                sessions.Add(await ReadAsync(file, cancellationToken).ConfigureAwait(false));
            return sessions.OrderByDescending(x => x.UpdatedAt).ToArray();
        }
        finally { WriteGate.Release(); }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = IndexPath(id);
            if (!File.Exists(index))
                return false;
            Directory.CreateDirectory(Deleted);
            File.Move(index, Path.Combine(Deleted, $"{id:D}-{Guid.NewGuid():D}.json"));
            return true;
        }
        finally { WriteGate.Release(); }
    }

    public static async Task<SavedLecture> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var lecture = await JsonSerializer.DeserializeAsync<SavedLecture>(stream, ArchiveJson.Options, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("Expected a session record.");
        if (string.Equals(Path.GetFileName(path), "session.json", StringComparison.OrdinalIgnoreCase))
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            lecture = lecture with
            {
                SessionFolderPath = folder,
                AudioPath = FindAdjacentAudio(folder, lecture.AudioPath)
            };
        }
        return lecture;
    }

    private async Task WriteCopiesAsync(SavedLecture lecture, CancellationToken cancellationToken)
    {
        var folder = lecture.SessionFolderPath!;
        var intermediate = string.Join("\n\n---\n\n", lecture.IntermediateReports.OrderBy(x => x.CreatedAt)
            .Select(x => $"## {x.CreatedAt:yyyy-MM-dd HH:mm:ss zzz}\n\n{x.Markdown}"));
        (string Name, string Contents)[] files =
        [
            ("source.txt", lecture.SourceTranscript), ("translation.txt", lecture.TranslatedTranscript),
            ("final-transcript.txt", lecture.FinalTranscript), ("intermediate-report.md", intermediate),
            ("final-report.md", lecture.FinalReport?.Markdown ?? "")
        ];

        foreach (var (name, contents) in files)
            await AtomicFile.WriteAsync(Path.Combine(folder, name), Encoding.UTF8.GetBytes(contents), cancellationToken)
                .ConfigureAwait(false);
        await AtomicFile.WriteJsonAsync(Path.Combine(folder, "usage.json"), lecture.Usage ?? new UsageLedger(), cancellationToken)
            .ConfigureAwait(false);
        await AtomicFile.WriteJsonAsync(Path.Combine(folder, "session.json"), lecture, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteJsonAsync(IndexPath(lecture.Id), lecture, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsInside(string folder, string file)
    {
        if (!Path.IsPathFullyQualified(file))
            return false;
        var relative = Path.GetRelativePath(folder, file);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static string? FindAdjacentAudio(string folder, string? previous)
    {
        if (previous is not null)
        {
            var filename = previous.Replace('\\', '/').Split('/')[^1];
            if (filename.Length > 0 && filename is not "." and not ".." && filename.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                var candidate = Path.Combine(folder, filename);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        var recording = Path.Combine(folder, "recording.wav");
        return File.Exists(recording) ? recording : Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "source-audio.*").Order(StringComparer.Ordinal).FirstOrDefault() : null;
    }
}
