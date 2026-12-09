using System.IO.Compression;
using System.Text.Json;

namespace LectureNotes.Core.Services;

public sealed record BackupSummary(int FileCount, long TotalBytes);

public static class WorkspaceBackupService
{
    private static readonly string[] ConfigFiles =
        ["aliases.json", "settings.json", "templates.json", "docx-template-maps.json"];

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static Task<BackupSummary> ExportZipAsync(string destinationZipPath, string archiveFolder,
        string localAppDataFolder, string appVersion, CancellationToken ct = default) =>
        ExportZipAsync(destinationZipPath, archiveFolder, localAppDataFolder, appVersion, [], ct);

    internal static async Task<BackupSummary> ExportZipAsync(string destinationZipPath, string archiveFolder,
        string localAppDataFolder, string appVersion, IReadOnlyCollection<Guid> deletedSessionIds, CancellationToken ct)
    {
        var destination = Path.GetFullPath(destinationZipPath);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var count = 0;
        long bytes = 0;
        try
        {
            await using (var output = File.Create(temporary))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                async Task AddAsync(string source, string name)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.Equals(source, destination, PathComparison) ||
                        string.Equals(source, temporary, PathComparison)) return;
                    await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await using var entry = zip.CreateEntry(name).Open();
                    await input.CopyToAsync(entry, ct).ConfigureAwait(false);
                    count++;
                    bytes += input.Length;
                }

                async Task AddTreeAsync(string folder, string prefix)
                {
                    if (!Directory.Exists(folder)) return;
                    var root = Path.GetFullPath(folder);
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = false
                    };
                    foreach (var path in Directory.EnumerateFiles(root, "*", options))
                    {
                        ct.ThrowIfCancellationRequested();
                        var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                        if (!ContainsCredentialName(relative))
                            await AddAsync(path, prefix + relative).ConfigureAwait(false);
                    }
                }

                await AddTreeAsync(archiveFolder, "archive/").ConfigureAwait(false);
                foreach (var name in ConfigFiles)
                {
                    var path = Path.GetFullPath(Path.Combine(localAppDataFolder, name));
                    if (name == "docx-template-maps.json" && !File.Exists(path))
                        path = Path.GetFullPath(Path.Combine(localAppDataFolder, "template-maps.json"));
                    if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                        await AddAsync(path, "config/" + name).ConfigureAwait(false);
                }
                await AddTreeAsync(Path.Combine(localAppDataFolder, "Templates"), "config/Templates/").ConfigureAwait(false);

                await using var manifest = zip.CreateEntry("backup-manifest.json").Open();
                var metadata = new Dictionary<string, object>
                {
                    ["appVersion"] = appVersion,
                    ["createdAt"] = DateTimeOffset.UtcNow,
                    ["fileCount"] = count
                };
                if (deletedSessionIds.Count > 0) metadata["deletedSessionIds"] = deletedSessionIds;
                await JsonSerializer.SerializeAsync(manifest, metadata, cancellationToken: ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return new(count, bytes);
        }
        finally { File.Delete(temporary); }
    }

    public static async Task<BackupSummary> RestoreZipAsync(string sourceZipPath, string archiveFolder,
        string localAppDataFolder, CancellationToken ct = default) =>
        (await RestoreFilesAsync(sourceZipPath, archiveFolder, localAppDataFolder, ct).ConfigureAwait(false)).Summary;

    internal static async Task<(BackupSummary Summary, IReadOnlyList<string> SessionFiles, HashSet<Guid> DeletedSessionIds)> RestoreFilesAsync(
        string sourceZipPath, string archiveFolder, string localAppDataFolder, CancellationToken ct, bool readDeletedSessions = false)
    {
        using var zip = ZipFile.OpenRead(sourceZipPath);
        var source = Path.GetFullPath(sourceZipPath);
        var archiveRoot = Path.GetFullPath(archiveFolder);
        var configRoot = Path.GetFullPath(localAppDataFolder);
        var entries = new List<(ZipArchiveEntry Entry, string Path)>();
        var sessionFiles = new List<string>();
        var destinations = new HashSet<string>(StringComparer.FromComparison(PathComparison));

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var parts = name.TrimEnd('/').Split('/');
            if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                                 part.Any(character => character < 32 || "<>:\"|?*".Contains(character)) ||
                                 IsReservedDevice(part)))
                throw new InvalidDataException($"Invalid ZIP entry path: {entry.FullName}");

            if (parts.Length < 2) continue;
            var relative = string.Join("/", parts.Skip(1));
            var root = parts[0] switch
            {
                "archive" => archiveRoot,
                "config" => configRoot,
                _ => null
            };
            if (root is null) continue;

            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            var destination = Path.GetFullPath(Path.Combine(root, relative));
            if (destination.Length <= prefix.Length || !destination.StartsWith(prefix, PathComparison))
                throw new InvalidDataException($"ZIP entry escapes its destination: {entry.FullName}");

            if (name.EndsWith('/') || ContainsCredentialName(relative)) continue;
            if (parts[0] == "config" && !(parts.Length == 2 && ConfigFiles.Contains(relative, StringComparer.Ordinal)
                || parts.Length > 2 && parts[1] == "Templates")) continue;

            if (string.Equals(destination, source, PathComparison) || !destinations.Add(destination))
                throw new InvalidDataException($"Conflicting ZIP entry: {entry.FullName}");
            RejectReparsePoints(destination, root);
            entries.Add((entry, destination));
            if (parts[0] == "archive" && parts.Length == 4 && parts[1].Length == 4 &&
                parts[1].All(char.IsAsciiDigit) && parts[3] == "session.json")
                sessionFiles.Add(destination);
        }

        if (entries.Count == 0) throw new InvalidDataException("The ZIP has no workspace files.");
        foreach (var (_, path) in entries)
        {
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if (destinations.Contains(parent))
                    throw new InvalidDataException($"Conflicting ZIP entry: {path}");
        }

        HashSet<Guid> deletedSessions = readDeletedSessions
            ? await ReadDeletedSessionsAsync(zip, ct).ConfigureAwait(false) : [];

        // Stage the complete payload before replacing any existing file.
        var staged = new List<(string Temporary, string Destination)>();
        long bytes = 0;
        try
        {
            foreach (var (entry, path) in entries)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
                staged.Add((temporary, path));
                await using var input = entry.Open();
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                bytes += output.Length;
            }

            ct.ThrowIfCancellationRequested();
            foreach (var (temporary, path) in staged)
                File.Move(temporary, path, overwrite: true);
            return (new(entries.Count, bytes), sessionFiles, deletedSessions);
        }
        finally
        {
            foreach (var (temporary, _) in staged) File.Delete(temporary);
        }
    }

    private static async Task<HashSet<Guid>> ReadDeletedSessionsAsync(ZipArchive zip, CancellationToken ct)
    {
        if (zip.GetEntry("backup-manifest.json") is not { } metadata) return [];
        await using var stream = metadata.Open();
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("deletedSessionIds", out var deleted))
            return [];
        return deleted.Deserialize<HashSet<Guid>>() ?? [];
    }

    private static void RejectReparsePoints(string path, string root)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"ZIP destination uses a symbolic link or junction: {part}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (string.Equals(part, root, PathComparison)) return;
        }
    }

    private static bool IsReservedDevice(string part)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]);
    }

    private static bool ContainsCredentialName(string path) => path.Split('/').Any(part =>
    {
        var name = part.TrimEnd(' ', '.');
        return name.EndsWith(".key", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("openai.key", StringComparison.OrdinalIgnoreCase);
    });
}
