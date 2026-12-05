using System.Diagnostics;
using System.IO.Compression;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 5 || args[0] != "--apply")
                throw new ArgumentException("更新プログラムの起動引数が正しくありません。");

            ApplyUpdate(
                Path.GetFullPath(args[1]),
                Path.GetFullPath(args[2]),
                int.Parse(args[3]),
                Path.GetFullPath(args[4]));
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"アップデートに失敗しました。元のファイルに復旧を試みています。\n\n{ex.Message}",
                "リアルタイムボイスチャット翻訳 - 更新エラー",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void ApplyUpdate(string appDirectory, string packagePath, int processId, string executablePath)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("更新パッケージが見つかりません。", packagePath);

        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(120_000))
                throw new TimeoutException("アプリの終了を待機しましたが、終了を確認できませんでした。");
        }
        catch (ArgumentException)
        {
            // The application has already exited.
        }

        var workRoot = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        var extractedDirectory = Path.Combine(workRoot, "new");
        var backupDirectory = Path.Combine(workRoot, "backup");
        Directory.CreateDirectory(extractedDirectory);
        Directory.CreateDirectory(backupDirectory);

        var updateStarted = false;
        var preserveRecoveryFiles = false;
        try
        {
            ExtractSafely(packagePath, extractedDirectory);
            if (!File.Exists(Path.Combine(extractedDirectory, "RealtimeVoiceChatTranslator.exe"))
                || !File.Exists(Path.Combine(extractedDirectory, "app", "RealtimeVoiceChatUpdater.exe")))
                throw new InvalidDataException("更新パッケージにアプリ本体が含まれていません。");

            CopyTree(appDirectory, backupDirectory, preserveUserData: true);
            updateStarted = true;
            CopyTree(extractedDirectory, appDirectory, preserveUserData: true);

            if (!File.Exists(executablePath))
                throw new InvalidDataException("更新後のアプリ本体が見つかりません。");

            Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = appDirectory,
                UseShellExecute = true
            });
        }
        catch
        {
            if (updateStarted)
            {
                try
                {
                    DeleteFilesExceptUserData(appDirectory);
                    CopyTree(backupDirectory, appDirectory, preserveUserData: false);
                }
                catch (Exception rollbackException)
                {
                    preserveRecoveryFiles = true;
                    throw new AggregateException($"更新と復旧の両方に失敗しました。バックアップは {backupDirectory} に残しています。", rollbackException);
                }
            }
            throw;
        }
        finally
        {
            if (!preserveRecoveryFiles)
            {
                try { Directory.Delete(workRoot, recursive: true); } catch { }
            }
        }
    }

    private static void ExtractSafely(string zipPath, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新パッケージに不正なファイルパスが含まれています。");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static void CopyTree(string source, string destination, bool preserveUserData)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (preserveUserData && IsUserData(relative))
                continue;

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void DeleteFilesExceptUserData(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file);
            if (!IsUserData(relative))
                File.Delete(file);
        }
    }

    private static bool IsUserData(string relativePath)
    {
        var normalized = relativePath.Replace('/', '\\');
        return normalized.Equals("app\\overlay-settings.json", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("app\\Models\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("app\\Models", StringComparison.OrdinalIgnoreCase);
    }
}
