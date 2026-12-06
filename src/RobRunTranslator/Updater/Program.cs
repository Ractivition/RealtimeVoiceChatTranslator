using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int NativeMessageBox(IntPtr windowHandle, string text, string caption, uint type);

    private static void ShowError(string message) =>
        NativeMessageBox(IntPtr.Zero, message, "リアルタイムボイスチャット翻訳 - 更新エラー", 0x10);
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // Keep the updater command-line contract at five arguments so it remains
            // compatible with already-published packages. The target version is read
            // from the staged executable, and this updater's own folder is its base directory.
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
            ShowError(
                $"アップデートに失敗しました。元のファイルに復旧を試みています。\n\n{ex.Message}");
            return 1;
        }
        finally
        {
            // The downloaded ZIP and updater executable live beside the package path.
            // They must remain until this process exits, then the entire private
            // launcher directory can be removed.
            if (args.Length == 5 && args[0] == "--apply")
            {
                try
                {
                    var packagePath = Path.GetFullPath(args[2]);
                    var launcherDirectory = Path.GetDirectoryName(packagePath);
                    var ownedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator"));
                    if (!string.IsNullOrEmpty(launcherDirectory)
                        && string.Equals(Directory.GetParent(launcherDirectory)?.FullName, ownedRoot, StringComparison.OrdinalIgnoreCase))
                        ScheduleDirectoryCleanup(launcherDirectory);
                }
                catch
                {
                    // Never let cleanup interfere with update completion or rollback.
                }
            }
        }
    }

    private static void ApplyUpdate(
        string appDirectory,
        string packagePath,
        int processId,
        string executablePath)
    {
        appDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        executablePath = Path.GetFullPath(executablePath);
        var expectedExecutable = Path.GetFullPath(Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe"));
        if (!string.Equals(executablePath, expectedExecutable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新対象EXEがインストール先フォルダと一致しません。");
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("更新パッケージが見つかりません。", packagePath);

        if (File.Exists(executablePath))
            WaitForApplicationExit(processId);

        var workRoot = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        var extractedDirectory = Path.Combine(workRoot, "new");
        var backupDirectory = Path.Combine(workRoot, "backup");

        var updateStarted = false;
        var preserveRecoveryFiles = false;
        try
        {
            Directory.CreateDirectory(extractedDirectory);
            Directory.CreateDirectory(backupDirectory);
            ExtractSafely(packagePath, extractedDirectory);
            var stagedExecutable = Path.Combine(extractedDirectory, "App", "RealtimeVoiceChatTranslator.exe");
            var stagedLauncher = Path.Combine(extractedDirectory, "RealtimeVoiceChatTranslator.exe");
            if (!File.Exists(stagedLauncher)
                || !File.Exists(stagedExecutable)
                || !File.Exists(Path.Combine(extractedDirectory, "App", "Updater", "RealtimeVoiceChatUpdater.exe")))
                throw new InvalidDataException("更新パッケージにランチャー、アプリ本体、またはUpdaterが含まれていません。");

            var stagedVersionText = FileVersionInfo.GetVersionInfo(stagedExecutable).FileVersion;
            if (!Version.TryParse(stagedVersionText, out var expectedVersion))
                throw new InvalidDataException("更新パッケージ内のアプリのバージョンを取得できません。");
            VerifyVersion(stagedExecutable, expectedVersion, "更新パッケージ内");

            // Keep a complete rollback copy before changing any installed file.
            CopyTree(appDirectory, backupDirectory, preserveUserData: false);
            updateStarted = true;

            // Remove obsolete application binaries first, while preserving downloaded models
            // and user settings. This also removes legacy DLLs from the installation root.
            DeleteFilesExceptUserData(appDirectory);

            // Copy every packaged file with retry + SHA-256 verification.
            CopyTreeVerified(extractedDirectory, appDirectory);

            var installedLauncher = Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe");
            var installedExecutable = Path.Combine(appDirectory, "App", "RealtimeVoiceChatTranslator.exe");
            VerifyVersion(installedExecutable, expectedVersion, "インストール先");
            VerifySameFile(stagedExecutable, installedExecutable);
            VerifySameFile(stagedLauncher, installedLauncher);

            // Do not launch until both the installed app and root launcher are verified.
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = installedLauncher,
                WorkingDirectory = appDirectory,
                UseShellExecute = true
            });
            if (started is null)
                throw new InvalidOperationException("更新後のアプリを起動できませんでした。");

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
                    throw new AggregateException(
                        $"更新と復旧の両方に失敗しました。バックアップは {backupDirectory} に残しています。",
                        rollbackException);
                }
            }
            throw;
        }
        finally
        {
            if (!preserveRecoveryFiles)
            {
                try
                {
                    if (Directory.Exists(workRoot))
                        Directory.Delete(workRoot, recursive: true);

                    // Remove the shared TEMP parent only when no other update is using it.
                    var tempParent = Directory.GetParent(workRoot)?.FullName;
                    if (!string.IsNullOrEmpty(tempParent) && Directory.Exists(tempParent)
                        && !Directory.EnumerateFileSystemEntries(tempParent).Any())
                        Directory.Delete(tempParent);
                }
                catch { }
            }
        }
    }

    private static void WaitForApplicationExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(120_000))
                throw new TimeoutException("アプリの終了を待機しましたが、終了を確認できませんでした。");
        }
        catch (ArgumentException)
        {
        }
    }

    private static void VerifyVersion(string executablePath, Version expectedVersion, string label)
    {
        var fileVersionText = FileVersionInfo.GetVersionInfo(executablePath).FileVersion;
        if (!Version.TryParse(fileVersionText, out var actualVersion)
            || actualVersion.Major != expectedVersion.Major
            || actualVersion.Minor != expectedVersion.Minor
            || actualVersion.Build != expectedVersion.Build)
        {
            throw new InvalidDataException(
                $"{label}のバージョンが一致しません。期待値: {expectedVersion} / 実際: {fileVersionText ?? "不明"}");
        }
    }

    private static string GetSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void VerifySameFile(string source, string destination)
    {
        using var sourceStream = File.OpenRead(source);
        using var destinationStream = File.OpenRead(destination);
        var sourceHash = SHA256.HashData(sourceStream);
        var destinationHash = SHA256.HashData(destinationStream);
        if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
            throw new IOException("インストール先EXEと更新パッケージ内EXEのSHA-256が一致しません。");
    }

    private static void CopyTreeVerified(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (IsUserData(relative))
                continue;

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyFileWithRetry(file, target);
        }
    }

    private static void CopyFileWithRetry(string source, string destination)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                File.Copy(source, destination, overwrite: true);
                using var sourceStream = File.OpenRead(source);
                using var destinationStream = File.OpenRead(destination);
                var sourceHash = SHA256.HashData(sourceStream);
                var destinationHash = SHA256.HashData(destinationStream);
                if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                    throw new IOException($"コピー後の検証に失敗しました: {destination}");
                return;
            }
            catch (IOException ex)
            {
                lastException = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastException = ex;
            }
            Thread.Sleep(500);
        }

        throw new IOException($"ファイルを上書きできませんでした: {destination}", lastException);
    }

    private static void ScheduleDirectoryCleanup(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        // The updater executable is running from this directory. A detached cmd process
        // removes it after this updater has exited and Windows releases the executable.
        var parent = Directory.GetParent(directory)?.FullName;
        var command = $"timeout /t 3 /nobreak >nul & rmdir /s /q \"{directory}\"";
        if (!string.IsNullOrEmpty(parent))
            command += $" & rmdir \"{parent}\" 2>nul";
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = "/c " + command,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
            // Cleanup is best-effort and must never invalidate an otherwise successful update.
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