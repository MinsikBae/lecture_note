using System.Text.Json;
using LectureNotes.Core.Services;

namespace LectureNotes.Core.Export;

public enum DocxTemplateCategory { Meeting, Partnering, Seminar }

public static class DocxTemplateCategories
{
    public static DocxTemplateCategory FromReportStyle(ReportStyle? style) => style switch
    {
        ReportStyle.Partnering => DocxTemplateCategory.Partnering,
        ReportStyle.SeminarBrief or ReportStyle.SeminarFull => DocxTemplateCategory.Seminar,
        _ => DocxTemplateCategory.Meeting
    };
}

public sealed record DocxTemplateItem(string Id, string Name, DocxTemplateCategory Category,
    string? StoredPath, bool IsBuiltIn, DateTimeOffset AddedAt);

public sealed class DocxTemplateLibraryStore
{
    private const string BuiltInId = "default";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string _root;
    private readonly string _metadataPath;

    private sealed record TemplateEntry(Guid Id, string Name, DateTimeOffset AddedAt);
    private sealed record CategoryState(string DefaultTemplateId, List<TemplateEntry> Templates);

    public DocxTemplateLibraryStore(string? rootFolder = null)
    {
        _root = Path.GetFullPath(rootFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lecture Notes"));
        _metadataPath = Path.Combine(_root, "templates.json");
    }

    public IReadOnlyList<DocxTemplateItem> List(DocxTemplateCategory category) =>
        Items(category, Load().GetValueOrDefault(category));

    public DocxTemplateItem GetDefault(DocxTemplateCategory category)
    {
        var state = Load().GetValueOrDefault(category);
        var items = Items(category, state);
        return items.FirstOrDefault(item => item.Id == state?.DefaultTemplateId) ?? items[0];
    }

    public string GetDefaultId(DocxTemplateCategory category) => GetDefault(category).Id;
    public bool HasCustomTemplates(DocxTemplateCategory category) => List(category).Count > 1;

    public async Task<DocxTemplateItem> AddAsync(DocxTemplateCategory category, string sourceFilePath,
        string? displayName = null, CancellationToken ct = default)
    {
        if (!IsDocxPath(sourceFilePath))
            throw new ArgumentException("DOCX 파일을 선택하세요.", nameof(sourceFilePath));

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AddCoreAsync(Load(), category, sourceFilePath, displayName, false, ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    public void SetDefault(DocxTemplateCategory category, string templateId)
    {
        Gate.Wait();
        try
        {
            var library = Load();
            var state = GetState(library, category);
            if (!Items(category, state).Any(item => item.Id == templateId))
                throw new ArgumentException("선택한 템플릿을 찾을 수 없습니다.", nameof(templateId));
            library[category] = state with { DefaultTemplateId = templateId };
            Save(library);
        }
        finally { Gate.Release(); }
    }

    public void Remove(DocxTemplateCategory category, string templateId)
    {
        if (templateId == BuiltInId)
            throw new InvalidOperationException("기본 템플릿은 삭제할 수 없습니다.");

        Gate.Wait();
        try
        {
            var library = Load();
            var state = GetState(library, category);
            var entry = state.Templates.Find(item => item.Id.ToString() == templateId)
                ?? throw new ArgumentException("선택한 템플릿을 찾을 수 없습니다.", nameof(templateId));
            library[category] = new CategoryState(state.DefaultTemplateId == templateId ? BuiltInId : state.DefaultTemplateId,
                state.Templates.Where(item => item.Id != entry.Id).ToList());
            Save(library);
            try { File.Delete(StoredPath(category, entry.Id)); }
            catch (Exception)
            {
                library[category] = state;
                Save(library);
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    public async Task MigrateLegacyPathAsync(DocxTemplateCategory category, string? legacyPath)
    {
        if (string.IsNullOrWhiteSpace(legacyPath) || !IsDocxPath(legacyPath) || !File.Exists(legacyPath))
            return;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var library = Load();
            if (GetState(library, category).Templates.Count == 0)
                await AddCoreAsync(library, category, legacyPath, null, true, CancellationToken.None).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private async Task<DocxTemplateItem> AddCoreAsync(Dictionary<DocxTemplateCategory, CategoryState> library,
        DocxTemplateCategory category, string source, string? displayName, bool makeDefault, CancellationToken ct)
    {
        var state = GetState(library, category);
        var entry = new TemplateEntry(Guid.NewGuid(), string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(source) : displayName.Trim(), DateTimeOffset.UtcNow);
        var item = ToItem(category, entry);
        state.Templates.Add(entry);
        library[category] = makeDefault ? state with { DefaultTemplateId = item.Id } : state;

        await AtomicFile.CopyAsync(source, item.StoredPath!, ct).ConfigureAwait(false);
        try { await AtomicFile.WriteJsonAsync(_metadataPath, library, ct).ConfigureAwait(false); }
        catch (Exception)
        {
            File.Delete(item.StoredPath!);
            throw;
        }
        return item;
    }

    private static bool IsDocxPath(string path) =>
        string.Equals(Path.GetExtension(path), ".docx", StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<DocxTemplateItem> Items(DocxTemplateCategory category, CategoryState? state) =>
        [new(BuiltInId, "기본 템플릿", category, null, true, DateTimeOffset.UnixEpoch),
            .. (state?.Templates.Select(entry => ToItem(category, entry)) ?? [])];

    private DocxTemplateItem ToItem(DocxTemplateCategory category, TemplateEntry entry) =>
        new(entry.Id.ToString(), entry.Name, category, StoredPath(category, entry.Id), false, entry.AddedAt);

    private string StoredPath(DocxTemplateCategory category, Guid id) =>
        Path.Combine(_root, "Templates", category.ToString(), $"{id}.docx");

    private static CategoryState GetState(Dictionary<DocxTemplateCategory, CategoryState> library,
        DocxTemplateCategory category) => library.GetValueOrDefault(category) ?? new(BuiltInId, []);

    private Dictionary<DocxTemplateCategory, CategoryState> Load()
    {
        try
        {
            using var stream = new FileStream(_metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<DocxTemplateCategory, CategoryState>>(stream, ArchiveJson.Options) ?? new();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    private void Save(Dictionary<DocxTemplateCategory, CategoryState> library) =>
        AtomicFile.WriteJsonAsync(_metadataPath, library, CancellationToken.None).GetAwaiter().GetResult();
}
