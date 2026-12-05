using System.IO;

namespace RobRunTranslator;

/// <summary>
/// Resolves the portable installation layout without relying on the current working directory.
/// The native launcher lives in the installation root; the managed application lives in App/.
/// </summary>
internal static class InstallPaths
{
    public static string ApplicationDirectory
    {
        get
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath))
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(processPath));
                if (!string.IsNullOrWhiteSpace(directory))
                    return directory;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        }
    }

    public static string InstallDirectory
    {
        get
        {
            var appDirectory = ApplicationDirectory;
            var directoryInfo = new DirectoryInfo(appDirectory);
            if (string.Equals(directoryInfo.Name, "App", StringComparison.OrdinalIgnoreCase)
                && directoryInfo.Parent is not null)
                return directoryInfo.Parent.FullName;

            // Backward-compatible fallback for an older flat installation.
            return appDirectory;
        }
    }
}
