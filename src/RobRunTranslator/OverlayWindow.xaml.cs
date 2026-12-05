using System.Windows;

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

    public void SetSubtitle(string english, string japanese)
    {
        EnglishSubtitleText.Text = english;
        JapaneseSubtitleText.Text = japanese;
    }

    public void SetTranslation(string japanese) => JapaneseSubtitleText.Text = japanese;
}