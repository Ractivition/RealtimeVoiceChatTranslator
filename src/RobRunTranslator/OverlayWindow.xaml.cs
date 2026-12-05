using System.Windows;
using System.Windows.Input;

namespace RobRunTranslator;

public partial class OverlayWindow : Window
{
    public OverlayWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Left = Math.Max(0, (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2);
            Top = Math.Max(0, SystemParameters.PrimaryScreenHeight - ActualHeight - 90);
        };
    }

    private void OverlayBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); }
            catch (InvalidOperationException) { /* Ignore an interrupted drag. */ }
        }
    }

    public void SetSubtitle(string english, string japanese)
    {
        EnglishSubtitleText.Text = english;
        JapaneseSubtitleText.Text = japanese;
    }

    public void SetTranslation(string japanese) => JapaneseSubtitleText.Text = japanese;
}