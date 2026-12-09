using System.Text.Json;
using LectureNotes.Core.Services;

namespace LectureNotes.Core.Tests;

public sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("lecture-notes-test-").FullName;
    public string FilePath(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public sealed class AliasStoreTests
{
    [Fact]
    public async Task StartsEmptyAndPersistsEditsAndDeletions()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.FilePath("aliases.json");
        var store = new AliasStore(path);
        await store.LoadAsync();
        Assert.Empty(store.Entries);
        Assert.Empty(store.BuildPromptHints());
        var entry = new AliasEntry { Before = "검쯩", After = "검증" };
        await store.UpsertAsync(entry);
        await store.UpsertAsync(entry with { After = "확인" });

        var reloaded = new AliasStore(path);
        await reloaded.LoadAsync();
        Assert.Equal("확인", reloaded.ApplyReplacements("검쯩"));
        Assert.Contains("검쯩", reloaded.BuildPromptHints());
        await reloaded.DeleteAsync(entry.Id);
        await store.LoadAsync();
        Assert.Empty(store.Entries);
    }

    [Fact]
    public async Task LongestMatchWinsAndReplacementsAreLiteralAndNonRecursive()
    {
        using var temp = new TemporaryDirectory();
        var store = new AliasStore(temp.FilePath("aliases.json"));
        await store.UpsertAsync(new AliasEntry { Before = "A", After = "B" });
        await store.UpsertAsync(new AliasEntry { Before = "A+B", After = "A" });
        await store.UpsertAsync(new AliasEntry { Before = "B", After = "$1" });
        await store.UpsertAsync(new AliasEntry { Before = "무시", After = "오류", Enabled = false });
        await store.UpsertAsync(new AliasEntry { Before = " " });
        Assert.Equal("A B $1 B 무시", store.ApplyReplacements("A+B A B a 무시"));
        Assert.DoesNotContain("무시", store.BuildPromptHints());

        var imported = new AliasStore(temp.FilePath("imported.json"));
        await imported.ImportJsonAsync(store.ExportJson());
        Assert.Equal(store.Entries.ToArray(), imported.Entries.ToArray());
        await Assert.ThrowsAsync<JsonException>(() => imported.ImportJsonAsync("[null]"));
        Assert.Equal(store.ExportJson(), imported.ExportJson());
    }

    [Fact]
    public async Task MatchesAliasesAndDeduplicatesPromptHintsIgnoringCase()
    {
        using var temp = new TemporaryDirectory();
        var store = new AliasStore(temp.FilePath("aliases.json"));
        await store.UpsertAsync(new AliasEntry { Before = "gewas", After = "GWAS" });
        await store.UpsertAsync(new AliasEntry { Before = "GEWAS", After = "duplicate" });

        Assert.Equal("GWAS GWAS GWAS", store.ApplyReplacements("gewas GEWAS GeWaS"));
        Assert.DoesNotContain("duplicate", store.BuildPromptHints());
    }

    [Fact]
    public async Task PreservesAsciiWordsAndMatchesAliasesNextToKoreanParticles()
    {
        using var temp = new TemporaryDirectory();
        var store = new AliasStore(temp.FilePath("aliases.json"));
        await store.UpsertAsync(new AliasEntry { Before = "MR", After = "Mendelian Randomization" });
        await store.UpsertAsync(new AliasEntry { Before = "코절리티", After = "causality" });

        Assert.Equal(
            "Mendelian Randomization (Mendelian Randomization) Mendelian Randomization을 Mendelian Randomization. MRI SMART NMR MR2 _MR causality가",
            store.ApplyReplacements("MR (MR) MR을 MR. MRI SMART NMR MR2 _MR 코절리티가"));
    }

    [Fact]
    public async Task MatchesLongerPhrasesBeforeShorterAliases()
    {
        using var temp = new TemporaryDirectory();
        var store = new AliasStore(temp.FilePath("aliases.json"));
        await store.UpsertAsync(new AliasEntry { Before = "causal", After = "short" });
        await store.UpsertAsync(new AliasEntry { Before = "causal effect", After = "long" });

        Assert.Equal("long short", store.ApplyReplacements("causal effect causal"));
    }

    [Fact]
    public async Task KeepsBoundaryChecksAsciiOnlyAndHandlesUnicodeCaseVariants()
    {
        using var temp = new TemporaryDirectory();
        var store = new AliasStore(temp.FilePath("aliases.json"));
        await store.UpsertAsync(new AliasEntry { Before = "K", After = "potassium" });
        await store.UpsertAsync(new AliasEntry { Before = "MR", After = "replacement" });

        Assert.Equal("potassium K KreplacementK", store.ApplyReplacements("k K KMRK"));
    }
}

