using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace RobRunTranslator;

public partial class MainWindow : Window
{
    private OverlayWindow? _overlay;
    private readonly AudioCaptureController _capture = new();
    private readonly SpeechRecognitionService _speech = new();
    private readonly TranslationService _translation = new();
    private Task<bool>? _translationInitialization;
    private string? _translationError;
    private long _subtitleSequence;
    private bool _isClosing;
    private bool _allowClose;
    private bool _settingsReady;
    private readonly DispatcherTimer _washingtonClockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _audioStatusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private OverlaySettings _overlaySettings = new();

    // AppContext.BaseDirectory points to .NET's temporary extraction folder
    // for single-file deployments. Use the actual EXE location for installed files.
    private static string GetInstallDirectory()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidOperationException("実行中のアプリ本体のパスを取得できません。安全のためアップデートを中止します。");

        var fullPath = Path.GetFullPath(executablePath);
        if (!string.Equals(Path.GetFileName(fullPath), "RealtimeVoiceChatTranslator.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"実行ファイル名が想定と異なります: {fullPath}");

        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("アプリのインストール先フォルダを取得できません。");
        var tempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), ".net"));
        if (fullPath.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("アプリが.NETの一時展開先から起動されています。実際のインストール先を特定できないためアップデートを中止します。");

        return directory;
    }

    public MainWindow()
    {
        InitializeComponent();
        TemporaryDirectoryCleanup.CleanupStaleOwnedTempDirectories();
        var version = typeof(MainWindow).Assembly.GetName().Version;
        VersionText.Text = $"v{version?.ToString(3) ?? "unknown"}";
        UpdateWashingtonTime();
        _washingtonClockTimer.Tick += (_, _) => UpdateWashingtonTime();
        _washingtonClockTimer.Start();
        _audioStatusTimer.Tick += (_, _) => UpdateAudioCaptureStatus();
        _audioStatusTimer.Start();
        _overlaySettings = LoadOverlaySettings();
        OpacitySlider.Value = _overlaySettings.OpacityPercent;
        _settingsReady = true;
        UpdateOverlaySettingLabels();
        _capture.AudioSegmentAvailable += samples => _speech.Enqueue(samples);
        _speech.TextRecognized += OnTextRecognized;
        _speech.RecognitionError += message => Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosing) SetStatus($"音声認識エラー: {message}", isError: true);
        }, DispatcherPriority.Background);
        RefreshProcesses();
    }

    private void UpdateWashingtonTime()
    {
        var washingtonZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        WashingtonTimeText.Text = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, washingtonZone)
            .ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var updater = new UpdateService();
            var release = await updater.CheckForUpdateAsync();
            if (release is null || _isClosing)
                return;

            var answer = MessageBox.Show(
                $"新しいバージョン {release.Tag} が公開されています。\n\n現在のバージョン: {typeof(MainWindow).Assembly.GetName().Version}\n新しいバージョン: {release.Version}\n\n今すぐ更新しますか？",
                "アップデートのお知らせ",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (answer != MessageBoxResult.Yes || _isClosing)
                return;

            IsEnabled = false;
            StatusText.Text = $"バージョン {release.Tag} をダウンロードしています…";
            await updater.DownloadAndLaunchUpdaterAsync(
                release,
                GetInstallDirectory(),
                Environment.ProcessId,
                message => Dispatcher.BeginInvoke(() =>
                {
                    if (!_isClosing)
                        StatusText.Text = message;
                }, DispatcherPriority.Background));
            StatusText.Text = "更新を適用しています。アプリを終了します…";
            Close();
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                IsEnabled = true;
                SetStatus($"アップデートに失敗しました: {ex.Message}", isError: true);
                MessageBox.Show(
                    $"アップデートを開始できませんでした。現在のバージョンで起動を続けます。\n\n詳細: {ex.Message}",
                    "アップデートエラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Close();

    private void OverlaySetting_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_settingsReady) return;

        _overlaySettings.OpacityPercent = (int)Math.Round(OpacitySlider.Value);
        UpdateOverlaySettingLabels();
        _overlay?.SetOpacity(_overlaySettings.OpacityPercent);
    }

    private void UpdateOverlaySettingLabels()
    {
        OpacityValueText.Text = $"{_overlaySettings.OpacityPercent}%";
    }

    private static OverlaySettings LoadOverlaySettings()
    {
        try
        {
            var path = Path.Combine(GetInstallDirectory(), "app", "overlay-settings.json");
            if (File.Exists(path))
                return JsonSerializer.Deserialize<OverlaySettings>(File.ReadAllText(path)) ?? new OverlaySettings();
        }
        catch { /* Use defaults if settings are missing or invalid. */ }

        return new OverlaySettings();
    }

    private void SaveOverlaySettings()
    {
        try
        {
            var path = Path.Combine(GetInstallDirectory(), "app", "overlay-settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(_overlaySettings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* Settings are optional; keep shutting down if the folder is read-only. */ }
    }
    private void RefreshProcesses_Click(object sender, RoutedEventArgs e) => RefreshProcesses();

    private void RefreshProcesses()
    {
        var selectedId = (ProcessCombo.SelectedItem as ProcessOption)?.Id;
        var processes = Process.GetProcesses()
            .Select(p =>
            {
                try { return new ProcessOption(p.Id, p.ProcessName, p.MainWindowTitle); }
                catch { return null; }
            })
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Title))
            .Cast<ProcessOption>()
            .OrderBy(p => p.Name)
            .ToList();

        ProcessCombo.ItemsSource = processes;
        if (selectedId.HasValue)
            ProcessCombo.SelectedItem = processes.FirstOrDefault(p => p.Id == selectedId.Value);
        if (ProcessCombo.SelectedIndex < 0 && processes.Count > 0)
            ProcessCombo.SelectedIndex = 0;

        SetStatus(processes.Count == 0
            ? "対象アプリが見つかりません。アプリを起動してから再検索してください。"
            : $"{processes.Count} 個のプロセスが見つかりました。音声を取得するアプリを選択してください。");
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capture.IsRunning)
        {
            await StopCaptureAsync();
            return;
        }
        if (ProcessCombo.SelectedItem is not ProcessOption selected)
        {
            SetStatus("先にゲームのプロセスを選択してください。");
            return;
        }

        try
        {
            CaptureButton.IsEnabled = false;
            ProcessCombo.IsEnabled = false;
            RefreshButton.IsEnabled = false;
            await _speech.InitializeAsync(message => SetStatus(message));
            SetStatus($"{selected.Name} (PID {selected.Id}) の音声認識を開始しています…");
            await _capture.StartAsync(selected.Id);
            AudioCaptureStatusText.Text = "音声データ: 受信待ち…";
            AudioCaptureStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(128, 199, 255));
            CaptureButton.Content = "音声認識停止";
            SetStatus($"取得対象: {selected.Name} (PID {selected.Id})。リアルタイム翻訳中...");
            // Retry translation initialization on the next start if the previous attempt failed.
            if (_translationInitialization is null
                || (_translationInitialization.IsCompletedSuccessfully && !_translationInitialization.Result))
            {
                _translationInitialization = InitializeTranslationAsync($"取得対象: {selected.Name} (PID {selected.Id})。リアルタイム翻訳中...");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"音声認識を開始できませんでした: {ex.Message}", isError: true);
            await _capture.StopAsync();
            ProcessCombo.IsEnabled = true;
            RefreshButton.IsEnabled = true;
        }
        finally { CaptureButton.IsEnabled = true; }
    }

    private async Task<bool> InitializeTranslationAsync(string readyStatus)
    {
        _translationError = null;
        SetStatus("翻訳エンジンを準備しています…");
        try
        {
            await _translation.InitializeAsync(message => Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosing && _translationError is null)
                    SetStatus(message);
            }, DispatcherPriority.Background));
            _translationError = null;
            SetStatus(readyStatus);
            return true;
        }
        catch (Exception ex)
        {
            _translationError = $"翻訳エンジンエラー: {ex.Message}";
            SetStatus(_translationError, isError: true);
            return false;
        }
    }

    private void SetStatus(string message, bool isError = false)
    {
        if (_isClosing) return;

        // Keep translation initialization failures visible until a retry succeeds.
        var displayMessage = _translationError ?? message;
        var displayError = _translationError is not null || isError;
        StatusText.Text = displayMessage;
        StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(
                displayError ? (byte)255 : (byte)243,
                displayError ? (byte)107 : (byte)244,
                displayError ? (byte)107 : (byte)246));
    }

    private void UpdateAudioCaptureStatus()
    {
        if (_isClosing || !_capture.IsRunning)
            return;

        var lastPacketTicks = _capture.LastPacketUtcTicks;
        string message;
        System.Windows.Media.Color color;
        if (lastPacketTicks == 0 || DateTime.UtcNow - new DateTime(lastPacketTicks, DateTimeKind.Utc) > TimeSpan.FromSeconds(2))
        {
            message = "音声データ: 未受信（対象アプリの音声出力を確認してください）";
            color = System.Windows.Media.Color.FromRgb(255, 107, 107);
        }
        else if (_capture.HasAudibleAudio)
        {
            message = "音声データ: 受信中（音量あり・ゲーム音等を含む）";
            color = System.Windows.Media.Color.FromRgb(101, 214, 166);
        }
        else
        {
            message = "音声データ: 受信中（無音または極小音量）";
            color = System.Windows.Media.Color.FromRgb(255, 196, 107);
        }

        AudioCaptureStatusText.Text = message;
        AudioCaptureStatusText.Foreground = new System.Windows.Media.SolidColorBrush(color);
    }

    private void OnTextRecognized(string text, bool isEnglish)
    {
        // Ignore non-English events and Whisper's blank-audio/silence placeholders.
        if (!isEnglish || string.IsNullOrWhiteSpace(text))
            return;

        var normalized = text.Trim().Trim('[', ']', ' ', '\t', '.', '!', '?', '-', '_');
        if (normalized.Equals("BLANK AUDIO", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SILENCE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NO SPEECH", StringComparison.OrdinalIgnoreCase))
            return;

        var sequence = Interlocked.Increment(ref _subtitleSequence);
        const string initialTranslation = "翻訳中…";
        // Show the recognized English immediately on the UI thread.
        // Do not wait for model initialization or Japanese translation.
        void DisplayOriginal()
        {
            if (_isClosing) return;
            RecognizedText.Text = text;
            TranslationText.Text = initialTranslation;
            _overlay?.AddSubtitle(sequence, text);
        }

        if (Dispatcher.CheckAccess())
            DisplayOriginal();
        else
            Dispatcher.Invoke(DisplayOriginal, DispatcherPriority.Normal);

        // Translation runs independently after the original subtitle is visible.
        _ = TranslateAndDisplayAsync(text, sequence);
    }

    private async Task TranslateAndDisplayAsync(string english, long sequence)
    {
        try
        {
            if (_translationInitialization is null) return;
            if (!await _translationInitialization)
                throw new InvalidOperationException("翻訳エンジンを初期化できませんでした。");
            var japanese = await _translation.TranslateAsync(english);
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosing) return;
                _overlay?.SetTranslation(sequence, japanese);
                if (sequence == Interlocked.Read(ref _subtitleSequence))
                    TranslationText.Text = japanese;
            }, DispatcherPriority.Background);
        }
        catch
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosing) return;
                _overlay?.SetTranslation(sequence, "翻訳できませんでした");
                if (sequence == Interlocked.Read(ref _subtitleSequence))
                    TranslationText.Text = "翻訳できませんでした";
            }, DispatcherPriority.Background);
        }
    }

    private async Task StopCaptureAsync()
    {
        CaptureButton.IsEnabled = false;
        try
        {
            await _capture.StopAsync();
            CaptureButton.Content = "音声認識開始";
            SetStatus("音声認識を停止しました。");
            AudioCaptureStatusText.Text = "音声データ: 停止中";
            AudioCaptureStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(137, 147, 163));
        }
        finally
        {
            ProcessCombo.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            CaptureButton.IsEnabled = true;
        }
    }

    private void OverlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is null || !_overlay.IsVisible)
        {
            _overlay = new OverlayWindow(_overlaySettings.OpacityPercent, _overlaySettings.Width, _overlaySettings.Height);
            _overlay.UserResized += (width, height) =>
            {
                _overlaySettings.Width = width;
                _overlaySettings.Height = height;
                UpdateOverlaySettingLabels();
            };
            _overlay.Show();
            if (!string.IsNullOrWhiteSpace(RecognizedText.Text))
                _overlay.AddSubtitle(Interlocked.Read(ref _subtitleSequence), RecognizedText.Text);
            return;
        }
        _overlay.Hide();
    }

    private async Task CleanupAsync()
    {
        try { await _capture.StopAsync(); }
        finally
        {
            await _speech.DisposeAsync();
            await _translation.DisposeAsync();
            _overlay?.Close();
            _overlay = null;
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_allowClose) { base.OnClosing(e); return; }
        e.Cancel = true;
        if (_isClosing) return;
        _isClosing = true;
        _washingtonClockTimer.Stop();
        _audioStatusTimer.Stop();
        SaveOverlaySettings();
        IsEnabled = false;
        try { await CleanupAsync(); }
        catch { /* Continue shutting down even if an audio device fails during teardown. */ }
        finally
        {
            // The single-file host extracts native/runtime files under TEMP\\.net.
            // Remove only this process's private extraction directory after the process exits.
            TemporaryDirectoryCleanup.ScheduleCurrentBundleExtractionCleanup();
            _allowClose = true;
            Application.Current.Shutdown();
        }
    }
}

public sealed record ProcessOption(int Id, string Name, string Title)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Title)
        ? $"{Name} (PID {Id})"
        : $"{Title} — {Name} (PID {Id})";
}

public sealed class OverlaySettings
{
    public int OpacityPercent { get; set; } = 60;
    public int Width { get; set; } = 1350;
    public int Height { get; set; } = 96;
}
