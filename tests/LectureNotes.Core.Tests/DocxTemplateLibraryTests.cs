using DocumentFormat.OpenXml.Packaging;
using LectureNotes.Core.Export;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LectureNotes.Core.Tests;

public sealed class DocxTemplateLibraryTests
{
    private const DocxTemplateCategory Meeting = DocxTemplateCategory.Meeting;

    [Theory]
    [InlineData(DocxTemplateCategory.Meeting)]
    [InlineData(DocxTemplateCategory.Partnering)]
    [InlineData(DocxTemplateCategory.Seminar)]
    public void BuiltInIsFirstAndInitiallyDefault(DocxTemplateCategory category)
    {
        using var temp = new TemporaryDirectory();
        var library = new DocxTemplateLibraryStore(temp.Path);

        var item = Assert.Single(library.List(category));
        Assert.Equal("default", item.Id);
        Assert.Equal("기본 템플릿", item.Name);
        Assert.Equal(category, item.Category);
        Assert.True(item.IsBuiltIn);
        Assert.Null(item.StoredPath);
        Assert.Equal(item, library.GetDefault(category));
        Assert.False(library.HasCustomTemplates(category));
    }

    [Fact]
    public async Task AddingCustomTemplateCopiesFileAndKeepsBuiltInDefault()
    {
        using var temp = new TemporaryDirectory();
        var source = CreateTemplate(temp);
        var expectedBytes = await File.ReadAllBytesAsync(source);
        var library = new DocxTemplateLibraryStore(temp.Path);

        var custom = await library.AddAsync(Meeting, source);
        File.Delete(source);

        Assert.True(Guid.TryParse(custom.Id, out _));
        Assert.False(custom.IsBuiltIn);
        Assert.Equal("회사양식", custom.Name);
        Assert.Equal(Path.Combine(temp.Path, "Templates", "Meeting", custom.Id + ".docx"), custom.StoredPath);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(custom.StoredPath!));
        Assert.Equal(new[] { "default", custom.Id }, library.List(Meeting).Select(item => item.Id));
        Assert.Equal("default", library.GetDefaultId(Meeting));
        Assert.True(library.HasCustomTemplates(Meeting));
        Assert.False(library.HasCustomTemplates(DocxTemplateCategory.Partnering));
    }

    [Fact]
    public async Task SwitchesDefaultInBothDirectionsAcrossReloads()
    {
        using var temp = new TemporaryDirectory();
        var library = new DocxTemplateLibraryStore(temp.Path);
        var custom = await library.AddAsync(Meeting, CreateTemplate(temp));

        library.SetDefault(Meeting, custom.Id);
        var reopened = new DocxTemplateLibraryStore(temp.Path);
        Assert.Equal(custom, reopened.GetDefault(Meeting));
        Assert.Equal("default", reopened.GetDefaultId(DocxTemplateCategory.Seminar));
        Assert.Equal("default", reopened.List(Meeting)[0].Id);

        reopened.SetDefault(Meeting, "default");
        Assert.Equal("default", new DocxTemplateLibraryStore(temp.Path).GetDefaultId(Meeting));
    }

    [Fact]
    public async Task RemovingCurrentDefaultRestoresBuiltInAndDeletesCopy()
    {
        using var temp = new TemporaryDirectory();
        var library = new DocxTemplateLibraryStore(temp.Path);
        var source = CreateTemplate(temp);
        var custom = await library.AddAsync(Meeting, source);
        library.SetDefault(Meeting, custom.Id);

        library.Remove(Meeting, custom.Id);

        var reopened = new DocxTemplateLibraryStore(temp.Path);
        Assert.Equal("default", reopened.GetDefaultId(Meeting));
        Assert.False(reopened.HasCustomTemplates(Meeting));
        Assert.False(File.Exists(custom.StoredPath));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void CannotRemoveBuiltIn()
    {
        using var temp = new TemporaryDirectory();
        var library = new DocxTemplateLibraryStore(temp.Path);

        Assert.Throws<InvalidOperationException>(() => library.Remove(Meeting, "default"));
        Assert.True(Assert.Single(library.List(Meeting)).IsBuiltIn);
    }

    [Fact]
    public async Task ConcurrentMigrationImportsOnceAndPreservesSubsequentDefaultChoice()
    {
        using var temp = new TemporaryDirectory();
        var library = new DocxTemplateLibraryStore(temp.Path);
        var source = CreateTemplate(temp);

        await library.MigrateLegacyPathAsync(Meeting, temp.FilePath("missing.docx"));
        Assert.False(library.HasCustomTemplates(Meeting));
        await Task.WhenAll(library.MigrateLegacyPathAsync(Meeting, source),
            new DocxTemplateLibraryStore(temp.Path).MigrateLegacyPathAsync(Meeting, source));

        var imported = Assert.Single(library.List(Meeting), item => !item.IsBuiltIn);
        Assert.Equal(imported, library.GetDefault(Meeting));
        library.SetDefault(Meeting, "default");

        await library.MigrateLegacyPathAsync(Meeting, source);
        Assert.Equal("default", library.GetDefaultId(Meeting));
        Assert.Equal(2, library.List(Meeting).Count);
    }

    [Theory]
    [InlineData(null, DocxTemplateCategory.Meeting)]
    [InlineData(ReportStyle.Meeting, DocxTemplateCategory.Meeting)]
    [InlineData(ReportStyle.Partnering, DocxTemplateCategory.Partnering)]
    [InlineData(ReportStyle.SeminarBrief, DocxTemplateCategory.Seminar)]
    [InlineData(ReportStyle.SeminarFull, DocxTemplateCategory.Seminar)]
    public void MapsReportStyleToTemplateCategory(ReportStyle? style, DocxTemplateCategory category) =>
        Assert.Equal(category, DocxTemplateCategories.FromReportStyle(style));

    private static string CreateTemplate(TemporaryDirectory temp)
    {
        var path = temp.FilePath("회사양식.docx");
        using var document = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        document.AddMainDocumentPart().Document = new W.Document(new W.Body(new W.Paragraph()));
        return path;
    }
}