public sealed class LectureArchiveStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrefersConfiguredExportFolderAndCreatesItIfNeeded(bool folderExists)
    {
        using var temp = new TemporaryDirectory();
        var export = temp.FilePath("export");
        if (folderExists) Directory.CreateDirectory(export);
        var settings = new AppSettings { ExportFolder = export, LastExportFolder = temp.Path };

        Assert.Equal(export, LectureArchiveStore.ResolveExportDirectory(settings));
        Assert.True(Directory.Exists(export));
    }

    [Fact]
    public void UsesLastExportFolderWhenNoFixedFolderIsSet()
    {
        using var temp = new TemporaryDirectory();
        var settings = new AppSettings { LastExportFolder = temp.Path };

        Assert.Equal(temp.Path, LectureArchiveStore.ResolveExportDirectory(settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UsesDefaultExportFallbackWhenLastExportFolderIsUnsetOrMissing(bool setMissingFolder)
    {
        using var temp = new TemporaryDirectory();
        var settings = new AppSettings { LastExportFolder = setMissingFolder ? temp.FilePath("missing") : null };

        Assert.Equal(LectureArchiveStore.DefaultExportFallbackFolder, LectureArchiveStore.ResolveExportDirectory(settings));
    }

    [Fact]
    public async Task WritesUtf8MacSchemaAndSoftDeletesOnlyIndex()
    {
        using var temp = new TemporaryDirectory();
        var index = temp.FilePath("index");
        var documents = temp.FilePath("Lecture Notes");
        var store = new LectureArchiveStore(index, documents);
        var session = new SavedLecture
        {
            Title = "2026-05-02_자료: 검토?", CreatedAt = new DateTimeOffset(2026, 5, 2, 12, 30, 0, TimeSpan.Zero),
            SourceTranscript = "원문 내용", DurationSeconds = 150,
            IntermediateReports = [new() { Markdown = "중간 정리", SourceCharacterCount = 6 }],
            FinalReport = new() { Markdown = "# 최종 보고서", Style = ReportStyle.SeminarFull, BodyTemplateId = "default" }
        };

        var stored = await store.SaveAsync(session);
        var folder = Assert.IsType<string>(stored.SessionFolderPath);
        Assert.StartsWith(documents, folder);
        Assert.Contains("자료_ 검토_", folder);
        var json = await File.ReadAllTextAsync(Path.Combine(folder, "session.json"));
        Assert.Contains("원문 내용", json);
        using var parsed = JsonDocument.Parse(json);
        var report = parsed.RootElement.GetProperty("finalReport");
        Assert.Equal("seminar", report.GetProperty("style").GetString());
        Assert.Equal("default", report.GetProperty("bodyTemplateID").GetString());
        Assert.Equal("원문 내용", await File.ReadAllTextAsync(Path.Combine(folder, "source.txt")));
        Assert.Contains("중간 정리", await File.ReadAllTextAsync(Path.Combine(folder, "intermediate-report.md")));
        Assert.Equal(session.Id, Assert.Single(await store.ListAsync()).Id);
        Assert.True(await store.DeleteAsync(session.Id));
        Assert.False(await store.DeleteAsync(session.Id));
        Assert.Empty(await store.ListAsync());
        Assert.Single(Directory.GetFiles(Path.Combine(index, "Deleted Sessions"), "*.json"));
        Assert.True(File.Exists(Path.Combine(folder, "session.json")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new LectureArchiveStore(index, documents).SaveAsync(session));
    }

    [Fact]
    public async Task RenameMovesAudioAndUpdatesPaths()
    {
        using var temp = new TemporaryDirectory();
        var store = new LectureArchiveStore(temp.FilePath("index"), temp.FilePath("documents"));
        var original = await store.SaveAsync(new SavedLecture { Title = "초안" });
        var wav = Path.Combine(original.SessionFolderPath!, "recording.wav");
        await File.WriteAllBytesAsync(wav, [1, 2]);
        var renamed = await store.SaveAsync(original with { Title = "확정", AudioPath = wav });
        Assert.False(Directory.Exists(original.SessionFolderPath));
        Assert.Equal(Path.Combine(renamed.SessionFolderPath!, "recording.wav"), renamed.AudioPath);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(renamed.AudioPath!));
        Assert.Empty(Directory.GetFiles(renamed.SessionFolderPath!, "*.tmp"));
    }

    [Fact]
    public async Task ReadsOlderAdjacentSessionAndRebasesAudio()
    {
        using var temp = new TemporaryDirectory();
        var file = temp.FilePath("session.json");
        await File.WriteAllTextAsync(file, """
            {"id":"12345678-aaaa-bbbb-cccc-123456789abc","title":"교육","createdAt":"2026-01-05T12:05:00Z",
             "updatedAt":"2026-01-05T12:05:00Z","audioPath":"Z:\\old\\source-audio.wav",
             "sourceTranscript":"내용","finalReport":{"markdown":"# 교육","style":"seminar-brief"}}
            """);
        await File.WriteAllBytesAsync(temp.FilePath("source-audio.wav"), [1]);
        var record = await LectureArchiveStore.ReadAsync(file);
        Assert.Equal(temp.FilePath("source-audio.wav"), record.AudioPath);
        Assert.Empty(record.IntermediateReports);
        Assert.Equal(ReportStyle.SeminarBrief, record.FinalReport?.Style);
    }

    [Theory]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("LPT¹", "_LPT¹")]
    [InlineData("기획/자료:검토? ", "기획_자료_검토_")]
    [InlineData("...", "제목 없음")]
    public void SanitizesWindowsNames(string input, string expected) =>
        Assert.Equal(expected, LectureArchiveStore.SanitizeTitle(input));

    [Fact]
    public void TitleLimitDoesNotSplitSurrogatePair() =>
        Assert.Equal(79, LectureArchiveStore.SanitizeTitle(new string('a', 79) + "😀").Length);
}
