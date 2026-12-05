using System.Windows;

namespace RobRunTranslator;

public partial class MainWindow : Window
{
    private OverlayWindow? _overlay;

    public MainWindow()
    {
        InitializeComponent();
    }

    private void OverlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is null || !_overlay.IsVisible)
        {
            _overlay = new OverlayWindow();
            _overlay.Show();
            OverlayButton.Content = "字幕を隠す";
            StatusText.Text = "オーバーレイ表示中 — 音声入力機能は未実装です";
            return;
        }

        _overlay.Hide();
        OverlayButton.Content = "字幕を表示";
        StatusText.Text = "オーバーレイを非表示にしました";
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        _overlay?.Close();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _overlay?.Close();
        base.OnClosed(e);
    }
}
