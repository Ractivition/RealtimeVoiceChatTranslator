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
    private Task? _translationInitialization;
    private long _subtitleSequence;
    private bool _isClosing;
    private bool _allowClose;
    private bool _settingsReady;
    private OverlaySettings _overlaySettings = new();

    public MainWindow()
    {
        InitializeComponent();
        _overlaySettings = LoadOverlaySettings();
        OpacitySlider.Value = _overlaySettings.OpacityPercent;
        _settingsReady = true;
        UpdateOverlaySettingLabels();
        _capture.AudioSegmentAvailable += samples => _speech.Enqueue(samples);
        _speech.TextRecognized += OnTextRecognized;
        _speech.RecognitionError += message => Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosing) StatusText.Text = $"音声認識エラー: {message}";
        }, DispatcherPriority.Background);
        RefreshProcesses();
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
            await updater.DownloadAndLaunchUpdaterAsync(release, AppContext.BaseDirectory, Environment.ProcessId);
            StatusText.Text = "更新を適用しています。アプリを終了します…";
            Close();
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                IsEnabled = true;
                StatusText.Text = "アップデート確認に失敗しました。通常どおり利用できます。";
                MessageBox.Show(
                    $"アップデートを開始できませんでした。現在のバージョンで起動を続けます。\n\n{ex.Message}",
                    "アップデート",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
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
            var path = Path.Combine(AppContext.BaseDirectory, "overlay-settings.json");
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
            var path = Path.Combine(AppContext.BaseDirectory, "overlay-settings.json");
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

        StatusText.Text = processes.Count == 0
            ? "対象アプリが見つかりません。アプリを起動してから再検索してください。"
            : $"{processes.Count} 個のプロセスが見つかりました。音声を取得するアプリを選択してください。";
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
            StatusText.Text = "先にゲームのプロセスを選択してください。";
            return;
        }

        try
        {
            CaptureButton.IsEnabled = false;
            ProcessCombo.IsEnabled = false;
            RefreshButton.IsEnabled = false;
            await _speech.InitializeAsync(message => StatusText.Text = message);
            StatusText.Text = $"{selected.Name} (PID {selected.Id}) の音声認識を開始しています…";
            await _capture.StartAsync(selected.Id, OnAudioPacket);
            CaptureButton.Content = "音声認識停止";
            StatusText.Text = $"取得対象: {selected.Name} (PID {selected.Id})。英語VCを待っています。";
            _translationInitialization ??= InitializeTranslationAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"音声認識を開始できませんでした: {ex.Message}";
            await _capture.StopAsync();
            ProcessCombo.IsEnabled = true;
            RefreshButton.IsEnabled = true;
        }
        finally { CaptureButton.IsEnabled = true; }
    }

    private async Task InitializeTranslationAsync()
    {
        try
        {
            await _translation.InitializeAsync(message => Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosing) StatusText.Text = message;
            }, DispatcherPriority.Background));
        }
        catch (Exception ex)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosing) StatusText.Text = $"翻訳エンジンエラー: {ex.Message}";
            }, DispatcherPriority.Background);
            throw;
        }
    }

    private void OnAudioPacket(long packetCount)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosing)
                PacketText.Text = $"取得対象PID: {_capture.TargetProcessId} / 音声パケット: {packetCount:N0}";
        }, DispatcherPriority.Background);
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
        PerformanceLog.Write("OriginalUiUpdated", $"sequence={sequence};characters={text.Length}");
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
            await _translationInitialization;
            var japanese = await _translation.TranslateAsync(english);
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosing) return;
                PerformanceLog.Write("JapaneseUiUpdated", $"sequence={sequence};characters={japanese.Length}");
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
            StatusText.Text = "音声認識を停止しました。別のPIDを選択できます。";
            PacketText.Text = "音声データ: 停止中";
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
            await PerformanceLog.FlushAsync();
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
        SaveOverlaySettings();
        IsEnabled = false;
        try { await CleanupAsync(); }
        catch { /* Continue shutting down even if an audio device fails during teardown. */ }
        finally
        {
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
