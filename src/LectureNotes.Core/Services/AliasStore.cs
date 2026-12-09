using System.Text.Json;
using System.Text.RegularExpressions;

namespace LectureNotes.Core.Services;

public sealed class AliasStore(string? path = null)
{
    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lecture Notes", "aliases.json");
    private readonly SemaphoreSlim _gate = new(1);

    public IReadOnlyList<AliasEntry> Entries => Array.AsReadOnly(_entries);
    private volatile AliasEntry[] _entries = [];

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _entries = File.Exists(_path)
                ? Parse(await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false))
                : [];
        }
        finally { _gate.Release(); }
    }

    public Task UpsertAsync(AliasEntry entry, CancellationToken cancellationToken = default) =>
        ChangeAsync(entries => entries.Any(x => x.Id == entry.Id)
            ? entries.Select(x => x.Id == entry.Id ? entry : x).ToArray()
            : [.. entries, entry], cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        ChangeAsync(entries => entries.Where(x => x.Id != id).ToArray(), cancellationToken);

    public Task ImportJsonAsync(string json, CancellationToken cancellationToken = default) =>
        ChangeAsync(_ => Parse(json), cancellationToken);

    public string ExportJson() => JsonSerializer.Serialize(_entries, ArchiveJson.Options);

    public string ApplyReplacements(string text) => Replace(text, _entries);

    internal static string Replace(string text, IEnumerable<AliasEntry> entries)
    {
        var aliases = ActiveEntries(entries);
        if (aliases.Length == 0)
            return text;

        var map = aliases.ToDictionary(x => x.Before, x => x.After, StringComparer.OrdinalIgnoreCase);
        return Regex.Replace(text,
            string.Join("|", aliases.Select(x => BuildAliasPattern(x.Before))),
            // Regex can match Unicode case variants that OrdinalIgnoreCase does not equate.
            match => map.TryGetValue(match.Value, out var replacement) ? replacement : match.Value,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string BuildAliasPattern(string key)
    {
        // Disable case folding inside the guards so the character class stays ASCII-only.
        var prefix = IsAsciiWord(key[0]) ? "(?<!(?-i:[A-Za-z0-9_]))" : "";
        var suffix = IsAsciiWord(key[^1]) ? "(?!(?-i:[A-Za-z0-9_]))" : "";
        return prefix + Regex.Escape(key) + suffix;
    }

    private static bool IsAsciiWord(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';

    public string BuildPromptHints()
    {
        var entries = ActiveEntries();
        return entries.Length == 0 ? "" :
            "[사용자가 승인한 표기 교정]\n아래 치환 규칙은 표기 교정에만 사용하세요. 새로운 사실의 근거로 사용하지 마세요.\n" +
            JsonSerializer.Serialize(entries.Select(x => new { x.Before, x.After }), ArchiveJson.Options);
    }

    private AliasEntry[] ActiveEntries() => ActiveEntries(_entries);

    private static AliasEntry[] ActiveEntries(IEnumerable<AliasEntry> entries) =>
        entries.Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.Before))
            .OrderByDescending(x => x.Before.Length)
            .DistinctBy(x => x.Before, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private async Task ChangeAsync(Func<AliasEntry[], AliasEntry[]> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = change(_entries);
            Validate(updated);
            await AtomicFile.WriteJsonAsync(_path, updated, cancellationToken).ConfigureAwait(false);
            _entries = updated;
        }
        finally { _gate.Release(); }
    }

    private static AliasEntry[] Parse(string json)
    {
        var entries = JsonSerializer.Deserialize<AliasEntry[]>(json, ArchiveJson.Options)
            ?? throw new JsonException("Expected an alias array.");
        Validate(entries);
        return entries;
    }

    private static void Validate(AliasEntry[] entries)
    {
        if (entries.Any(x => x is null || x.Id == Guid.Empty || x.Before is null || x.After is null) ||
            entries.Select(x => x.Id).Distinct().Count() != entries.Length)
            throw new JsonException("Alias entries must have unique IDs and text values.");
    }
}
