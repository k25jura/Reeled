using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;

namespace Reeled.Controls;

/// <summary>
/// The player's timeline. A thin track that thickens under the pointer, an accent progress fill, a
/// "where you would land" preview fill with a time bubble, and a Windows 11 Slider-style concentric
/// thumb (elevated outer ring + accent inner dot that expands on hover and contracts while dragging).
/// Everything that moves per frame is a render transform, so playback updates never cause layout.
/// </summary>
public sealed class SeekBar : Grid
{
    private const double TrackHeight = 4;
    private const double HoverTrackScale = 1.6;
    private const double ThumbOuterSize = 20;
    private const double ThumbInnerSize = 18;
    private const double ThumbIdleInnerScale = 0.58;
    private const double ThumbHoverInnerScale = 0.72;
    private const double ThumbDragInnerScale = 0.45;
    private const double TrackInset = 16;

    private readonly Grid _trackHost = new() { Height = TrackHeight * HoverTrackScale + 6, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly Border _track = new() { Height = TrackHeight, CornerRadius = new CornerRadius(TrackHeight / 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _hoverFill = new() { Height = TrackHeight, CornerRadius = new CornerRadius(TrackHeight / 2), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _fill = new() { Height = TrackHeight, CornerRadius = new CornerRadius(TrackHeight / 2), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScaleTransform _trackScale = new() { ScaleY = 1 };
    private readonly ScaleTransform _hoverFillScale = new() { ScaleX = 0, ScaleY = 1 };
    private readonly ScaleTransform _fillScale = new() { ScaleX = 0, ScaleY = 1 };

    private readonly Grid _thumbHost = new() { Width = TrackInset * 2, Height = TrackInset * 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly Ellipse _thumbOuter = new() { Width = ThumbOuterSize, Height = ThumbOuterSize, StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _thumbInner = new() { Width = ThumbInnerSize, Height = ThumbInnerSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TranslateTransform _thumbTranslate = new();
    private readonly ScaleTransform _thumbInnerScale = new() { ScaleX = ThumbIdleInnerScale, ScaleY = ThumbIdleInnerScale, CenterX = ThumbInnerSize / 2, CenterY = ThumbInnerSize / 2 };

    private readonly Border _bubble = new()
    {
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 3, 8, 4),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        Opacity = 0
    };
    private readonly TextBlock _bubbleText = new() { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TranslateTransform _bubbleTranslate = new() { Y = -32 };

    private bool _isHovered;
    private bool _isDragging;
    private double _value;
    private double _hoverX;
    private double TrackWidth => Math.Max(0, ActualWidth - 2 * TrackInset);

    /// <summary>Moment markers are drawn here, aligned with the track.</summary>
    public Canvas MarkersCanvas { get; } = new() { Height = 8, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };

    /// <summary>Text for the bubble at a position (0..100), e.g. the time and a moment's name.</summary>
    public Func<double, string>? FormatPreview { get; set; }

    public event EventHandler? DragStarted;
    public event EventHandler<double>? DragDelta;
    public event EventHandler<double>? DragCompleted;

    public bool IsDragging => _isDragging;

    /// <summary>0..100. Setting it while the user drags is ignored, so playback can't fight the pointer.</summary>
    public double Value
    {
        get => _value;
        set
        {
            if (_isDragging) return;
            SetVisualValue(value);
        }
    }

    public SeekBar()
    {
        Height = Math.Ceiling(2 * TrackInset);
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        _track.RenderTransform = _trackScale;
        _track.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        _hoverFill.RenderTransform = new TransformGroup { Children = { _hoverFillScale } };
        _hoverFill.RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5);
        _fill.RenderTransform = _fillScale;
        _fill.RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5);

        _trackHost.Children.Add(_track);
        _trackHost.Children.Add(_hoverFill);
        _trackHost.Children.Add(_fill);
        _trackHost.Margin = MarkersCanvas.Margin = new Thickness(TrackInset, 0, TrackInset, 0);
        Children.Add(_trackHost);
        Children.Add(MarkersCanvas);

        _thumbInner.RenderTransform = _thumbInnerScale;
        _thumbHost.Children.Add(_thumbOuter);
        _thumbHost.Children.Add(_thumbInner);
        _thumbHost.RenderTransform = _thumbTranslate;
        Children.Add(_thumbHost);

        _bubble.BorderThickness = new Thickness(1);
        _bubble.Child = _bubbleText;
        _bubble.RenderTransform = _bubbleTranslate;
        Children.Add(_bubble);

        ApplyTheme();
        Loaded += (_, _) => ApplyTheme();
        ActualThemeChanged += (_, _) => ApplyTheme();

        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        SizeChanged += (s, e) =>
        {
            _fill.Width = _hoverFill.Width = TrackWidth;
            _bubble.MaxWidth = ActualWidth;
            SetVisualValue(_value);
            if (_isHovered || _isDragging) UpdateHover(_hoverX);
        };
    }

    private void SetVisualValue(double value)
    {
        _value = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100);
        double width = TrackWidth;
        if (width <= 0) return;
        double fraction = _value / 100.0;
        _fillScale.ScaleX = fraction;
        _thumbTranslate.X = fraction * width;
    }

    private double ValueAt(double x) => TrackWidth <= 0 ? 0 : Math.Clamp((x - TrackInset) / TrackWidth * 100.0, 0, 100);

    private void UpdateHover(double x)
    {
        _hoverX = x;
        if (TrackWidth <= 0) return;
        double value = ValueAt(x);
        double fraction = value / 100;
        _hoverFillScale.ScaleX = fraction;

        string text = FormatPreview?.Invoke(value) ?? string.Empty;
        if (_bubbleText.Text != text) _bubbleText.Text = text;
        _bubble.Measure(new Windows.Foundation.Size(ActualWidth, double.PositiveInfinity));
        double bw = _bubble.DesiredSize.Width;
        _bubbleTranslate.X = Math.Clamp(TrackInset + fraction * TrackWidth - bw / 2, 0, Math.Max(0, ActualWidth - bw));
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = true;
        UpdateHover(e.GetCurrentPoint(this).Position.X);
        AnimateState();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = false;
        AnimateState();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        CapturePointer(e.Pointer);
        _isDragging = true;
        double v = ValueAt(point.Position.X);
        SetVisualValue(v);
        UpdateHover(point.Position.X);
        AnimateState();
        DragStarted?.Invoke(this, EventArgs.Empty);
        DragDelta?.Invoke(this, v);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        double x = e.GetCurrentPoint(this).Position.X;
        UpdateHover(x);
        if (!_isDragging) return;
        double v = ValueAt(x);
        if (Math.Abs(v - _value) < 0.01) return;
        SetVisualValue(v);
        DragDelta?.Invoke(this, v);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        double v = ValueAt(e.GetCurrentPoint(this).Position.X);
        EndDrag(v);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging) EndDrag(_value);
    }

    private void EndDrag(double value)
    {
        _isDragging = false;
        SetVisualValue(value);
        AnimateState();
        DragCompleted?.Invoke(this, value);
    }

    private void ApplyTheme()
    {
        var theme = RequestedTheme != ElementTheme.Default ? RequestedTheme : ActualTheme;
        bool isLight = theme == ElementTheme.Light;
        var accent = Helpers.ThemeBrushes.Get("AccentFillColorDefaultBrush", isLight ? ElementTheme.Light : ElementTheme.Dark);

        _fill.Background = accent;
        _thumbInner.Fill = accent;

        if (isLight)
        {
            _track.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(56, 0, 0, 0));
            _hoverFill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, 0, 0, 0));
            _thumbOuter.Fill = new SolidColorBrush(Microsoft.UI.Colors.White);
            _thumbOuter.Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(46, 0, 0, 0));
            _bubble.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(242, 249, 249, 249));
            _bubble.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(32, 0, 0, 0));
            _bubbleText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 24, 24, 24));
        }
        else
        {
            _track.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(64, 255, 255, 255));
            _hoverFill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 255, 255, 255));
            _thumbOuter.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 69, 69, 69));
            _thumbOuter.Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255));
            _bubble.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 28, 28, 28));
            _bubble.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255));
            _bubbleText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        }
    }

    /// <summary>Idle: thin track, standard Windows inner dot. Hover: thicker track, expanded dot, preview. Drag: contracted dot.</summary>
    private void AnimateState()
    {
        bool active = _isHovered || _isDragging;
        double trackScale = active ? HoverTrackScale : 1.0;
        double innerScale = _isDragging ? ThumbDragInnerScale : active ? ThumbHoverInnerScale : ThumbIdleInnerScale;

        var sb = new Storyboard();
        double ms = active ? Helpers.Motion.Short : Helpers.Motion.Short - 40;
        sb.Children.Add(Helpers.Motion.Spline(_trackScale, "ScaleY", trackScale, ms));
        sb.Children.Add(Helpers.Motion.Spline(_hoverFillScale, "ScaleY", trackScale, ms));
        sb.Children.Add(Helpers.Motion.Spline(_fillScale, "ScaleY", trackScale, ms));
        sb.Children.Add(Helpers.Motion.Spline(_thumbInnerScale, "ScaleX", innerScale, ms));
        sb.Children.Add(Helpers.Motion.Spline(_thumbInnerScale, "ScaleY", innerScale, ms));
        sb.Children.Add(Helpers.Motion.Spline(_hoverFill, "Opacity", active && !_isDragging ? 1 : 0, ms));
        sb.Children.Add(Helpers.Motion.Spline(_bubble, "Opacity", active ? 1 : 0, ms));
        sb.Children.Add(Helpers.Motion.Spline(_bubbleTranslate, "Y", active ? -28 : -22, ms));
        Helpers.Motion.BeginExact(sb);
    }
}
