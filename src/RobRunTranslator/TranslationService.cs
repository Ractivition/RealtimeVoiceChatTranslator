using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace RobRunTranslator;

public sealed class TranslationService : IAsyncDisposable
{
    private const string ModelFileName = "Hy-MT3-1.8B-Q4_K_M.gguf";
    private const string ModelUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf?download=true";
    private const string ServerUrl = "http://127.0.0.1:5117";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    // Read Hugging Face file metadata before following its CDN redirect. The final CDN
    // response does not necessarily retain X-Linked-Etag from the Hub response.
    private static readonly HttpClient MetadataHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(2)
    };
    private Process? _server;
    private readonly SemaphoreSlim _translationLock = new(1, 1);
    private bool _initialized;

    public async Task InitializeAsync(Action<string>? status = null)
    {
        if (_initialized) return;

        // Resolve the install directory from the actual running EXE first. This is more robust
        // than relying only on AppContext.BaseDirectory in single-file deployments.
        var installDirectory = ResolveInstallDirectory();
        var modelDirectory = Path.Combine(installDirectory, "app", "Models");
        Directory.CreateDirectory(modelDirectory);
        var modelPath = Path.Combine(modelDirectory, ModelFileName);

        var hashPath = modelPath + ".sha256";
        var modelIsValid = false;

        // Verify an existing model against the SHA-256 recorded after a trusted download.
        if (File.Exists(modelPath) && File.Exists(hashPath))
        {
            try
            {
                var expectedHash = (await File.ReadAllTextAsync(hashPath)).Trim();
                modelIsValid = IsSha256(expectedHash)
                    && await HasGgufMagicAsync(modelPath)
                    && string.Equals(
                        Convert.ToHexString(await ComputeFileHashAsync(modelPath)),
                        expectedHash,
                        StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException) { modelIsValid = false; }
            catch (UnauthorizedAccessException) { modelIsValid = false; }
        }

        if (!modelIsValid)
        {
            status?.Invoke("日本語翻訳モデルをダウンロードしています（初回のみ・約1.4GB）…");
            var temporaryPath = modelPath + ".download";
            var temporaryHashPath = hashPath + ".download";
            try
            {
                // Fetch metadata with redirects disabled so Hugging Face's X-Linked-Etag
                // is read from the Hub response, before the file is redirected to its CDN.
                using var metadataRequest = new HttpRequestMessage(HttpMethod.Head, ModelUrl);
                metadataRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                using var metadataResponse = await MetadataHttp.SendAsync(
                    metadataRequest, HttpCompletionOption.ResponseHeadersRead);
                if (!metadataResponse.IsSuccessStatusCode
                    && ((int)metadataResponse.StatusCode < 300 || (int)metadataResponse.StatusCode >= 400))
                    throw new HttpRequestException(
                        $"モデル情報を取得できませんでした (HTTP {(int)metadataResponse.StatusCode})。");

                var expectedRemoteHash = GetRemoteSha256(metadataResponse);
                if (!IsSha256(expectedRemoteHash))
                    throw new InvalidDataException(
                        "配布元から有効なSHA-256情報を取得できませんでした。ネットワークや配布元の応答を確認してください。");

                // Download normally; HttpClient follows the signed CDN redirect.
                using var response = await Http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var input = await response.Content.ReadAsStreamAsync())
                await using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1024 * 1024];
                    long downloaded = 0;
                    int read;
                    var lastPercent = -5;
                    long lastReportedBytes = 0;
                    while ((read = await input.ReadAsync(buffer)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read));
                        hasher.AppendData(buffer, 0, read);
                        downloaded += read;

                        if (totalBytes is > 0)
                        {
                            var percent = (int)(downloaded * 100 / totalBytes.Value);
                            if (percent >= lastPercent + 5)
                            {
                                lastPercent = percent;
                                var downloadedMb = downloaded / 1024d / 1024d;
                                var totalMb = totalBytes.Value / 1024d / 1024d;
                                status?.Invoke(
                                    $"日本語翻訳モデルをダウンロードしています… {downloadedMb:N0} / {totalMb:N0} MB ({percent}%)");
                            }
                        }
                        else if (downloaded - lastReportedBytes >= 5 * 1024 * 1024)
                        {
                            lastReportedBytes = downloaded;
                            var downloadedMb = downloaded / 1024d / 1024d;
                            status?.Invoke(
                                $"日本語翻訳モデルをダウンロードしています… {downloadedMb:N0} MB ダウンロード済み");
                        }
                    }

                    var completedMb = downloaded / 1024d / 1024d;
                    status?.Invoke(totalBytes is > 0
                        ? $"日本語翻訳モデルのダウンロード完了… {completedMb:N0} MB"
                        : $"日本語翻訳モデルのダウンロード完了… {completedMb:N0} MB");
                    await output.FlushAsync();

                    if (totalBytes is > 0 && downloaded != totalBytes.Value)
                        throw new InvalidDataException("翻訳モデルのダウンロードサイズが一致しません。");
                    if (downloaded < 500_000_000)
                        throw new InvalidDataException("翻訳モデルのダウンロードサイズが不正です。");
                }

                var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
                if (!string.Equals(actualHash, expectedRemoteHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("翻訳モデルのSHA-256が一致しません。ファイルが破損している可能性があります。");
                if (!await HasGgufMagicAsync(temporaryPath))
                    throw new InvalidDataException("ダウンロードしたファイルはGGUF形式ではありません。");

                await File.WriteAllTextAsync(temporaryHashPath, actualHash);
                status?.Invoke("ダウンロードした翻訳モデルを保存しています…");
                File.Move(temporaryPath, modelPath, true);
                File.Move(temporaryHashPath, hashPath, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                if (File.Exists(temporaryHashPath)) File.Delete(temporaryHashPath);
            }
        }

        var runtimeDirectories = new[]
        {
            Path.Combine(installDirectory, "app", "llama"),
            Path.Combine(AppContext.BaseDirectory, "app", "llama"),
            Path.Combine(Environment.CurrentDirectory, "app", "llama")
        }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var serverPath = runtimeDirectories
            .Where(Directory.Exists)
            .SelectMany(path => Directory.GetFiles(path, "llama-server.exe", SearchOption.AllDirectories))
            .FirstOrDefault();
        if (serverPath is null)
            throw new FileNotFoundException(
                $"翻訳エンジン llama-server.exe が見つかりません。実行ファイルの場所: {Environment.ProcessPath ?? "(不明)"} / 検索先: {string.Join("; ", runtimeDirectories)}");

        status?.Invoke("ローカル翻訳エンジンを起動しています…");
        var startInfo = new ProcessStartInfo
        {
            FileName = serverPath,
            WorkingDirectory = Path.GetDirectoryName(serverPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        AddArg(startInfo, "--model", modelPath);
        AddArg(startInfo, "--host", "127.0.0.1");
        AddArg(startInfo, "--port", "5117");
        AddArg(startInfo, "--ctx-size", "4096");
        AddArg(startInfo, "--n-gpu-layers", "99");
        startInfo.ArgumentList.Add("--jinja");
        startInfo.ArgumentList.Add("--no-webui");
        AddArg(startInfo, "--alias", "local-translation");
        AddArg(startInfo, "--temp", "0.7");
        AddArg(startInfo, "--top-p", "0.6");
        AddArg(startInfo, "--top-k", "20");
        AddArg(startInfo, "--repeat-penalty", "1.05");

        _server = new Process { StartInfo = startInfo };
        _server.OutputDataReceived += (_, _) => { };
        _server.ErrorDataReceived += (_, _) => { };
        if (!_server.Start()) throw new InvalidOperationException("ローカル翻訳エンジンを起動できませんでした。");
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();

        status?.Invoke("翻訳モデルをメモリに読み込んでいます…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (!timeout.IsCancellationRequested)
        {
            if (_server.HasExited)
                throw new InvalidOperationException($"翻訳エンジンが起動直後に終了しました（終了コード: {_server.ExitCode}）。");
            try
            {
                using var response = await Http.GetAsync($"{ServerUrl}/health", timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    _initialized = true;
                    status?.Invoke("ローカル日本語翻訳の準備ができました。");
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(1000, timeout.Token);
        }
        throw new TimeoutException("翻訳エンジンの起動がタイムアウトしました。");
    }

    private static async Task<byte[]> ComputeFileHashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await SHA256.HashDataAsync(stream);
    }

    private static string? GetRemoteSha256(HttpResponseMessage response)
    {
        // X-Linked-Etag is the preferred Hugging Face LFS/Xet content hash.
        // Some compatible endpoints expose the same 64-hex digest as ETag instead.
        var candidates = new List<string>();
        if (response.Headers.TryGetValues("X-Linked-Etag", out var linkedValues))
            candidates.AddRange(linkedValues);
        if (response.Headers.ETag?.Tag is { } etag)
            candidates.Add(etag);

        foreach (var candidate in candidates)
        {
            var value = candidate.Trim().Trim('"');
            if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                value = value[7..];
            if (IsSha256(value))
                return value;
        }
        return null;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static async Task<bool> HasGgufMagicAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length < 4) return false;
        var magic = new byte[4];
        var read = await stream.ReadAsync(magic);
        return read == 4 && magic[0] == (byte)'G' && magic[1] == (byte)'G'
            && magic[2] == (byte)'U' && magic[3] == (byte)'F';
    }

    private static string ResolveInstallDirectory()
    {
        var executableDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(executableDirectory))
            return executableDirectory;
        return AppContext.BaseDirectory;
    }

    private static void AddArg(ProcessStartInfo info, string name, string value)
    {
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(value);
    }

    public async Task<string> TranslateAsync(string english)
    {
        if (!_initialized) throw new InvalidOperationException("翻訳エンジンがまだ準備できていません。");
        await _translationLock.WaitAsync();
        try
        {
            const string instruction =
                "Please translate the following English text into Japanese. " +
                "The style must be natural, casual spoken Japanese used by teammates in an online multiplayer shooter game. " +
                "Preserve the meaning, slang, jokes, sarcasm, frustration, and urgency. " +
                "Use short, natural subtitle wording. Do not use polite or formal Japanese. " +
                "Keep common gaming expressions such as GG, rush, push, one-shot, loot, respawn, and camping " +
                "when they are naturally used in Japanese gaming chat. " +
                "Output only the Japanese translation, without explanations or quotation marks.\n\n[Source Text]\n";
            var payload = new
            {
                model = "local-translation",
                messages = new[] { new { role = "user", content = instruction + english } },
                temperature = 0.7,
                top_p = 0.6,
                top_k = 20,
                repeat_penalty = 1.05,
                max_tokens = 128,
                stream = false
            };
            using var response = await Http.PostAsJsonAsync($"{ServerUrl}/v1/chat/completions", payload);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);
            var translated = document.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(translated))
                throw new InvalidDataException("翻訳結果が空でした。");
            return translated;
        }
        finally { _translationLock.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_server is { HasExited: false })
            {
                _server.Kill(entireProcessTree: true);
                _server.WaitForExit(3000);
            }
        }
        catch { }
        _server?.Dispose();
        _translationLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
