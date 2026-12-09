using System.IO.Compression;
using System.Text.Json;
using LectureNotes.Core.Services;

namespace LectureNotes.Core.Tests;

public sealed class WorkspaceBackupServiceTests
{
    [Fact]
    public async Task RoundTripRestoresArchiveConfigAndTemplates()
    {
        using var temp = new TemporaryDirectory();
        var archive = temp.FilePath("archive");
        var config = temp.FilePath("config");
        Directory.CreateDirectory(Path.Combine(archive, "2026"));
        Directory.CreateDirectory(Path.Combine(config, "Templates", "Meeting"));
        File.WriteAllText(Path.Combine(archive, "2026", "transcript.txt"), "transcript");
        File.WriteAllText(Path.Combine(config, "aliases.json"), "[]");
        File.WriteAllText(Path.Combine(config, "template-maps.json"), "{}");
        File.WriteAllText(Path.Combine(config, "Templates", "Meeting", "sample.docx"), "template");
        var zipPath = Path.Combine(archive, "backup.zip");
        File.WriteAllText(zipPath, "previous backup");

        var exported = await WorkspaceBackupService.ExportZipAsync(zipPath, archive, config, "v1.1.0");
        Assert.Equal(new BackupSummary(4, 22), exported);
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            using var manifest = JsonDocument.Parse(zip.GetEntry("backup-manifest.json")!.Open());
            Assert.Equal("v1.1.0", manifest.RootElement.GetProperty("appVersion").GetString());
            Assert.Equal(4, manifest.RootElement.GetProperty("fileCount").GetInt32());
            Assert.Null(zip.GetEntry("archive/backup.zip"));
        }

        var restoredArchive = temp.FilePath("restored-archive");
        var restoredConfig = temp.FilePath("restored-config");
        var restored = await WorkspaceBackupService.RestoreZipAsync(zipPath, restoredArchive, restoredConfig);
        Assert.Equal(exported, restored);
        Assert.Equal("transcript", File.ReadAllText(Path.Combine(restoredArchive, "2026", "transcript.txt")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(restoredConfig, "aliases.json")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(restoredConfig, "docx-template-maps.json")));
        Assert.Equal("template", File.ReadAllText(Path.Combine(restoredConfig, "Templates", "Meeting", "sample.docx")));
    }

    [Fact]
    public async Task SecretsAndUnknownConfigAreExcludedDuringExportAndRestore()
    {
        using var temp = new TemporaryDirectory();
        var archive = temp.FilePath("archive");
        var config = temp.FilePath("config");
        Directory.CreateDirectory(archive);
        Directory.CreateDirectory(Path.Combine(config, "Templates"));
        File.WriteAllText(Path.Combine(archive, "report.md"), "report");
        File.WriteAllText(Path.Combine(archive, "personal.KEY"), "secret");
        File.WriteAllText(Path.Combine(config, "openai.key"), "secret");
        File.WriteAllText(Path.Combine(config, "credentials.dat"), "secret");
        File.WriteAllText(Path.Combine(config, "unknown.json"), "{}");
        File.WriteAllText(Path.Combine(config, "Templates", "token.dpapi"), "secret");
        var zipPath = temp.FilePath("backup.zip");

        Assert.Equal(1, (await WorkspaceBackupService.ExportZipAsync(zipPath, archive, config, "v1.1.0")).FileCount);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            Assert.Equal(2, zip.Entries.Count);
            zip.CreateEntry("archive/personal.KEY");
            zip.CreateEntry("config/credentials.dat");
            zip.CreateEntry("config/unknown.json");
            zip.CreateEntry("config/Templates/openai.key");
            zip.CreateEntry("config/Templates/token.dpapi");
        }

        var restoredArchive = temp.FilePath("restored-archive");
        var restoredConfig = temp.FilePath("restored-config");
        Assert.Equal(1, (await WorkspaceBackupService.RestoreZipAsync(zipPath, restoredArchive, restoredConfig)).FileCount);
        Assert.Equal("report.md", Path.GetFileName(Assert.Single(Directory.GetFiles(restoredArchive))));
        Assert.False(Directory.Exists(restoredConfig));
    }

    [Fact]
    public async Task RestoredArchiveIndexesRecordingsAtTheirNewLocationAndKeepsDeletedSessionsHidden()
    {
        using var temp = new TemporaryDirectory();
        var archive = new LectureArchiveStore(temp.FilePath("index"), temp.FilePath("documents"));
        var audio = temp.FilePath("recording.wav");
        File.WriteAllText(audio, "audio");
        var original = await archive.SaveAsync(new SavedLecture { Title = "Original", AudioPath = audio });
        var deleted = await archive.SaveAsync(new SavedLecture { Title = "Deleted" });
        Assert.True(await archive.DeleteAsync(deleted.Id));

        var zip = temp.FilePath("backup.zip");
        await archive.ExportBackupAsync(zip, "v1.1.0", CancellationToken.None);
        var newDocuments = temp.FilePath("restored-documents");
        var restored = new LectureArchiveStore(temp.FilePath("restored-index"), newDocuments);
        await restored.RestoreBackupAsync(zip, CancellationToken.None);

        var recording = Assert.Single(await restored.ListAsync());
        Assert.Equal(original.Id, recording.Id);
        Assert.StartsWith(newDocuments + Path.DirectorySeparatorChar, recording.SessionFolderPath!);
        Assert.Equal("audio", File.ReadAllText(recording.AudioPath!));
    }

    [Theory]
    [InlineData("archive/../outside.txt")]
    [InlineData(@"config\Templates\..\..\outside.txt")]
    [InlineData("unknown/../../outside.txt")]
    [InlineData("/archive/outside.txt")]
    [InlineData("archive/C:/outside.txt")]
    public async Task RejectsZipSlipBeforeExtractingAnyFile(string maliciousEntry)
    {
        using var temp = new TemporaryDirectory();
        var zipPath = temp.FilePath("backup.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("archive/valid.txt");
            zip.CreateEntry(maliciousEntry);
        }

        var archive = temp.FilePath("archive");
        await Assert.ThrowsAsync<InvalidDataException>(
            () => WorkspaceBackupService.RestoreZipAsync(zipPath, archive, temp.FilePath("config")));
        Assert.False(Directory.Exists(archive));
        Assert.False(File.Exists(temp.FilePath("outside.txt")));
    }

    [Fact]
    public async Task RejectsZipWithoutRecognizedFiles()
    {
        using var temp = new TemporaryDirectory();
        var zipPath = temp.FilePath("backup.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            zip.CreateEntry("unrelated.txt");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => WorkspaceBackupService.RestoreZipAsync(zipPath, temp.FilePath("archive"), temp.FilePath("config")));
    }
}
