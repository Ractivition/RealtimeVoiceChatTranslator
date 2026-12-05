using System.Diagnostics;
using System.IO;

namespace RobRunTranslator;

internal static class TemporaryDirectoryCleanup
{
    public static void CleanupStaleOwnedTempDirectories()
    {
        Process[] appProcesses = [];
        Process[] updaterProcesses = [];
        try
        {
            appProcesses = Process.GetProcessesByName("RealtimeVoiceChatTranslator");
            updaterProcesses = Process.GetProcessesByName("RealtimeVoiceChatUpdater");

            // Do not touch shared TEMP directories while another app instance or
            // updater may still be using them.
            if (appProcesses.Length > 1)
                return;

            var temp = Path.GetFullPath(Path.GetTempPath());
            var appTempRoot = Path.Combine(temp, "RealtimeVoiceChatTranslator");
            if (updaterProcesses.Length == 0)
                DeleteGuidDirectories(appTempRoot);

            var extractionRoot = Path.Combine(temp, ".net", "RealtimeVoiceChatTranslator");
            DeleteOldExtractionDirectories(extractionRoot, AppContext.BaseDirectory);
        }
        catch
        {
            // Stale-file cleanup is best-effort.
        }
        finally
        {
            foreach (var process in appProcesses) process.Dispose();
            foreach (var process in updaterProcesses) process.Dispose();
        }
    }

    private static void DeleteGuidDirectories(string root)
    {
        if (!Directory.Exists(root))
            return;

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
                continue;
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch { }
    }

    private static void DeleteOldExtractionDirectories(string root, string currentDirectory)
    {
        if (!Directory.Exists(root))
            return;

        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDirectory));
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), current, StringComparison.OrdinalIgnoreCase))
                continue;
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch { }
    }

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
