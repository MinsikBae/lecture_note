using System.Runtime.InteropServices;
using LectureNotes.Core.Services;

namespace LectureNotes.Core.Tests;

public sealed class AppUpdaterTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v1.2.0",
          "html_url": "https://github.com/MinsikBae/lecture_note/releases/tag/v1.2.0",
          "assets": [
            { "name": "LectureNotes-v1.2.0-win-x64.zip", "browser_download_url": "https://github.com/download/archive.zip" },
            { "name": "LectureNotes-v1.2.0-win-x64.exe", "browser_download_url": "https://github.com/download/x64.exe" },
            { "name": "LectureNotes-v1.2.0-win-arm64.exe", "browser_download_url": "https://release-assets.githubusercontent.com/arm64.exe" }
          ]
        }
        """;

    [Theory]
    [InlineData("V1.1+abcdef", true)]
    [InlineData("v1.2-preview+abcdef", false)]
    [InlineData("v1.10.0", false)]
    [InlineData("invalid", true)]
    public void ComparesNumericVersion(string current, bool available)
    {
        var result = AppUpdater.ParseReleaseJson(ReleaseJson, current, Architecture.X64);
        Assert.Equal(available, result.IsUpdateAvailable);
        Assert.Equal(current, result.CurrentVersion);
        Assert.Equal("v1.2.0", result.LatestTag);
    }

    [Theory]
    [InlineData(Architecture.X64, "x64", "https://github.com/download/x64.exe")]
    [InlineData(Architecture.Arm64, "arm64", "https://release-assets.githubusercontent.com/arm64.exe")]
    public void SelectsExecutableForArchitecture(Architecture architecture, string platform, string url)
    {
        var result = AppUpdater.ParseReleaseJson(ReleaseJson, "v1.1.0", architecture);
        Assert.Equal($"LectureNotes-v1.2.0-win-{platform}.exe", result.AssetName);
        Assert.Equal(url, result.DownloadUrl);
    }

    [Theory]
    [InlineData("https://github.com.evil.example/x64.exe")]
    [InlineData("https://github.com@evil.example/x64.exe")]
    [InlineData("http://github.com/x64.exe")]
    public void RejectsUntrustedDownloadUrl(string url)
    {
        var result = AppUpdater.ParseReleaseJson(
            ReleaseJson.Replace("https://github.com/download/x64.exe", url), "1.1.0", Architecture.X64);
        Assert.True(result.IsUpdateAvailable);
        Assert.Null(result.DownloadUrl);
    }

    [Theory]
    [InlineData(null, "v1.1.0")]
    [InlineData("1.3.0+abcdef", "v1.3.0")]
    [InlineData("V1.3.0-preview+abcdef", "v1.3.0-preview")]
    public void FormatsInformationalVersion(string? version, string tag) =>
        Assert.Equal(tag, AppUpdater.FormatTag(version));

    [Fact]
    public void ExtractsOneLineSummaryFromGeneratedReleaseBody()
    {
        const string json = """
            {
              "tag_name": "v1.2.0",
              "name": "v1.2.0",
              "body": "## What's Changed\n* **gpt-transcribe** 기본 전환 및 시작 시 업데이트 알림 추가 by @MinsikBae in https://github.com/MinsikBae/lecture_note/pull/42\n\n**Full Changelog**: https://github.com/MinsikBae/lecture_note/compare/v1.1.6...v1.2.0",
              "assets": []
            }
            """;

        var result = AppUpdater.ParseReleaseJson(json, "v1.1.6", Architecture.X64);

        Assert.Equal("gpt-transcribe 기본 전환 및 시작 시 업데이트 알림 추가", result.ReleaseSummary);
    }

    [Fact]
    public void FallsBackToReleaseTitleWhenBodyIsEmpty()
    {
        const string json = """
            {
              "tag_name": "v1.2.0",
              "name": "v1.2.0: 실시간 전사 안정화",
              "body": "",
              "assets": []
            }
            """;

        var result = AppUpdater.ParseReleaseJson(json, "v1.1.6", Architecture.X64);

        Assert.Equal("실시간 전사 안정화", result.ReleaseSummary);
    }

    [Fact]
    public void UsesTopOneLineSummaryFromReadmeReleaseNotes()
    {
        const string json = """
            {
              "tag_name": "v1.1.6",
              "name": "v1.1.6",
              "body": "기본 전사를 `gpt-transcribe`로 전환하고, 실행 시 새 버전 안내 팝업을 추가했습니다.\n\n- **음성 전사 기본 모델을 `gpt-transcribe`로 전환**: 상세 설명",
              "assets": []
            }
            """;

        var result = AppUpdater.ParseReleaseJson(json, "v1.1.5", Architecture.X64);

        Assert.Equal("기본 전사를 gpt-transcribe로 전환하고, 실행 시 새 버전 안내 팝업을 추가했습니다.", result.ReleaseSummary);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("v1.1.9", true)]
    [InlineData("v1.2.0", false)]
    [InlineData("1.2.0", false)]
    [InlineData("v1.2.1", false)]
    public void RespectsSkippedUpdateVersionOnStartup(string? skipped, bool shouldPrompt)
    {
        var result = AppUpdater.ParseReleaseJson(ReleaseJson, "v1.1.8", Architecture.X64);

        Assert.Equal(shouldPrompt, AppUpdater.ShouldPromptOnStartup(result, skipped));
    }

    [Fact]
    public void NeverPromptsOnStartupWithoutDownloadableAsset()
    {
        var result = AppUpdater.ParseReleaseJson(
            ReleaseJson.Replace("https://github.com/download/x64.exe", "http://github.com/x64.exe"),
            "v1.1.8", Architecture.X64);

        Assert.False(AppUpdater.ShouldPromptOnStartup(result, null));
    }
}
