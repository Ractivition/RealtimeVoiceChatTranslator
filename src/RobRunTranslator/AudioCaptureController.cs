using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RobRunTranslator;

public sealed class AudioCaptureController
{
    private WasapiRecorder? _recorder;
    private long _packetCount;
    private int? _targetProcessId;
    private int _stopInProgress;
    private long _lastPacketUtcTicks;
    private int _hasAudibleAudio;
    private readonly object _audioLock = new();
    private readonly List<float> _segmentSamples = new();
    private readonly List<float> _preRollSamples = new();
    private int _silenceSamples;
    private bool _hasSpeech;

    private const int SampleRate = 16000;
    private const int SilenceEndSamples = SampleRate * 3 / 10;
    private const int PreRollSamples = SampleRate / 5;
    private const int MaxSegmentSamples = SampleRate * 6;
    private const float AudibleRmsThreshold = 0.0005f;

    public bool IsRunning => _recorder is not null;
    public long PacketCount => Interlocked.Read(ref _packetCount);
    public long LastPacketUtcTicks => Interlocked.Read(ref _lastPacketUtcTicks);
    public bool HasAudibleAudio => Volatile.Read(ref _hasAudibleAudio) != 0;
    public int? TargetProcessId => _targetProcessId;
    public event Action<float[]>? AudioSegmentAvailable;

    public async Task StartAsync(int processId, Action<long> packetReceived)
    {
        if (_recorder is not null)
            throw new InvalidOperationException("Audio capture is already running.");

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("プロセス単位の音声取得にはWindows 10 version 2004以降が必要です。");

        using var process = System.Diagnostics.Process.GetProcessById(processId);
        if (process.HasExited)
            throw new InvalidOperationException("選択したプロセスは既に終了しています。");

        Interlocked.Exchange(ref _packetCount, 0);
        Interlocked.Exchange(ref _lastPacketUtcTicks, 0);
        Volatile.Write(ref _hasAudibleAudio, 0);
        _targetProcessId = processId;
        lock (_audioLock)
        {
            _segmentSamples.Clear();
            _preRollSamples.Clear();
            _silenceSamples = 0;
            _hasSpeech = false;
        }

        WasapiRecorder? recorder = null;
        try
        {
            recorder = await new WasapiRecorderBuilder()
                .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
                .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1))
                .BuildAsync();

            recorder.DataAvailable += (buffer, flags, _, _) =>
            {
                if (buffer.IsEmpty)
                    return;

                // WASAPI may mark a buffer as Silent. It still represents elapsed audio
                // time, so convert it to zero samples instead of dropping it; otherwise
                // silence never advances the segment-finalization counter.
                var isSilent = (flags & AudioClientBufferFlags.Silent) != 0;
                var sampleCount = buffer.Length / sizeof(float);
                if (sampleCount == 0) return;
                ReadOnlySpan<float> samples = isSilent ? ReadOnlySpan<float>.Empty : MemoryMarshal.Cast<byte, float>(buffer);
                double sumSquares = 0;
                var validSamples = 0;
                foreach (var sample in samples)
                {
                    if (!float.IsFinite(sample)) continue;
                    sumSquares += sample * sample;
                    validSamples++;
                }
                var rms = validSamples == 0 ? 0 : Math.Sqrt(sumSquares / validSamples);
                Interlocked.Increment(ref _packetCount);
                Interlocked.Exchange(ref _lastPacketUtcTicks, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _hasAudibleAudio, rms >= AudibleRmsThreshold ? 1 : 0);
                var count = Interlocked.Read(ref _packetCount);
                if (count == 1 || count % 20 == 0)
                    packetReceived(count);

                float[]? completedSegment = null;
                lock (_audioLock)
                {
                    if (rms >= AudibleRmsThreshold)
                    {
                        if (!_hasSpeech && _preRollSamples.Count > 0)
                            AppendFiniteSamples(_preRollSamples.ToArray());
                        _preRollSamples.Clear();
                        _hasSpeech = true;
                        _silenceSamples = 0;
                        AppendFiniteSamples(samples);
                    }
                    else if (_hasSpeech)
                    {
                        _silenceSamples += sampleCount;
                        // Keep a short tail of silence to preserve the end of words.
                        if (_silenceSamples <= SampleRate / 5)
                            AppendFiniteSamples(samples);
                    }
                    else
                    {
                        StorePreRollSamples(samples);
                    }

                    if (_hasSpeech && (_silenceSamples >= SilenceEndSamples ||
                                       _segmentSamples.Count >= MaxSegmentSamples))
                    {
                        completedSegment = TakeSegment();
                    }
                }

                if (completedSegment is not null)
                    AudioSegmentAvailable?.Invoke(completedSegment);
            };

            recorder.StartRecording();
            _recorder = recorder;
        }
        catch
        {
            _targetProcessId = null;
            if (recorder is not null)
                await recorder.DisposeAsync();
            throw;
        }
    }

    private void StorePreRollSamples(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
            _preRollSamples.Add(float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f);
        if (_preRollSamples.Count > PreRollSamples)
            _preRollSamples.RemoveRange(0, _preRollSamples.Count - PreRollSamples);
    }

    private void AppendFiniteSamples(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
            _segmentSamples.Add(float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f);
    }

    private float[]? TakeSegment()
    {
        if (!_hasSpeech || _segmentSamples.Count < SampleRate / 2)
        {
            _segmentSamples.Clear();
            _preRollSamples.Clear();
            _silenceSamples = 0;
            _hasSpeech = false;
            return null;
        }

        var result = _segmentSamples.ToArray();
        _segmentSamples.Clear();
        _silenceSamples = 0;
        _hasSpeech = false;
        return result;
    }

    private void FlushPendingSegment()
    {
        float[]? segment;
        lock (_audioLock)
            segment = TakeSegment();

        if (segment is not null)
            AudioSegmentAvailable?.Invoke(segment);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopInProgress, 1) != 0)
            return;

        var recorder = _recorder;
        _recorder = null;
        _targetProcessId = null;

        try
        {
            if (recorder is null)
                return;

            try
            {
                recorder.StopRecording();
                FlushPendingSegment();
            }
            finally
            {
                await recorder.DisposeAsync();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _stopInProgress, 0);
        }
    }
}
