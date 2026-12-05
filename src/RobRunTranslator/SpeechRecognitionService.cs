using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;
using SileroVad;

namespace RobRunTranslator;

public sealed class SpeechRecognitionService : IAsyncDisposable
{
    private readonly Channel<float[]> _audioQueue = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private WhisperFactory? _factory;
    private Vad? _vad;
    private WhisperProcessor? _processor;
    private Task? _worker;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;

    public event Action<string, bool>? TextRecognized;
    public event Action<string>? RecognitionError;

    public async Task InitializeAsync(Action<string>? status = null)
    {
        if (_initialized)
            return;

        await _initializeLock.WaitAsync();
        try
        {
            if (_initialized)
                return;

            // Keep downloaded models beside the portable EXE.
            var modelDirectory = Path.Combine(AppContext.BaseDirectory, "Models");
            Directory.CreateDirectory(modelDirectory);
            var modelPath = Path.Combine(modelDirectory, "ggml-base.en.bin");

            if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 50_000_000)
            {
                status?.Invoke("音声認識モデルをダウンロードしています（初回のみ・約150MB）…");
                var temporaryPath = modelPath + ".download";
                try
                {
                    using var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.BaseEn);
                    await using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await modelStream.CopyToAsync(output);
                    File.Move(temporaryPath, modelPath, true);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
            }

            status?.Invoke("Vulkan GPU / CPU音声認識エンジンを初期化しています…");

            // Prefer Vulkan for GPU inference, with the CPU runtime as a fallback.
            // This must be configured before creating the first WhisperFactory.
            RuntimeOptions.RuntimeLibraryOrder =
            [
                RuntimeLibrary.Vulkan,
                RuntimeLibrary.Cpu
            ];

            // Lightweight CPU VAD filters speech-like regions from mixed game audio.
            // Whisper remains Vulkan-first with CPU fallback for transcription.
            _vad = new Vad();

            _factory = WhisperFactory.FromPath(modelPath);
            // Detect the spoken language separately for each audio segment.
            // Leave language unset so Whisper can auto-detect it per segment.
            _processor = _factory.CreateBuilder().WithLanguage("en").WithNoContext().Build();
            _worker = Task.Run(ProcessQueueAsync);
            _initialized = true;

            var backend = RuntimeOptions.LoadedLibrary?.ToString() ?? "自動選択";
            status?.Invoke($"音声認識の準備ができました（{backend}）。");
        }
        finally
        {
            _initializeLock.Release();
        }
    }

    public bool Enqueue(float[] samples)
    {
        if (!_initialized || samples.Length == 0)
            return false;
        return _audioQueue.Writer.TryWrite(samples);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var samples in _audioQueue.Reader.ReadAllAsync())
        {
            var recognitionStarted = Stopwatch.GetTimestamp();
            try
            {
                // Detect likely speech regions in the mixed game audio.
                // A lower threshold and padding help preserve quieter voice chat.
                var vadStarted = Stopwatch.GetTimestamp();
                var speechRegions = _vad!.GetSpeechTimestamps(
                    samples,
                    threshold: 0.35f,
                    min_speech_duration_ms: 250,
                    min_silence_duration_ms: 300,
                    speech_pad_ms: 200);

                var speechSamples = VadHelper.GetSpeechSamples(samples, speechRegions).ToArray();
                PerformanceLog.Write("VAD", $"ms={Stopwatch.GetElapsedTime(vadStarted).TotalMilliseconds:F1};speechSamples={speechSamples.Length}");
                if (speechSamples.Length < 4000)
                    continue;

                // base.en and fixed English decoding avoid a separate language-detection pass.
                using var wavStream = CreateWavStream(speechSamples);
                var whisperStarted = Stopwatch.GetTimestamp();
                await foreach (var result in _processor!.ProcessAsync(wavStream))
                {
                    var text = result.Text?.Trim();
                    if (ShouldIgnoreTranscription(text))
                        continue;

                    TextRecognized?.Invoke(text!, true);
                }
                PerformanceLog.Write("Whisper", $"ms={Stopwatch.GetElapsedTime(whisperStarted).TotalMilliseconds:F1};totalMs={Stopwatch.GetElapsedTime(recognitionStarted).TotalMilliseconds:F1}");
            }
            catch (Exception ex)
            {
                // Keep the worker alive, but surface the reason instead of silently hiding it.
                RecognitionError?.Invoke(ex.Message);
            }
        }
    }

    private static bool ShouldIgnoreTranscription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        // Whisper may emit non-verbal sound labels such as [Music] or [Applause].
        // Remove these annotations even when they appear beside actual spoken words.
        var withoutAnnotations = Regex.Replace(
            text,
            @"\s*[\[(](?=[^\])]*(?:\bmusic\b|\bapplause\b|\bcheering\b|\blaughter\b|\blaughs?\b|\blaughing\b|\bchuckles?\b|\bchuckling\b|\bchunkles?\b|\bchunkling\b|\bgiggles?\b|\bsnickers?\b|\bsighs?\b|\bcoughs?\b|\bcoughing\b|\bsnoring\b|\bscreams?\b|\bscreaming\b|\bcries\b|\bcrying\b|\bsobbing\b|\bgasps?\b|\bbreathing\b|\bsinging\b|\binstrumental\b|\bsilence\b|\bnoise\b|\bsound effects?\b|\bdoor creaks?\b|\bgunshots?\b|\bfootsteps\b|\bwind\b|\bthunder\b|\bbeeping\b|\bstatic\b|\binaudible\b|\bunintelligible\b|\bforeign language\b|\bspeaking in foreign language\b|\bspeaking another language\b|\bspeaking a foreign language\b|\bspeaking foreign language\b|\bforeign speech\b|\bnon[- ]english speech\b|\bblank[_\s-]*audio\b|\bcrosstalk\b|\boverlapping speech\b))[^\])]*[\])]\s*",
            " ",
            RegexOptions.IgnoreCase);

        var normalized = withoutAnnotations.Trim().Trim('[', ']', ' ', '\t', '.', '!', '?', '-', '_');
        return normalized.Length == 0
               || normalized.Equals("BLANK AUDIO", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("SILENCE", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("NO SPEECH", StringComparison.OrdinalIgnoreCase);
    }

    private static MemoryStream CreateWavStream(float[] samples)
    {
        // Whisper's WAV reader expects standard integer PCM, not IEEE float WAV.
        // Convert normalized float samples to mono, 16 kHz, signed 16-bit PCM.
        const int sampleRate = 16000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const short blockAlign = channels * (bitsPerSample / 8);
        const int byteRate = sampleRate * blockAlign;
        var dataLength = samples.Length * (bitsPerSample / 8);

        var stream = new MemoryStream(44 + dataLength);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);

        foreach (var sample in samples)
        {
            var clamped = Math.Clamp(sample, -1.0f, 1.0f);
            var pcm = (short)Math.Round(clamped * (clamped < 0 ? 32768.0 : 32767.0));
            writer.Write(pcm);
        }

        writer.Flush();
        stream.Position = 0;
        return stream;
    }

    public async ValueTask DisposeAsync()
    {
        _audioQueue.Writer.TryComplete();
        if (_worker is not null)
        {
            try { await _worker; } catch { }
        }
        _processor?.Dispose();
        _factory?.Dispose();
        _vad?.Dispose();
        _initializeLock.Dispose();
    }
}
