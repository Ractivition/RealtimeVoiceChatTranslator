using System.IO;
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

    public event Action<string>? TextRecognized;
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

            var modelDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RobRunTranslator", "Models");
            Directory.CreateDirectory(modelDirectory);
            var modelPath = Path.Combine(modelDirectory, "ggml-base.bin");

            if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 50_000_000)
            {
                status?.Invoke("音声認識モデルをダウンロードしています（初回のみ・約150MB）…");
                var temporaryPath = modelPath + ".download";
                try
                {
                    using var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.Base);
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
            _processor = _factory.CreateBuilder()
                .WithLanguage("en")
                .Build();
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
            try
            {
                // Detect likely speech regions in the mixed game audio.
                // A lower threshold and padding help preserve quieter voice chat.
                var speechRegions = _vad!.GetSpeechTimestamps(
                    samples,
                    threshold: 0.35f,
                    min_speech_duration_ms: 250,
                    min_silence_duration_ms: 450,
                    speech_pad_ms: 200);

                var speechSamples = VadHelper.GetSpeechSamples(samples, speechRegions).ToArray();
                if (speechSamples.Length < 4000)
                    continue;

                var wavBytes = CreateWav(speechSamples);
                await using var wavStream = new MemoryStream(wavBytes, writable: false);
                await foreach (var result in _processor!.ProcessAsync(wavStream))
                {
                    var text = result.Text?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                        TextRecognized?.Invoke(text);
                }
            }
            catch (Exception ex)
            {
                // Keep the worker alive, but surface the reason instead of silently hiding it.
                RecognitionError?.Invoke(ex.Message);
            }
        }
    }

    private static byte[] CreateWav(float[] samples)
    {
        using var stream = new MemoryStream();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1);
        using (var writer = new WaveFileWriter(stream, format))
            writer.WriteSamples(samples, 0, samples.Length);
        return stream.ToArray();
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
