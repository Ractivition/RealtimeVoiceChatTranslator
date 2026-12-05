using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RobRunTranslator;

public sealed class AudioCaptureController
{
    private WasapiRecorder? _recorder;
    private long _packetCount;

    // Process loopback defaults to 44.1 kHz stereo IEEE float.
    // Ignore silent buffers and near-digital-silence so the UI reflects actual audio.
    private const float AudibleRmsThreshold = 0.0005f;

    public bool IsRunning => _recorder is not null;
    public long PacketCount => Interlocked.Read(ref _packetCount);

    public async Task StartAsync(int processId, Action<long> packetReceived)
    {
        if (_recorder is not null)
            throw new InvalidOperationException("Audio capture is already running.");

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("プロセス単位の音声取得にはWindows 10 version 2004以降が必要です。");

        Interlocked.Exchange(ref _packetCount, 0);

        var recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .BuildAsync();

        recorder.DataAvailable += (buffer, flags, _, _) =>
        {
            if (buffer.IsEmpty || (flags & AudioClientBufferFlags.Silent) != 0)
                return;

            // The process-loopback default format is IEEE float. Measure its RMS
            // level so silent/near-silent packets are not mistaken for game audio.
            var samples = MemoryMarshal.Cast<byte, float>(buffer);
            if (samples.IsEmpty)
                return;

            double sumSquares = 0;
            foreach (var sample in samples)
            {
                if (!float.IsFinite(sample))
                    continue;

                sumSquares += sample * sample;
            }

            var rms = Math.Sqrt(sumSquares / samples.Length);
            if (rms < AudibleRmsThreshold)
                return;

            var count = Interlocked.Increment(ref _packetCount);
            if (count == 1 || count % 20 == 0)
                packetReceived(count);
        };

        _recorder = recorder;
        recorder.StartRecording();
    }

    public async Task StopAsync()
    {
        var recorder = _recorder;
        _recorder = null;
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
}
