using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record Placement(double X, double Y, double Width, double Height, double Angle, bool Locked,
        bool FlipX = false, bool FlipY = false);
    private sealed record Grip(int X = 0, int Y = 0, bool Rotate = false);
    private sealed record TransformGesture(uint Pointer, Grip Grip, Point Origin, Rect Frame, Rect Box, Placement Start);
    private TransformGesture? transformGesture;
    private Placement? displayedPlacement;
    private Rect displayedBox;
    private int? transformSegment;
    private Canvas? transformBox;
    private readonly Button AspectLock = new();
    private readonly FontIcon aspectLockIcon = new() { FontSize = 13, IsHitTestVisible = false };
    private readonly Dictionary<string, BitmapImage> viewportImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Text, double FontSize, CaptionStyle? Style), Size> captionSizes = new();

    private Placement? CurrentPlacement()
    {
        if (SelectedElement() is { } item)
            return item.Kind != ElementKind.Audio && item.Start <= document.Position && document.Position < item.End
                ? PlacementOf(AtPlayhead(item)) : null;
        if (transformSegment is not int index || index != document.Selection || index != document.At(document.Position) ||
            document.Selected is not { VideoRemoved: false } segment || selectedAudio != null) return null;
        var fx = AtPlayhead(segment, index).Effects;
        return PlacementOf(fx);
    }

    private void TransformViewportResized(object sender, SizeChangedEventArgs e)
    {
        UpdateViewportTransform();
        if (!closed) PreviewCanvas?.Invalidate();
    }

    private void UpdateViewportTransform()
    {
        if (closed || transformGesture != null) return;
        bool hasVideo = document.Duration > TimeSpan.Zero;
        ViewportTransformSurface.IsHitTestVisible = hasVideo && !previewFullscreen && !scrubbing;
        var frame = hasVideo ? CurrentViewportFrame() : default;
        if (!ViewportTransformSurface.IsHitTestVisible)
        {
            if (transformBox != null) transformBox.Visibility = Visibility.Collapsed;
            return;
        }
        var element = renderedInspectorCaption is { } caption &&
            caption.Id == selectedElement ? AtPlayhead(caption) : SelectedVisualAtPlayhead();
        var placement = inspectorVisualDragging && inspectorPlacement != null ? inspectorPlacement :
            element is { Kind: not ElementKind.Audio } && element.Start <= document.Position && document.Position < element.End
                ? PlacementOf(element) : element == null ? CurrentPlacement() : null;
        bool haveDimensions = element?.Kind switch
        {
            ElementKind.Text => true,
            ElementKind.Image => compositor.TryGetImageDimensions(element.Value, out _, out _) || ViewportImage(element.Value).PixelWidth > 0,
            _ => true
        };
        bool show = placement != null && haveDimensions;
        if (transformBox != null) transformBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || placement is null) return;
        aspectLockIcon.Glyph = placement.Locked ? "\uE72E" : "\uE785";
        if (displayedPlacement?.Locked != placement.Locked || ToolTipService.GetToolTip(AspectLock) == null)
            Describe(AspectLock, L(placement.Locked ? "UnlockAspect" : "LockAspect"));
        if (frame.Width > 1 && frame.Height > 1)
            DrawTransformBox(placement, frame, ElementSize(frame, element));
    }

    private Rect CurrentViewportFrame()
    {
        var picture = document.Sequence.Canvas;
        var source = document.Sequence.PrimarySource;
        double width = ViewportHost.ActualWidth, height = ViewportHost.ActualHeight;
        var (frameWidth, frameHeight, _) = EffectiveFrame(picture, source);
        double aspect = frameWidth / (double)frameHeight;
        double fittedWidth = Math.Min(width, height * aspect);
        double fittedHeight = fittedWidth / aspect;
        return new Rect((width - fittedWidth) / 2, (height - fittedHeight) / 2, fittedWidth, fittedHeight);
    }

    private Size ElementSize(Rect frame, EditElement? item, EditSegment? video = null)
    {
        if (item != null)
        {
            if (item.VisualMedia is { } media)
            {
                double width = frame.Width * item.Size;
                return new Size(width, width * media.Height / media.Width);
            }
            if (item.Kind == ElementKind.Image)
            {
                double width = frame.Width * item.Size;
                if (compositor.TryGetImageDimensions(item.Value, out int iw, out int ih))
                    return new Size(width, width * ih / iw);
                return new Size(width, ViewportImage(item.Value) is { PixelWidth: > 0, PixelHeight: > 0 } imageSource
                    ? width * imageSource.PixelHeight / imageSource.PixelWidth : width);
            }
            if (compositor.TryGetCaptionBounds(item, out int cw, out int ch))
            {
                double unit = frame.Height * item.Size / Reeled.Services.Editing.CaptionAss.FontSize;
                return new Size(cw * unit, ch * unit);
            }
            if (GetCaptionPreview(item) is { } rendered)
            {
                double unit = frame.Height * item.Size / Reeled.Services.Editing.CaptionAss.FontSize;
                return new Size(rendered.Width * unit, rendered.Height * unit);
            }
            double fontSize = Math.Max(2, frame.Height * item.Size);
            var key = (item.Value, fontSize, item.TextStyle);
            if (!captionSizes.TryGetValue(key, out var size))
            {
                var caption = ViewportCaption(item, fontSize);
                caption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (captionSizes.Count >= 64) captionSizes.Clear();
                captionSizes[key] = size = caption.DesiredSize;
            }
            return size;
        }
        var segment = video ?? AtPlayhead(document.Selected!, document.Selection);
        double fit = Math.Min(frame.Width / segment.Source.Width, frame.Height / segment.Source.Height) * segment.Effects.Scale;
        return new Size(segment.Source.Width * fit, segment.Source.Height * fit);
    }

    private BitmapImage ViewportImage(string path)
    {
        if (viewportImages.TryGetValue(path, out var bitmap)) return bitmap;
        bitmap = new BitmapImage();
        CacheViewportImage(path, bitmap);
        _ = LoadViewportImageAsync(path, bitmap);
        return bitmap;
    }

    private void CacheViewportImage(string path, BitmapImage bitmap)
    {
        if (viewportImages.Count >= 24 && !viewportImages.ContainsKey(path)) viewportImages.Remove(viewportImages.Keys.First());
        viewportImages[path] = bitmap;
    }

    private async Task LoadViewportImageAsync(string path, BitmapImage bitmap, bool refreshViewport = true)
    {
        try
        {
            var bytes = await renderer.OverlayImageAsync(path, refreshViewport ? 1024 : 96, lifetime.Token);
            if (closed) return;
            await DecodeAsync(bytes, bitmap);
            if (!closed && refreshViewport)
            {
                UpdateViewportTransform();
                PreviewCanvas?.Invalidate();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Helpers.Log.Error("Editor image dimensions", ex);
        }
    }

    private void DrawTransformBox(Placement placement, Rect frame, Size baseSize)
    {
        double width = Math.Max(16, baseSize.Width * placement.Width), height = Math.Max(16, baseSize.Height * placement.Height);
        var box = new Rect(frame.X + (0.5 + placement.X) * frame.Width - width / 2,
            frame.Y + (0.5 + placement.Y) * frame.Height - height / 2, width, height);
        if (displayedPlacement == placement && displayedBox == box) return;
        displayedPlacement = placement;
        displayedBox = box;
        if (transformBox == null) CreateTransformBox();
        const double gripPadding = 48;
        transformBox!.Width = width + gripPadding * 2;
        transformBox.Height = height + gripPadding * 2;
        Canvas.SetLeft(transformBox, box.X - gripPadding);
        Canvas.SetTop(transformBox, box.Y - gripPadding);
        ((RotateTransform)transformBox.RenderTransform).Angle = placement.Angle;
        var outline = (Border)transformBox.Children[0];
        outline.Width = width;
        outline.Height = height;
        Canvas.SetLeft(outline, gripPadding);
        Canvas.SetTop(outline, gripPadding);
        foreach (var grip in transformBox.Children.Skip(1).OfType<FrameworkElement>())
        {
            var handle = grip.Tag as Grip ?? new Grip(Rotate: true);
            double rotateOffset = box.Y < 34 ? 27 : -27;
            double offsetX = ReferenceEquals(grip, AspectLock) ? 27 : 0;
            Canvas.SetLeft(grip, gripPadding + width * (1 + handle.X) / 2 - grip.Width / 2 + offsetX);
            Canvas.SetTop(grip, gripPadding + (handle.Rotate ? rotateOffset : height * (1 + handle.Y) / 2) - grip.Height / 2);
            if (handle.Rotate && grip.RenderTransform is RotateTransform upright) upright.Angle = -placement.Angle;
        }
    }

    private void CreateTransformBox()
    {
        var accent = Brush("AccentFillColorDefaultBrush");
        transformBox = new Canvas { RenderTransformOrigin = new Point(.5, .5), RenderTransform = new RotateTransform() };
        transformBox.Children.Add(new Border { Tag = new Grip(), BorderThickness = new Thickness(1.5), BorderBrush = accent,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) });
        for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
                if (x != 0 || y != 0) AddHandle(new Grip(x, y), L("ResizeTransform"));
        var horizontalRotate = new Border { Tag = new Grip(Rotate: true), Width = 24, Height = 24,
            CornerRadius = new CornerRadius(4), Background = Brush("SolidBackgroundFillColorSecondaryBrush"),
            BorderBrush = accent, BorderThickness = new Thickness(1), RenderTransformOrigin = new Point(.5, .5),
            RenderTransform = new RotateTransform(), Child = new FontIcon { Glyph = "\uE7AD", FontSize = 13, IsHitTestVisible = false } };
        Describe(horizontalRotate, L("RotateTransform"));
        transformBox.Children.Add(horizontalRotate);
        var lockBg = Brush("SolidBackgroundFillColorSecondaryBrush");
        var lockHoverBg = Brush("SolidBackgroundFillColorTertiaryBrush");
        var lockPressedBg = Brush("SolidBackgroundFillColorBaseBrush");
        var lockBorder = Brush("ControlStrongStrokeColorDefaultBrush");
        var lockFg = Brush("TextFillColorPrimaryBrush");
        AspectLock.Width = AspectLock.Height = 24;
        AspectLock.MinHeight = AspectLock.MinWidth = 0;
        AspectLock.Padding = new Thickness(0);
        AspectLock.CornerRadius = new CornerRadius(4);
        AspectLock.Background = lockBg;
        AspectLock.BorderBrush = lockBorder;
        AspectLock.Foreground = lockFg;
        AspectLock.BorderThickness = new Thickness(1);
        AspectLock.Resources["ButtonBackground"] = lockBg;
        AspectLock.Resources["ButtonBackgroundPointerOver"] = lockHoverBg;
        AspectLock.Resources["ButtonBackgroundPressed"] = lockPressedBg;
        AspectLock.Resources["ButtonBorderBrush"] = lockBorder;
        AspectLock.Resources["ButtonBorderBrushPointerOver"] = accent;
        AspectLock.Resources["ButtonBorderBrushPressed"] = accent;
        AspectLock.Resources["ButtonForeground"] = lockFg;
        AspectLock.Resources["ButtonForegroundPointerOver"] = lockFg;
        AspectLock.Resources["ButtonForegroundPressed"] = lockFg;
        AspectLock.Content = aspectLockIcon;
        AspectLock.RenderTransformOrigin = new Point(.5, .5);
        AspectLock.RenderTransform = new RotateTransform();
        AspectLock.Click += ToggleTransformAspect;
        transformBox.Children.Add(AspectLock);
        ViewportTransformSurface.Children.Add(transformBox);

        void AddHandle(Grip grip, string label)
        {
            var marker = new Border { Width = 9, Height = 9, Background = Brush("SolidBackgroundFillColorBaseBrush"),
                BorderBrush = accent, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(grip.Rotate ? 5 : 1),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var target = new Grid { Tag = grip, Width = 16, Height = 16,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { marker } };
            Describe(target, label);
            transformBox.Children.Add(target);
        }
    }

    private void StartViewportTransform(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(ViewportTransformSurface);
        if (!p.Properties.IsLeftButtonPressed || transformGesture != null || e.Handled) return;
        var target = e.OriginalSource as FrameworkElement;
        if (target == ViewportTransformSurface)
        {
            SelectViewportLayer(p.Position);
            return;
        }
        if (target?.Tag is not Grip handle || CurrentPlacement() is not { } placement) return;
        var frame = CurrentViewportFrame();
        if (handle is { X: 0, Y: 0, Rotate: false } && ViewportLayerAt(p.Position, frame) is { } layer && layer.Id != selectedElement)
        {
            SelectViewportLayer(p.Position);
            return;
        }
        if (!ViewportTransformSurface.CapturePointer(e.Pointer)) return;
        PausePlayback();
        Play.Focus(FocusState.Pointer);
        transformGesture = new(e.Pointer.PointerId, handle, p.Position, frame, displayedBox, placement);
        e.Handled = true;
    }

    private void MoveViewportTransform(object sender, PointerRoutedEventArgs e)
    {
        if (transformGesture is not { } gesture || e.Pointer.PointerId != gesture.Pointer) return;
        var value = TransformAt(gesture, e.GetCurrentPoint(ViewportTransformSurface).Position);
        var baseSize = ElementSize(gesture.Frame, SelectedVisualAtPlayhead());
        DrawTransformBox(value, gesture.Frame, baseSize);
        ShowLivePreview(value);
        e.Handled = true;
    }

    private static Placement TransformAt(TransformGesture gesture, Point point)
    {
        var start = gesture.Start;
        var grip = gesture.Grip;
        double dx = point.X - gesture.Origin.X, dy = point.Y - gesture.Origin.Y;
        if (grip.Rotate)
        {
            double cx = gesture.Box.X + gesture.Box.Width / 2, cy = gesture.Box.Y + gesture.Box.Height / 2;
            double change = Math.Atan2(point.Y - cy, point.X - cx) - Math.Atan2(gesture.Origin.Y - cy, gesture.Origin.X - cx);
            return start with { Angle = Math.IEEERemainder(start.Angle + change * 180 / Math.PI, 360) };
        }
        if (grip.X == 0 && grip.Y == 0)
            return start with { X = Math.Clamp(start.X + dx / gesture.Frame.Width, -1, 1),
                Y = Math.Clamp(start.Y + dy / gesture.Frame.Height, -1, 1) };

        double angle = start.Angle * Math.PI / 180;
        double localX = dx * Math.Cos(angle) + dy * Math.Sin(angle);
        double localY = dy * Math.Cos(angle) - dx * Math.Sin(angle);
        double width = 1 + grip.X * localX / gesture.Box.Width;
        double height = 1 + grip.Y * localY / gesture.Box.Height;
        bool flipX = width < 0, flipY = height < 0;
        double widthMagnitude = Math.Abs(width), heightMagnitude = Math.Abs(height);
        if (start.Locked)
        {
            double factor = Math.Abs(width - 1) >= Math.Abs(height - 1) ? widthMagnitude : heightMagnitude;
            widthMagnitude = heightMagnitude = Math.Clamp(factor, VideoAdjustment.MinimumAxisScale / Math.Min(start.Width, start.Height),
                VideoAdjustment.MaximumAxisScale / Math.Max(start.Width, start.Height));
        }
        double scaleX = Math.Clamp(start.Width * widthMagnitude, VideoAdjustment.MinimumAxisScale, VideoAdjustment.MaximumAxisScale);
        double scaleY = Math.Clamp(start.Height * heightMagnitude, VideoAdjustment.MinimumAxisScale, VideoAdjustment.MaximumAxisScale);
        double centerX = grip.X * gesture.Box.Width * ((flipX ? -scaleX : scaleX) / start.Width - 1) / 2;
        double centerY = grip.Y * gesture.Box.Height * ((flipY ? -scaleY : scaleY) / start.Height - 1) / 2;
        return start with
        {
            X = Math.Clamp(start.X + (centerX * Math.Cos(angle) - centerY * Math.Sin(angle)) / gesture.Frame.Width, -1, 1),
            Y = Math.Clamp(start.Y + (centerX * Math.Sin(angle) + centerY * Math.Cos(angle)) / gesture.Frame.Height, -1, 1),
            Width = scaleX, Height = scaleY, FlipX = start.FlipX ^ flipX, FlipY = start.FlipY ^ flipY
        };
    }

    private void EndViewportTransform(object sender, PointerRoutedEventArgs e)
    {
        if (transformGesture is not { } gesture || e.Pointer.PointerId != gesture.Pointer) return;
        var placement = TransformAt(gesture, e.GetCurrentPoint(ViewportTransformSurface).Position);
        transformGesture = null;
        ViewportTransformSurface.ReleasePointerCapture(e.Pointer);
        if (placement != gesture.Start)
        {
            CommitTransform(placement);
        }
        else
        {
            ClearLivePreview();
            UpdateViewportTransform();
        }
        e.Handled = true;
    }

    private void CancelViewportTransform(object sender, PointerRoutedEventArgs e)
    {
        if (transformGesture?.Pointer != e.Pointer.PointerId) return;
        transformGesture = null;
        ClearLivePreview();
        UpdateViewportTransform();
    }

    private void ToggleTransformAspect(object sender, RoutedEventArgs e)
    {
        if (CurrentPlacement() is { } placement) CommitTransform(placement with { Locked = !placement.Locked });
    }

    private void CommitTransform(Placement placement)
    {
        if (SelectedMotionTarget() is not { } target || ReadMotion(target) is not { } state) return;
        if (SelectedElement() is { } item && placement.Locked != item.AspectLocked)
            document.PutElement(item with { AspectLocked = placement.Locked });
        else if (target.Layer == null && document.Selected is { } segment && placement.Locked != segment.Effects.AspectLocked)
            document.SetEffects(segment.Effects with { AspectLocked = placement.Locked });
        SavePose(target, MotionKeyframes.At(state.Keys, document.Position - state.Start, state.Base) with
        {
            X = placement.X, Y = placement.Y, ScaleX = placement.Width, ScaleY = placement.Height,
            Rotation = placement.Angle, FlipX = placement.FlipX, FlipY = placement.FlipY
        }, refresh: false);
        ClearLivePreview();
        RefreshEdit();
    }

    private EditElement? SelectedVisualAtPlayhead() => SelectedElement() is { } item ? AtPlayhead(item) : null;
}
