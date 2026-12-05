using System.Diagnostics;
using System.IO.Compression;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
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

    private static string GetSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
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
                var packageDigest = asset.TryGetProperty("digest", out var digestElement)
                    ? digestElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(packageDigest)
                    || !packageDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("リリースに更新パッケージのSHA-256情報がありません。");

                return new UpdateRelease(
                    tag,
                    latestVersion,
                    asset.GetProperty("browser_download_url").GetString()
                        ?? throw new InvalidDataException("リリースのダウンロードURLがありません。"),
                    packageDigest["sha256:".Length..].ToUpperInvariant());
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
        var appDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDirectory));
        var workDirectory = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        var packagePath = Path.Combine(workDirectory, PackageName);
        var updaterDirectory = Path.Combine(workDirectory, "Updater");
        var updaterPath = Path.Combine(updaterDirectory, "RealtimeVoiceChatUpdater.exe");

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
            var downloadedPackageHash = GetSha256(packagePath);
            if (!string.Equals(downloadedPackageHash, release.PackageSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ダウンロードした更新パッケージのSHA-256がGitHub Releasesの値と一致しません。");

            status?.Invoke("更新プログラムを準備しています…");
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                const string updaterPrefix = "App/Updater/";
                var updaterEntries = archive.Entries
                    .Where(entry => entry.FullName.StartsWith(updaterPrefix, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(entry.Name))
                    .ToArray();
                var updaterEntry = updaterEntries.FirstOrDefault(entry =>
                    string.Equals(entry.FullName, updaterPrefix + "RealtimeVoiceChatUpdater.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("更新パッケージに更新プログラムが含まれていません。");

                Directory.CreateDirectory(updaterDirectory);
                var updaterRoot = Path.GetFullPath(updaterDirectory) + Path.DirectorySeparatorChar;
                foreach (var entry in updaterEntries)
                {
                    var relativePath = entry.FullName[updaterPrefix.Length..];
                    var targetPath = Path.GetFullPath(Path.Combine(updaterDirectory, relativePath));
                    if (!targetPath.StartsWith(updaterRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Updaterに不正なファイルパスが含まれています。");
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }

                // The complete ZIP was authenticated against GitHub's SHA-256 digest.
                await using var archivedUpdater = updaterEntry.Open();
                var expectedUpdaterHash = Convert.ToHexString(await SHA256.HashDataAsync(archivedUpdater, cancellationToken));
                var extractedUpdaterHash = GetSha256(updaterPath);
                if (!string.Equals(expectedUpdaterHash, extractedUpdaterHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("展開したUpdaterのSHA-256が更新パッケージ内のUpdaterと一致しません。");
            }

            status?.Invoke("更新プログラムを起動しています…");
            var start = new ProcessStartInfo
            {
                FileName = updaterPath,
                UseShellExecute = false,
                WorkingDirectory = workDirectory
            };
            start.ArgumentList.Add("--apply");
            start.ArgumentList.Add(appDirectory);
            start.ArgumentList.Add(packagePath);
            start.ArgumentList.Add(currentProcessId.ToString());
            start.ArgumentList.Add(Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe"));

            var updaterProcess = Process.Start(start);
            if (updaterProcess is null)
                throw new InvalidOperationException("更新プログラムを起動できませんでした。");
        }
        catch (Exception ex)
        {
            DeleteOwnedTempDirectory(workDirectory);
            throw;
        }
    }

    private static void DeleteOwnedTempDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);

            // Remove the shared parent only when it is empty. This is safe if
            // another updater instance is using a different child directory.
            var parent = Directory.GetParent(directory)?.FullName;
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)
                && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch
        {
            // Best-effort cleanup must not hide the original update error.
        }
    }
}

public sealed record UpdateRelease(string Tag, Version Version, string DownloadUrl, string PackageSha256);