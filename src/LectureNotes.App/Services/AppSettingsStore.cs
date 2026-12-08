using System.Text.Json;
using LectureNotes.Core;

namespace LectureNotes.App.Services;

public sealed record DesktopSettings
{
    public AppSettings Core { get; init; } = new();
    public SupportedLanguage TargetLanguage { get; init; } = SupportedLanguage.Korean;
    public string? MeetingTemplate { get; init; }
    public string? PartneringTemplate { get; init; }
    public string? SeminarTemplate { get; init; }
}

public sealed class AppSettingsStore
{
    internal static string LocalFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lecture Notes");
    private static readonly string SettingsPath = Path.Combine(LocalFolder, "settings.json");
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public DesktopSettings Load() => File.Exists(SettingsPath)
        ? JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllBytes(SettingsPath), Options) ?? new()
        : new();

    public void Save(DesktopSettings settings) =>
        Write(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, Options));

    internal static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(LocalFolder);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
