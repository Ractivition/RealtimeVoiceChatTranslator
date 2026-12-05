using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace RobRunTranslator;

public sealed class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/Ractivition/rob-run-translator/releases/latest";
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
        CancellationToken cancellationToken = default)
    {
        var updaterSource = Path.Combine(applicationDirectory, "app", "RealtimeVoiceChatUpdater.exe");
        if (!File.Exists(updaterSource))
            throw new FileNotFoundException("更新プログラムが見つかりません。", updaterSource);

        var workDirectory = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        var packagePath = Path.Combine(workDirectory, PackageName);
        var updaterPath = Path.Combine(workDirectory, "RealtimeVoiceChatUpdater.exe");

        using (var response = await Client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, cancellationToken);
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
