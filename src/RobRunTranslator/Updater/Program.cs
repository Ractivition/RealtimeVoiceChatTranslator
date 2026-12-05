using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Windows.Forms;

internal static class Program
{
    private static readonly string LogPath = Environment.GetEnvironmentVariable("RVT_UPDATE_LOG_PATH")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RealtimeVoiceChatTranslator", "Logs", $"updater-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");

    private static readonly object LogLock = new();

    private static void Log(string message)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            lock (LogLock)
                File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {message}{Environment.NewLine}");
        }
        catch { /* Logging must never interrupt the update. */ }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Log($"Updater started. PID={Environment.ProcessId}; ArgsCount={args.Length}; Log={LogPath}");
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
                Path.GetFullPath(args[4]),
                Path.GetFullPath(AppContext.BaseDirectory));
            Log("Updater completed successfully.");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"FATAL: {ex}");
            MessageBox.Show(
                $"アップデートに失敗しました。元のファイルに復旧を試みています。\n\n{ex.Message}",
                "リアルタイムボイスチャット翻訳 - 更新エラー",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void ApplyUpdate(
        string appDirectory,
        string packagePath,
        int processId,
        string executablePath,
        string launcherWorkDirectory)
    {
        appDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        executablePath = Path.GetFullPath(executablePath);
        var expectedExecutable = Path.GetFullPath(Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe"));

        Log($"Target app directory: {appDirectory}");
        Log($"Target executable: {executablePath}");
        Log($"Package: {packagePath}");
        Log($"Waiting for main process PID={processId}");
        if (!string.Equals(executablePath, expectedExecutable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新対象EXEがインストール先フォルダと一致しません。");
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("更新パッケージが見つかりません。", packagePath);

        if (File.Exists(executablePath))
            Log($"Installed version before update: {FileVersionInfo.GetVersionInfo(executablePath).FileVersion}");
        WaitForApplicationExit(processId);
        Log("Main application process has exited.");

        var workRoot = Path.Combine(Path.GetTempPath(), "RealtimeVoiceChatTranslator", Guid.NewGuid().ToString("N"));
        var extractedDirectory = Path.Combine(workRoot, "new");
        var backupDirectory = Path.Combine(workRoot, "backup");
        Directory.CreateDirectory(extractedDirectory);
        Directory.CreateDirectory(backupDirectory);
        Log($"Staging directory: {extractedDirectory}");
        Log($"Backup directory: {backupDirectory}");

        var updateStarted = false;
        var preserveRecoveryFiles = false;
        var launchSucceeded = false;
        try
        {
            Log("Extracting update package...");
            ExtractSafely(packagePath, extractedDirectory);
            Log($"Package extracted. File count={Directory.EnumerateFiles(extractedDirectory, "*", SearchOption.AllDirectories).Count()}");
            var stagedExecutable = Path.Combine(extractedDirectory, "RealtimeVoiceChatTranslator.exe");
            if (!File.Exists(stagedExecutable)
                || !File.Exists(Path.Combine(extractedDirectory, "app", "RealtimeVoiceChatUpdater.exe")))
                throw new InvalidDataException("更新パッケージにアプリ本体またはUpdaterが含まれていません。");

            var stagedVersionText = FileVersionInfo.GetVersionInfo(stagedExecutable).FileVersion;
            if (!Version.TryParse(stagedVersionText, out var expectedVersion))
                throw new InvalidDataException("更新パッケージ内のアプリのバージョンを取得できません。");
            VerifyVersion(stagedExecutable, expectedVersion, "更新パッケージ内");
            Log($"Staged executable version: {expectedVersion}; size={new FileInfo(stagedExecutable).Length}; SHA256={GetSha256(stagedExecutable)}");

            // Keep a complete rollback copy before changing any installed file.
            Log("Creating rollback backup...");
            CopyTree(appDirectory, backupDirectory, preserveUserData: false);
            Log($"Backup completed. File count={Directory.EnumerateFiles(backupDirectory, "*", SearchOption.AllDirectories).Count()}");
            updateStarted = true;

            // Copy every packaged file with retry + SHA-256 verification.
            Log("Copying staged files into the target application directory...");
            CopyTreeVerified(extractedDirectory, appDirectory);
            Log("All staged files copied and individually SHA-256 verified.");

            var installedExecutable = Path.Combine(appDirectory, "RealtimeVoiceChatTranslator.exe");
            VerifyVersion(installedExecutable, expectedVersion, "インストール先");
            Log($"Installed executable version after copy: {FileVersionInfo.GetVersionInfo(installedExecutable).FileVersion}");
            Log($"Installed executable SHA256: {GetSha256(installedExecutable)}");
            VerifySameFile(stagedExecutable, installedExecutable);
            Log("SUCCESS: Installed EXE matches staged EXE byte-for-byte (SHA-256).");

            // Do not launch until the installed executable is verified.
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = installedExecutable,
                WorkingDirectory = appDirectory,
                UseShellExecute = true
            });
            if (started is null)
                throw new InvalidOperationException("更新後のアプリを起動できませんでした。");

            launchSucceeded = true;
            Log($"Updated application launched. PID={started.Id}; Executable={installedExecutable}");
        }
        catch (Exception ex)
        {
            Log($"UPDATE FAILED: {ex}");
            if (updateStarted)
            {
                Log("Starting rollback from backup...");
                try
                {
                    DeleteFilesExceptUserData(appDirectory);
                    CopyTree(backupDirectory, appDirectory, preserveUserData: false);
                    Log("Rollback copy completed.");
                }
                catch (Exception rollbackException)
                {
                    Log($"ROLLBACK FAILED: {rollbackException}");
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
                try { Directory.Delete(workRoot, recursive: true); Log($"Removed staging directory: {workRoot}"); }
                catch (Exception ex) { Log($"Could not remove staging directory {workRoot}: {ex.Message}"); }
            }
            else
            {
                Log($"Recovery files preserved at: {workRoot}");
            }
            Log($"Update routine ended. LaunchSucceeded={launchSucceeded}");

            // This updater is itself running from launcherWorkDirectory, so a detached
            // cleanup process removes it only after this process exits. Also clean up on failure.
            ScheduleDirectoryCleanup(launcherWorkDirectory);
        }
    }

    private static void WaitForApplicationExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(120_000))
                throw new TimeoutException("アプリの終了を待機しましたが、終了を確認できませんでした。");
            Log($"Main process PID={processId} exited. ExitCode={process.ExitCode}");
        }
        catch (ArgumentException)
        {
            Log($"Main process PID={processId} was already exited.");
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
                Log($"Copied + SHA-256 verified: {Path.GetFileName(destination)}");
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

            Log($"Copy retry {attempt}/10 failed: {destination}; {lastException?.Message}");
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
        var command = $"timeout /t 3 /nobreak >nul & rmdir /s /q \"{directory}\"";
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