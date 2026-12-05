using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RobRunTranslator;

public sealed class AudioCaptureController
{
    private WasapiRecorder? _recorder;
    private long _packetCount;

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
            if (buffer.IsEmpty)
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
