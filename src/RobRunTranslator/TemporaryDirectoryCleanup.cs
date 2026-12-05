using System.Diagnostics;
using System.IO;

namespace RobRunTranslator;

internal static class TemporaryDirectoryCleanup
{
    public static void ScheduleCurrentBundleExtractionCleanup()
    {
        try
        {
            var tempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), ".net"));
            var extractionDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var expectedParent = Path.Combine(tempRoot, "RealtimeVoiceChatTranslator");

            // Never delete arbitrary TEMP content or the installed application directory.
            if (!IsChildOf(extractionDirectory, expectedParent))
                return;

            ScheduleDirectoryCleanup(extractionDirectory, expectedParent);
        }
        catch
        {
            // Cleanup is best-effort and must not interrupt application shutdown.
        }
    }

    private static bool IsChildOf(string path, string parent)
    {
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return normalizedPath.StartsWith(normalizedParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Directory.GetParent(normalizedPath)?.FullName, normalizedParent, StringComparison.OrdinalIgnoreCase);
    }

    private static void ScheduleDirectoryCleanup(string directory, string parent)
    {
        if (!Directory.Exists(directory))
            return;

        var command = $"timeout /t 2 /nobreak >nul & rmdir /s /q \"{directory}\" & rmdir \"{parent}\" 2>nul";
        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = "/c " + command,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
