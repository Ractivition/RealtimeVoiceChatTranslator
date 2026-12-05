using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace RobRunTranslator;

public partial class MainWindow : Window
{
    private OverlayWindow? _overlay;
    private readonly AudioCaptureController _capture = new();

    public MainWindow()
    {
        InitializeComponent();
        RefreshProcesses();
    }

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e) => RefreshProcesses();

    private void RefreshProcesses()
    {
        var selectedId = (ProcessCombo.SelectedItem as ProcessOption)?.Id;
        var processes = Process.GetProcesses()
            .Select(p =>
            {
                try
                {
                    return new ProcessOption(p.Id, p.ProcessName, p.MainWindowTitle);
                }
                catch
                {
                    return null;
                }
            })
            .Where(p => p is not null && (!string.IsNullOrWhiteSpace(p.Title)
                                          || p.Name.Contains("rob", StringComparison.OrdinalIgnoreCase)))
            .Cast<ProcessOption>()
            .OrderByDescending(p => p.Name.Contains("rob", StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Name)
            .ToList();

        ProcessCombo.ItemsSource = processes;
        if (selectedId.HasValue)
            ProcessCombo.SelectedItem = processes.FirstOrDefault(p => p.Id == selectedId.Value);
        if (ProcessCombo.SelectedIndex < 0 && processes.Count > 0)
            ProcessCombo.SelectedIndex = 0;

        StatusText.Text = processes.Count == 0
            ? "ゲームが見つかりません。ROB RUNを起動してから再検索してください。"
            : $"{processes.Count} 個のプロセスが見つかりました。ROB RUN本体を選択してください。";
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
            StatusText.Text = $"{selected.Name} (PID {selected.Id}) の音声取得を開始しています…";
            await _capture.StartAsync(selected.Id, OnAudioPacket);
            CaptureButton.Content = "音声取得停止";
            StatusText.Text = "音声取得中。ゲーム内で音が鳴ると音声データを受信します。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"音声取得を開始できませんでした: {ex.Message}";
            await _capture.StopAsync();
        }
        finally
        {
            CaptureButton.IsEnabled = true;
        }
    }

    private void OnAudioPacket(long packetCount)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PacketText.Text = $"音声データ受信: {packetCount:N0} パケット";
        }, DispatcherPriority.Background);
    }

    private async Task StopCaptureAsync()
    {
        CaptureButton.IsEnabled = false;
        await _capture.StopAsync();
        CaptureButton.Content = "音声取得開始";
        StatusText.Text = "音声取得を停止しました。";
        CaptureButton.IsEnabled = true;
    }

    private void OverlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is null || !_overlay.IsVisible)
        {
            _overlay = new OverlayWindow();
            _overlay.Show();
            return;
        }
        _overlay.Hide();
    }

    private async void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        await _capture.StopAsync();
        _overlay?.Close();
        Close();
    }

    protected override async void OnClosed(EventArgs e)
    {
        await _capture.StopAsync();
        _overlay?.Close();
        base.OnClosed(e);
    }
}

public sealed record ProcessOption(int Id, string Name, string Title)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Title)
        ? $"{Name} (PID {Id})"
        : $"{Title} — {Name} (PID {Id})";
}
