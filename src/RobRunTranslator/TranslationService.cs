using System.Text.Json;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;

namespace RobRunTranslator;

public sealed class TranslationService : IAsyncDisposable
{
    private const string ModelFileName = "plamo-3-translate-0.8b-Q4_K_M.gguf";
    private const string ModelUrl = "https://huggingface.co/pfnet/plamo-3-translate-0.8b-GGUF/resolve/main/plamo-3-translate-0.8b-Q4_K_M.gguf?download=true";
    private const string ServerUrl = "http://127.0.0.1:5117";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    // Read Hugging Face file metadata before following its CDN redirect.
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

        // Reuse a previously downloaded model wherever it is found inside the install folder.
        // This also handles older installations that used a different model directory.
        const long minimumModelSize = 500_000_000L;
        var modelIsValid = File.Exists(modelPath)
            && new FileInfo(modelPath).Length >= minimumModelSize;

        if (!modelIsValid)
        {
            try
            {
                var existingModel = Directory.EnumerateFiles(
                        installDirectory, ModelFileName, SearchOption.AllDirectories)
                    .FirstOrDefault(path =>
                        !string.Equals(path, modelPath, StringComparison.OrdinalIgnoreCase)
                        && new FileInfo(path).Length >= minimumModelSize);

                if (existingModel is not null)
                {
                    File.Copy(existingModel, modelPath, overwrite: true);
                    modelIsValid = true;
                    status?.Invoke("既存の翻訳モデルを再利用しています…");
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore inaccessible folders and continue with the normal download fallback.
            }
        }

        if (!modelIsValid)
        {
            status?.Invoke("日本語翻訳モデルをダウンロードしています（初回のみ・約573MB）…");
            var temporaryPath = modelPath + ".download";
            try
            {
                using var response = await Http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength;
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
                    status?.Invoke($"日本語翻訳モデルのダウンロード完了… {completedMb:N0} MB");
                    await output.FlushAsync();

                    if (downloaded < minimumModelSize)
                        throw new InvalidDataException("翻訳モデルのファイルサイズが500MB未満です。ダウンロードが不完全な可能性があります。");
                }

                status?.Invoke("ダウンロードした翻訳モデルを保存しています…");
                File.Move(temporaryPath, modelPath, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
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
        // PLaMo 3's chat template expects an empty assistant prefix.
        startInfo.ArgumentList.Add("--no-prefill-assistant");
        AddArg(startInfo, "--n-gpu-layers", "99");
        startInfo.ArgumentList.Add("--jinja");
        startInfo.ArgumentList.Add("--no-webui");
        AddArg(startInfo, "--alias", "plamo-3-translate");
        AddArg(startInfo, "--temp", "0");
        
        
        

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
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(1000, timeout.Token);
        }
        throw new TimeoutException("翻訳エンジンの起動がタイムアウトしました。");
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
            const string gameContext =
                "Online multiplayer shooter game voice chat between teammates. " +
                "Translate into natural, casual spoken Japanese suitable for short subtitles. " +
                "Preserve slang, jokes, sarcasm, frustration, and urgency. " +
                "Keep common gaming expressions such as GG, rush, push, one-shot, loot, respawn, and camping " +
                "when they are naturally used in Japanese gaming chat.";
            var payload = new
            {
                model = "plamo-3-translate",
                messages = new[] { new { role = "user", content = english } },
                chat_template_kwargs = new
                {
                    target_lang = "ja",
                    form = "plain",
                    context = gameContext
                },
                temperature = 0.0,
                max_tokens = 128,
                stop = new[] { "<|plamo:tag|>", "<|plamo:bos|>" },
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
