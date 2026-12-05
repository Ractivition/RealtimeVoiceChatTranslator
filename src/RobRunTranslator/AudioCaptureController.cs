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

    private const float AudibleRmsThreshold = 0.0005f;

    public bool IsRunning => _recorder is not null;
    public long PacketCount => Interlocked.Read(ref _packetCount);
    public int? TargetProcessId => _targetProcessId;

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
        _targetProcessId = processId;

        WasapiRecorder? recorder = null;
        try
        {
            recorder = await new WasapiRecorderBuilder()
                .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
                .BuildAsync();

            recorder.DataAvailable += (buffer, flags, _, _) =>
            {
                if (buffer.IsEmpty || (flags & AudioClientBufferFlags.Silent) != 0)
                    return;

                var samples = MemoryMarshal.Cast<byte, float>(buffer);
                if (samples.IsEmpty)
                    return;

                double sumSquares = 0;
                var validSamples = 0;
                foreach (var sample in samples)
                {
                    if (!float.IsFinite(sample))
                        continue;

                    sumSquares += sample * sample;
                    validSamples++;
                }

                if (validSamples == 0)
                    return;

                var rms = Math.Sqrt(sumSquares / validSamples);
                if (rms < AudibleRmsThreshold)
                    return;

                var count = Interlocked.Increment(ref _packetCount);
                if (count == 1 || count % 20 == 0)
                    packetReceived(count);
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
