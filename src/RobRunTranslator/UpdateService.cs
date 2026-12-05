using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace RobRunTranslator;

public sealed class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/Ractivition/RealtimeVoiceChatTranslator/releases/latest";
    private const string PackageName = "RealtimeVoiceChatTranslator-win-x64.zip";
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RealtimeVoiceChatTranslator-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<UpdateRelease?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await Client.GetAsync(LatestReleaseUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = json.RootElement;

        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean())
            return null;
        if (root.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean())
            return null;

        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var versionText = tag.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var latestVersion))
            return null;

        var currentVersion = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);
        if (latestVersion <= currentVersion)
            return null;

        var assets = root.GetProperty("assets");
        foreach (var asset in assets.EnumerateArray())
        {
            if (string.Equals(asset.GetProperty("name").GetString(), PackageName, StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateRelease(
                    tag,
                    latestVersion,
                    asset.GetProperty("browser_download_url").GetString()
                        ?? throw new InvalidDataException("リリースのダウンロードURLがありません。"));
            }
        }

        throw new InvalidDataException($"リリース {tag} に更新パッケージ {PackageName} がありません。");
    }

    public async Task DownloadAndLaunchUpdaterAsync(
        UpdateRelease release,
        string applicationDirectory,
        int currentProcessId,
        Action<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        var updaterSource = Path.Combine(applicationDirectory, "app", "RealtimeVoiceChatUpdater.exe");
        if (!File.Exists(updaterSource))
            throw new FileNotFoundException("更新プログラムが見つかりません。", updaterSource);

        var workDirectory = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        var packagePath = Path.Combine(workDirectory, PackageName);
        var updaterPath = Path.Combine(workDirectory, "RealtimeVoiceChatUpdater.exe");

        try
        {
            using (var response = await Client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[1024 * 1024];
                long downloaded = 0;
                var lastPercent = -5;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;
                    if (totalBytes is > 0)
                    {
                        var percent = (int)(downloaded * 100 / totalBytes.Value);
                        if (percent >= lastPercent + 5)
                        {
                            lastPercent = percent;
                            var downloadedMb = downloaded / 1024d / 1024d;
                            var totalMb = totalBytes.Value / 1024d / 1024d;
                            status?.Invoke($"アップデートをダウンロードしています… {downloadedMb:N0} / {totalMb:N0} MB ({percent}%)");
                        }
                    }
                    else if (downloaded % (10 * 1024 * 1024) < read)
                    {
                        status?.Invoke($"アップデートをダウンロードしています… {downloaded / 1024d / 1024d:N0} MB");
                    }
                }
                await output.FlushAsync(cancellationToken);
            }

            status?.Invoke("更新プログラムを起動しています…");
            File.Copy(updaterSource, updaterPath, overwrite: true);
            var start = new ProcessStartInfo
            {
                FileName = updaterPath,
                UseShellExecute = true,
                WorkingDirectory = workDirectory
            };
            start.ArgumentList.Add("--apply");
            start.ArgumentList.Add(Path.GetFullPath(applicationDirectory));
            start.ArgumentList.Add(packagePath);
            start.ArgumentList.Add(currentProcessId.ToString());
            start.ArgumentList.Add(Path.Combine(applicationDirectory, "RealtimeVoiceChatTranslator.exe"));
            var updaterProcess = Process.Start(start);
            if (updaterProcess is null)
                throw new InvalidOperationException("更新プログラムを起動できませんでした。");
        }
        catch
        {
            try { Directory.Delete(workDirectory, recursive: true); } catch { }
            throw;
        }

        File.Copy(updaterSource, updaterPath, overwrite: true);
        var start = new ProcessStartInfo
        {
            FileName = updaterPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDirectory
        };
        start.ArgumentList.Add("--apply");
        start.ArgumentList.Add(Path.GetFullPath(applicationDirectory));
        start.ArgumentList.Add(packagePath);
        start.ArgumentList.Add(currentProcessId.ToString());
        start.ArgumentList.Add(Path.Combine(applicationDirectory, "RealtimeVoiceChatTranslator.exe"));
        var updaterProcess = Process.Start(start);
        if (updaterProcess is null)
            throw new InvalidOperationException("更新プログラムを起動できませんでした。");
    }
}

public sealed record UpdateRelease(string Tag, Version Version, string DownloadUrl);
