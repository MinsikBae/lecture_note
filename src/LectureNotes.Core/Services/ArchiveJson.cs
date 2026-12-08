using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace LectureNotes.Core.Services;

internal static class ArchiveJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new ReportStyleConverter() }
    };

    private sealed class ReportStyleConverter : JsonConverter<ReportStyle>
    {
        public override ReportStyle Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() switch
            {
                "meeting" => ReportStyle.Meeting,
                "partnering" => ReportStyle.Partnering,
                "seminar-brief" => ReportStyle.SeminarBrief,
                "seminar" => ReportStyle.SeminarFull,
                _ => throw new JsonException("Unknown report style.")
            };

        public override void Write(Utf8JsonWriter writer, ReportStyle value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value switch
            {
                ReportStyle.Meeting => "meeting",
                ReportStyle.Partnering => "partnering",
                ReportStyle.SeminarBrief => "seminar-brief",
                ReportStyle.SeminarFull => "seminar",
                _ => throw new JsonException("Unknown report style.")
            });
    }
}

internal static class AtomicFile
{
    public static Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken) =>
        WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, ArchiveJson.Options), cancellationToken);

    public static Task WriteAsync(string path, byte[] contents, CancellationToken cancellationToken) =>
        WithStagingAsync(path, staging => File.WriteAllBytesAsync(staging, contents, cancellationToken), cancellationToken);

    public static Task CopyAsync(string source, string destination, CancellationToken cancellationToken) =>
        WithStagingAsync(destination, async staging =>
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private static async Task WithStagingAsync(string path, Func<string, Task> write, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await write(staging).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
