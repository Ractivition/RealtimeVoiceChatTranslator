using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace RobRunTranslator;

public sealed class SubtitleLine : INotifyPropertyChanged
{
    private string _japanese = "翻訳中…";

    public long Sequence { get; init; }
    public string English { get; init; } = "";
    public string Japanese
    {
        get => _japanese;
        set
        {
            if (_japanese == value) return;
            _japanese = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class OverlayWindow : Window
{
    public ObservableCollection<SubtitleLine> SubtitleLines { get; } = new();
    private readonly Dictionary<long, SubtitleLine> _lineBySequence = new();

    public OverlayWindow()
    {
        InitializeComponent();
        DataContext = this;
        Loaded += (_, _) =>
        {
            Left = Math.Max(0, (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2);
            Top = Math.Max(0, SystemParameters.PrimaryScreenHeight - ActualHeight - 90);
        };
    }

    private void OverlaySurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); }
            catch (InvalidOperationException) { /* Ignore an interrupted drag. */ }
        }
    }

    public void AddSubtitle(long sequence, string english)
    {
        var line = new SubtitleLine { Sequence = sequence, English = english };
        SubtitleLines.Add(line);
        _lineBySequence[sequence] = line;
        HistoryScroll.ScrollToEnd();
    }

    public void SetTranslation(long sequence, string japanese)
    {
        if (_lineBySequence.TryGetValue(sequence, out var line))
            line.Japanese = japanese;
    }
}