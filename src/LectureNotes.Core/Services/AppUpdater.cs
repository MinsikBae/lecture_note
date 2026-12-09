using System.Runtime.InteropServices;
using System.Text.Json;

namespace LectureNotes.Core.Services;

public sealed record ReleaseCheckResult(string CurrentVersion, string LatestTag, bool IsUpdateAvailable,
    string? DownloadUrl, string? AssetName, string? ReleaseUrl);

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

        return new(currentVersionText, latest, ParseVersion(latest) > ParseVersion(currentVersionText),
            downloadUrl, assetName, ReadString(root, "html_url"));
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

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
