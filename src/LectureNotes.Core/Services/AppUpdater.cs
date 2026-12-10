using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LectureNotes.Core.Services;

public sealed record ReleaseCheckResult(string CurrentVersion, string LatestTag, bool IsUpdateAvailable,
    string? DownloadUrl, string? AssetName, string? ReleaseUrl, string? ReleaseSummary = null);

public static class AppUpdater
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/MinsikBae/lecture_note/releases/latest";

    public static Version ParseVersion(string? raw)
    {
        var number = StripVersionPrefix(raw?.Trim() ?? "").Split(['+', '-'], 2)[0];
        if (!Version.TryParse(number, out var version)) return new Version(0, 0, 0);
        return version.Build < 0 ? new Version(version.Major, version.Minor, 0) : version;
    }

    public static string FormatTag(string? raw)
    {
        var tag = StripVersionPrefix((raw ?? "").Split('+', 2)[0].Trim());
        return tag.Length == 0 ? "v1.1.0" : "v" + tag;
    }

    private static string StripVersionPrefix(string value) =>
        value.StartsWith('v') || value.StartsWith('V') ? value[1..] : value;

    public static bool IsTrustedDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IdnHost is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";

    public static ReleaseCheckResult ParseReleaseJson(string json, string currentVersionText, Architecture architecture)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var latest = ReadString(root, "tag_name") ?? throw new InvalidDataException("Release tag missing.");
        var suffix = architecture switch
        {
            Architecture.Arm64 => "win-arm64.exe",
            Architecture.X64 => "win-x64.exe",
            _ => null
        };

        string? assetName = null;
        string? downloadUrl = null;
        if (suffix is not null && root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = ReadString(asset, "name");
                if (name?.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) != true) continue;
                assetName ??= name;
                var url = ReadString(asset, "browser_download_url");
                if (!IsTrustedDownloadUrl(url)) continue;
                (assetName, downloadUrl) = (name, url);
                break;
            }
        }

        var summary = ExtractOneLineSummary(ReadString(root, "body"), ReadString(root, "name"), latest);
        return new(currentVersionText, latest, ParseVersion(latest) > ParseVersion(currentVersionText),
            downloadUrl, assetName, ReadString(root, "html_url"), summary);
    }

    public static string? ExtractOneLineSummary(string? body, string? name = null, string? latestTag = null)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            foreach (var rawLine in body.ReplaceLineEndings("\n").Split('\n'))
            {
                if (CleanSummaryLine(rawLine) is { } line)
                    return TruncateSummary(line, 120);
            }
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            var title = CleanReleaseTitle(name, latestTag);
            if (!string.IsNullOrWhiteSpace(title))
                return TruncateSummary(title, 120);
        }

        return null;
    }

    private static string? CleanSummaryLine(string rawLine)
    {
        var line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith("<!--", StringComparison.Ordinal) ||
            line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("***", StringComparison.Ordinal))
            return null;

        if (line.StartsWith('#'))
        {
            var heading = line.TrimStart('#', ' ', '\t').Trim();
            if (heading.Length == 0 || heading.Equals("What's Changed", StringComparison.OrdinalIgnoreCase) ||
                heading.Equals("Release Notes", StringComparison.OrdinalIgnoreCase) ||
                heading.Equals("Changelog", StringComparison.OrdinalIgnoreCase) ||
                heading.Equals("업데이트 내역", StringComparison.OrdinalIgnoreCase) ||
                heading.Equals("변경 사항", StringComparison.OrdinalIgnoreCase))
                return null;
            line = heading;
        }

        if (line.Contains("Full Changelog", StringComparison.OrdinalIgnoreCase))
            return null;

        line = line.TrimStart('-', '*', '+', '•', '>', ' ', '\t');
        line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");
        line = Regex.Replace(line, @"\s+by\s+@\S+\s+in\s+https?://\S+$", "", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"\s+in\s+https?://\S+$", "", RegexOptions.IgnoreCase);
        line = line.Replace("**", "").Replace("`", "").Trim();
        if (line.Length == 0 || line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        return line;
    }

    private static string? CleanReleaseTitle(string name, string? latestTag)
    {
        var trimmed = name.Trim();
        var bareTag = StripVersionPrefix(latestTag?.Trim() ?? "");
        if (trimmed.Equals(latestTag, StringComparison.OrdinalIgnoreCase) ||
            (bareTag.Length > 0 && trimmed.Equals(bareTag, StringComparison.OrdinalIgnoreCase)))
            return null;

        if (!string.IsNullOrWhiteSpace(latestTag) &&
            trimmed.StartsWith(latestTag, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[latestTag.Length..].TrimStart(':', '-', '—', '–', ' ', '\t');
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string TruncateSummary(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        var cut = maxLength - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut].TrimEnd() + "…";
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    public static bool ShouldPromptOnStartup(ReleaseCheckResult release, string? skippedVersion)
    {
        if (!release.IsUpdateAvailable || release.DownloadUrl is null)
            return false;
        if (string.IsNullOrWhiteSpace(skippedVersion))
            return true;

        var latest = ParseVersion(release.LatestTag);
        var skipped = ParseVersion(skippedVersion);
        if (latest > new Version(0, 0, 0) && skipped > new Version(0, 0, 0))
            return latest > skipped;

        return !string.Equals(FormatTag(release.LatestTag), FormatTag(skippedVersion), StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<ReleaseCheckResult> CheckLatestAsync(HttpClient http, string currentVersionText,
        Architecture architecture, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
        request.Headers.UserAgent.ParseAdd("LectureNotes-Windows");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ParseReleaseJson(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
            currentVersionText, architecture);
    }
}
