using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace RobRunTranslator;

public sealed class TranslationService : IAsyncDisposable
{
    private const string ModelFileName = "Hy-MT3-1.8B-Q4_K_M.gguf";
    private const string ModelUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf?download=true";
    private const string ServerUrl = "http://127.0.0.1:5117";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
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

        if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 500_000_000)
        {
            status?.Invoke("日本語翻訳モデルをダウンロードしています（初回のみ・約1.4GB）…");
            var temporaryPath = modelPath + ".download";
            try
            {
                using var response = await Http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength;
                await using (var input = await response.Content.ReadAsStreamAsync())
                {
                    // Close the output stream before moving the completed file.
                    // FileShare.None prevents File.Move while this stream is still open on Windows.
                    await using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[1024 * 1024];
                        long downloaded = 0;
                        int read;
                        var lastPercent = -5;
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
                                    status?.Invoke($"日本語翻訳モデルをダウンロードしています… {percent}%");
                                }
                            }
                        }
                        await output.FlushAsync();
                    }
                }
                if (new FileInfo(temporaryPath).Length < 500_000_000)
                    throw new InvalidDataException("翻訳モデルのダウンロードサイズが不正です。");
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
