using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Runtime.InteropServices;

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
    private ResizeEdges _resizeEdges;
    private Point _resizeStartCursor;
    private double _resizeStartLeft;
    private double _resizeStartTop;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private bool _isResizing;

    public event Action<int, int, double, double>? UserBoundsChanged;

    public OverlayWindow(int opacityPercent = 60, int overlayWidth = 1350, int overlayHeight = 96, double? overlayLeft = null, double? overlayTop = null)
    {
        InitializeComponent();
        SetOpacity(opacityPercent);
        SetOverlayWidth(overlayWidth);
        SetOverlayHeight(overlayHeight);
        DataContext = this;
        Loaded += (_, _) =>
        {
            if (overlayLeft.HasValue && overlayTop.HasValue)
            {
                var minLeft = SystemParameters.VirtualScreenLeft;
                var minTop = SystemParameters.VirtualScreenTop;
                var maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - ActualWidth);
                var maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - ActualHeight);
                Left = Math.Clamp(overlayLeft.Value, minLeft, maxLeft);
                Top = Math.Clamp(overlayTop.Value, minTop, maxTop);
            }
            else
            {
                Left = Math.Max(0, (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2);
                Top = Math.Max(0, SystemParameters.PrimaryScreenHeight - ActualHeight - 90);
            }
        };
    }

    public void SetOpacity(int opacityPercent)
    {
        var alpha = (byte)Math.Clamp(Math.Round(opacityPercent / 100d * 255), 0, 255);
        OverlayBackground.Background = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
    }

    public void SetOverlayWidth(int width)
    {
        HistoryScroll.Width = Math.Clamp(width, 600, 1600);
        Width = HistoryScroll.Width + 18;
    }

    public void SetOverlayHeight(int height)
    {
        Height = Math.Clamp(height, 44, 500) + 4;
    }

    private void OverlayWindow_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateViewportSize();

    private void UpdateViewportSize()
    {
        if (!IsInitialized) return;
        HistoryScroll.Width = Math.Clamp(ActualWidth - 18, 600, 1600);
        HistoryScroll.Height = Math.Max(0, ActualHeight - 4);
    }

    private void OverlaySurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        var edges = GetResizeEdges(point);
        if (edges != ResizeEdges.None)
        {
            _resizeEdges = edges;
            _resizeStartCursor = GetCursorPosition();
            _resizeStartLeft = Left;
            _resizeStartTop = Top;
            _resizeStartWidth = Width;
            _resizeStartHeight = Height;
            _isResizing = CaptureMouse();
            e.Handled = _isResizing;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                RaiseBoundsChanged();
            }
            catch (InvalidOperationException) { /* Ignore an interrupted drag. */ }
        }
    }

    private void OverlaySurface_MouseMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (!_isResizing)
        {
            Cursor = CursorForEdges(GetResizeEdges(point));
            return;
        }

        var current = GetCursorPosition();
        var dpi = VisualTreeHelper.GetDpi(this);
        var dx = (current.X - _resizeStartCursor.X) / dpi.DpiScaleX;
        var dy = (current.Y - _resizeStartCursor.Y) / dpi.DpiScaleY;

        var minWidth = MinWidth;
        var maxWidth = MaxWidth;
        var minHeight = MinHeight;
        var maxHeight = MaxHeight;

        if ((_resizeEdges & ResizeEdges.Left) != 0)
        {
            var delta = Math.Clamp(dx, _resizeStartWidth - maxWidth, _resizeStartWidth - minWidth);
            Width = _resizeStartWidth - delta;
            Left = _resizeStartLeft + delta;
        }
        else if ((_resizeEdges & ResizeEdges.Right) != 0)
        {
            Width = Math.Clamp(_resizeStartWidth + dx, minWidth, maxWidth);
        }

        if ((_resizeEdges & ResizeEdges.Top) != 0)
        {
            var delta = Math.Clamp(dy, _resizeStartHeight - maxHeight, _resizeStartHeight - minHeight);
            Height = _resizeStartHeight - delta;
            Top = _resizeStartTop + delta;
        }
        else if ((_resizeEdges & ResizeEdges.Bottom) != 0)
        {
            Height = Math.Clamp(_resizeStartHeight + dy, minHeight, maxHeight);
        }

        e.Handled = true;
    }

    private void OverlaySurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isResizing) return;
        _isResizing = false;
        _resizeEdges = ResizeEdges.None;
        ReleaseMouseCapture();
        RaiseBoundsChanged();
        e.Handled = true;
    }

    private void RaiseBoundsChanged() =>
        UserBoundsChanged?.Invoke(
            (int)Math.Round(HistoryScroll.Width),
            (int)Math.Round(ActualHeight - 4),
            Left,
            Top);

    private ResizeEdges GetResizeEdges(Point point)
    {
        const double edge = 10;
        var result = ResizeEdges.None;
        if (point.X <= edge) result |= ResizeEdges.Left;
        else if (point.X >= ActualWidth - edge) result |= ResizeEdges.Right;
        if (point.Y <= edge) result |= ResizeEdges.Top;
        else if (point.Y >= ActualHeight - edge) result |= ResizeEdges.Bottom;
        return result;
    }

    private static Cursor CursorForEdges(ResizeEdges edges) => edges switch
    {
        ResizeEdges.Left or ResizeEdges.Right => Cursors.SizeWE,
        ResizeEdges.Top or ResizeEdges.Bottom => Cursors.SizeNS,
        ResizeEdges.TopLeft or ResizeEdges.BottomRight => Cursors.SizeNWSE,
        ResizeEdges.TopRight or ResizeEdges.BottomLeft => Cursors.SizeNESW,
        _ => Cursors.Arrow
    };

    private static Point GetCursorPosition()
    {
        GetCursorPos(out var point);
        return new Point(point.X, point.Y);
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [Flags]
    private enum ResizeEdges
    {
        None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8,
        TopLeft = Left | Top, TopRight = Right | Top,
        BottomLeft = Left | Bottom, BottomRight = Right | Bottom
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