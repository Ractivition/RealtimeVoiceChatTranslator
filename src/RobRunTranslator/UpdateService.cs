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
    private string? _updateLogPath;

    private void Log(string message)
    {
        if (string.IsNullOrWhiteSpace(_updateLogPath))
            return;
        try
        {
            var directory = Path.GetDirectoryName(_updateLogPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.AppendAllText(_updateLogPath,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {message}{Environment.NewLine}");
        }
        catch { /* Logging must never interrupt the update. */ }
    }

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
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RealtimeVoiceChatTranslator", "Logs");
        Directory.CreateDirectory(logDirectory);
        _updateLogPath = Path.Combine(logDirectory, $"update-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
        Log("=== Update started ===");
        Log($"Current version: {Assembly.GetEntryAssembly()?.GetName().Version}");
        Log($"Target release: {release.Tag} ({release.Version})");
        Log($"Application directory: {appDirectory}");
        Log($"Application executable: {Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe")}");
        Log($"Updater process will wait for PID: {currentProcessId}");

        var workDirectory = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        Log($"Temporary work directory: {workDirectory}");
        Log($"Log file: {_updateLogPath}");
        var packagePath = Path.Combine(workDirectory, PackageName);
        var updaterPath = Path.Combine(workDirectory, "RealtimeVoiceChatUpdater.exe");

        try
        {
            Log($"Downloading package from: {release.DownloadUrl}");
            using (var response = await Client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                Log($"Download response: HTTP {(int)response.StatusCode}; Content-Length={response.Content.Headers.ContentLength?.ToString() ?? "unknown"}");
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
                            Log($"Download progress: {percent}% ({downloaded:N0} bytes)");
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
            Log($"Download completed. Package size={new FileInfo(packagePath).Length} bytes.");
            var downloadedPackageHash = GetSha256(packagePath);
            Log($"Downloaded package SHA256: {downloadedPackageHash}");
            Log($"Expected release package SHA256: {release.PackageSha256}");
            if (!string.Equals(downloadedPackageHash, release.PackageSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ダウンロードした更新パッケージのSHA-256がGitHub Releasesの値と一致しません。");
            Log("SUCCESS: Downloaded package SHA-256 matches the GitHub release asset digest.");

            status?.Invoke("更新プログラムを準備しています…");
            Log("Extracting updater executable from package...");
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                var updaterEntry = archive.GetEntry("app/RealtimeVoiceChatUpdater.exe")
                    ?? throw new InvalidDataException("更新パッケージに更新プログラムが含まれていません。");
                await using (var updaterInput = updaterEntry.Open())
                await using (var updaterOutput = new FileStream(updaterPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await updaterInput.CopyToAsync(updaterOutput, cancellationToken);
                }

                // The whole ZIP has already been authenticated against the SHA-256
                // digest published by GitHub Releases. Compare the extracted updater
                // with the exact updater entry in that authenticated archive.
                await using var archivedUpdater = updaterEntry.Open();
                var expectedUpdaterHash = Convert.ToHexString(await SHA256.HashDataAsync(archivedUpdater, cancellationToken));
                var extractedUpdaterHash = GetSha256(updaterPath);
                Log($"Updater archive-entry SHA256: {expectedUpdaterHash}");
                Log($"Extracted updater SHA256: {extractedUpdaterHash}");
                if (!string.Equals(expectedUpdaterHash, extractedUpdaterHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("展開したUpdaterのSHA-256が更新パッケージ内のUpdaterと一致しません。");
                Log("SUCCESS: Extracted updater SHA-256 matches the authenticated package entry.");
            }
            Log($"Updater extracted and verified. Size={new FileInfo(updaterPath).Length} bytes.");

            status?.Invoke("更新プログラムを起動しています…");
            Log("Starting updater process...");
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
            start.Environment["RVT_UPDATE_LOG_PATH"] = _updateLogPath;

            Log($"Updater executable: {updaterPath}");
            Log($"Updater args: --apply | {appDirectory} | {packagePath} | {currentProcessId} | {Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe")}");
            var updaterProcess = Process.Start(start);
            if (updaterProcess is null)
                throw new InvalidOperationException("更新プログラムを起動できませんでした。");
            Log($"Updater started successfully. PID={updaterProcess.Id}");
            Log("=== Main app handed off update operation ===");
        }
        catch (Exception ex)
        {
            Log($"UPDATE LAUNCH FAILED: {ex}");
            try { Directory.Delete(workDirectory, recursive: true); } catch { }
            throw;
        }
    }
}

public sealed record UpdateRelease(string Tag, Version Version, string DownloadUrl, string PackageSha256);