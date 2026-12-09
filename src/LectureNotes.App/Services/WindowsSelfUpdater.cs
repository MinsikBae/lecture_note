using System.Diagnostics;
using System.Reflection;
using LectureNotes.Core.Services;

namespace LectureNotes.App.Services;

public static class WindowsSelfUpdater
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false });

    public static string CurrentVersionTag => AppUpdater.FormatTag(Assembly.GetEntryAssembly()?
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static async Task<string> DownloadUpdateAsync(ReleaseCheckResult release, IProgress<double>? progress,
        CancellationToken ct)
    {
        if (!AppUpdater.IsTrustedDownloadUrl(release.DownloadUrl))
            throw new InvalidDataException("신뢰할 수 있는 GitHub 다운로드 주소가 아닙니다.");
        var assetName = release.AssetName;
        if (string.IsNullOrWhiteSpace(assetName) || assetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("업데이트 파일 이름이 올바르지 않습니다.");

        var processPath = Environment.ProcessPath;
        var directory = Path.GetDirectoryName(processPath);
        if (directory is null || !CanWrite(directory) ||
            string.Equals(Path.Combine(directory, assetName), processPath, StringComparison.OrdinalIgnoreCase))
            directory = Path.Combine(AppSettingsStore.LocalFolder, "Updates");
        var destination = Path.GetFullPath(Path.Combine(directory, assetName));
        if (string.Equals(destination, processPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("현재 실행 파일과 업데이트 파일의 이름이 같습니다.");

        Directory.CreateDirectory(directory);
        var temporary = destination + ".part";
        var ownsTemporary = false;
        try
        {
            using var response = await GetDownloadAsync(new Uri(release.DownloadUrl!), ct).ConfigureAwait(false);
            var length = response.Content.Headers.ContentLength;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                ownsTemporary = true;
                var buffer = new byte[81920];
                progress?.Report(0);
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (length > 0) progress?.Report(Math.Min(1, (double)output.Length / length.Value));
                }

                if (output.Length < 1_000_000 || (length is not null && output.Length != length.Value))
                    throw new InvalidDataException("다운로드한 업데이트 파일 크기가 올바르지 않습니다.");
                output.Position = 0;
                if (output.ReadByte() != 'M' || output.ReadByte() != 'Z')
                    throw new InvalidDataException("다운로드한 파일이 Windows 실행 파일이 아닙니다.");
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            progress?.Report(1);
            return destination;
        }
        finally
        {
            if (ownsTemporary) File.Delete(temporary);
        }
    }

    private static async Task<HttpResponseMessage> GetDownloadAsync(Uri uri, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!AppUpdater.IsTrustedDownloadUrl(uri.AbsoluteUri))
                throw new InvalidDataException("업데이트가 신뢰할 수 없는 다운로드 주소로 연결됩니다.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("LectureNotes-Windows");
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not { } location)
                    response.EnsureSuccessStatusCode();
                else
                    uri = new Uri(uri, location);
            }
        }
        throw new InvalidDataException("업데이트 다운로드 주소가 너무 많이 변경되었습니다.");
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void LaunchReplacementAndExit(string newExePath)
    {
        newExePath = Path.GetFullPath(newExePath);
        if (!File.Exists(newExePath)) throw new FileNotFoundException("업데이트 파일을 찾을 수 없습니다.", newExePath);
        var oldExePath = Environment.ProcessPath;
        var removeOld = oldExePath is not null &&
            string.Equals(Path.GetDirectoryName(oldExePath), Path.GetDirectoryName(newExePath), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(oldExePath, newExePath, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(oldExePath).StartsWith("LectureNotes", StringComparison.OrdinalIgnoreCase);

        var script = Path.Combine(Path.GetTempPath(), $"LectureNotes-update-{Guid.NewGuid():N}.ps1");
        const string scriptContents = """
            param([int]$OldPid, [string]$NewExe, [string]$OldExe)
            try {
                $oldProcess = Get-Process -Id $OldPid -ErrorAction SilentlyContinue
                if ($oldProcess -and !$oldProcess.WaitForExit(15000)) { return }
                if ($OldExe) { Remove-Item -LiteralPath $OldExe -Force -ErrorAction SilentlyContinue }
                Start-Process -FilePath $NewExe -WorkingDirectory (Split-Path -LiteralPath $NewExe) -ErrorAction Stop
            } finally {
                Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
            }
            """;

        try
        {
            File.WriteAllText(script, scriptContents);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var argument in new[] { "-NoProfile", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass",
                         "-File", script, "-OldPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                         "-NewExe", newExePath })
                start.ArgumentList.Add(argument);
            if (removeOld)
            {
                start.ArgumentList.Add("-OldExe");
                start.ArgumentList.Add(oldExePath!);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("업데이트 설치를 시작할 수 없습니다.");
        }
        catch
        {
            File.Delete(script);
            throw;
        }

        System.Windows.Application.Current.Shutdown();
    }
}
