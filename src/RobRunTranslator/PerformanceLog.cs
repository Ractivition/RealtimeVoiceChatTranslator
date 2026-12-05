using System.IO;
using System.Threading.Channels;

namespace RobRunTranslator;

/// <summary>
/// Writes timing diagnostics on a background thread so logging never blocks audio capture.
/// </summary>
public static class PerformanceLog
{
    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private static readonly Task WriterTask = Task.Run(WriteLoopAsync);

    public static void Write(string stage, string details = "")
    {
        Queue.Writer.TryWrite($"{DateTimeOffset.Now:O}\t{stage}\t{details}");
    }

    public static async Task FlushAsync()
    {
        Queue.Writer.TryComplete();
        try { await WriterTask; } catch { }
    }

    private static async Task WriteLoopAsync()
    {
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "Logs");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "performance.log");
            await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var writer = new StreamWriter(stream);
            await foreach (var line in Queue.Reader.ReadAllAsync())
                await writer.WriteLineAsync(line);
            await writer.FlushAsync();
        }
        catch
        {
            // Diagnostics must never interrupt app functionality.
        }
    }
}
