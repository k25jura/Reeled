using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record LivePicture(EditElement? Element, FrameworkElement Visual, Placement Original);
    private sealed record LiveFrame(EditSequence Sequence, TimeSpan Position, EditSegment Video, BitmapImage Image);
    private CancellationTokenSource? liveRequest;
    private LiveFrame? liveFrame;
    private readonly List<LivePicture> livePictures = new();
    private Placement? livePlacement;
    private Guid? liveElement;
    private bool keepLiveUntilRendered;
    private bool heldLivePicture;
    private EditPreviewStream? liveReleaseStream;
    private EditSequence? committedLiveSequence;

    private static TextBlock ViewportCaption(EditElement item, double fontSize)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        uint rgb = style.Rgb;
        return new TextBlock
        {
            Text = item.Value, FontSize = fontSize, FontFamily = new FontFamily(style.Family),
            FontWeight = style.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
            FontStyle = style.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
            TextAlignment = TextAlignment.Center
        };
    }

    private IEnumerable<EditElement> VisibleViewportLayers() => document.Sequence.Elements.Where(item =>
        item.Kind != ElementKind.Audio && item.Start <= document.Position && document.Position < item.End);

    private static Placement PlacementOf(EditElement item) => new(item.X, item.Y, item.ScaleX, item.ScaleY, item.Rotation, item.AspectLocked);

    private static Rect BoundsOf(Rect frame, Size size, Placement placement) => new(
        frame.X + (.5 + placement.X) * frame.Width - size.Width * placement.Width / 2,
        frame.Y + (.5 + placement.Y) * frame.Height - size.Height * placement.Height / 2,
        size.Width * placement.Width, size.Height * placement.Height);

    private void SelectViewportLayer(Point cursor)
    {
        if (document.Sequence.Segments.IsEmpty || previewFullscreen) return;
        player.Pause();
        playWhenReady = false;
        var frame = CurrentViewportFrame();
        if (!frame.Contains(cursor)) { ClearTimelineSelection(); return; }
        if (ViewportLayerAt(cursor, frame) is { } item)
        {
            SelectElement(item, showPanel: false, scrollTrack: false);
            return;
        }
        selectedElement = null;
        selectedAudio = null;
        transformSegment = document.At(document.Position);
        document.Select(transformSegment.Value);
        if (projectPanelOpen) SelectProjectTab(0);
        RefreshTimelineSelection();
        PrepareLiveSelection();
    }

    private EditElement? ViewportLayerAt(Point cursor, Rect frame)
    {
        foreach (var item in VisibleViewportLayers().Reverse())
        {
            var box = BoundsOf(frame, ElementSize(frame, item), PlacementOf(item));
            double angle = item.Rotation * Math.PI / 180;
            double dx = cursor.X - box.X - box.Width / 2, dy = cursor.Y - box.Y - box.Height / 2;
            if (Math.Abs(dx * Math.Cos(angle) + dy * Math.Sin(angle)) > box.Width / 2 ||
                Math.Abs(dy * Math.Cos(angle) - dx * Math.Sin(angle)) > box.Height / 2) continue;
            return item;
        }
        return null;
    }

    private async void PrepareLiveSelection()
    {
        if (closed || scrubbing || CurrentPlacement() == null || playWhenReady) return;
        var sequence = document.Sequence;
        var position = document.Position;
        if (liveFrame?.Sequence == sequence && liveFrame.Position == position || liveRequest != null) return;
        var index = document.At(position);
        if (index < 0) return;
        foreach (var overlay in VisibleViewportLayers().Where(item => item.Kind == ElementKind.Image)) ViewportImage(overlay.Value);
        var video = sequence.Segments[index];
        var sourceTime = video.In + position - document.StartOf(index);
        if (sourceTime >= video.Out) sourceTime = video.Out - TimeSpan.FromTicks(1);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        liveRequest = request;
        try
        {
            var fx = video.Effects;
            var image = fx.Brightness == 0 && fx.Saturation == 1 && fx.Contrast == 1 && !video.VideoEffects.Any(effect => effect.Enabled)
                ? await MonitorFrameAsync(video.Source, sourceTime, request.Token)
                : await DecodeAsync(await renderer.FrameAsync(video.Source, sourceTime, Math.Max(2, video.Source.Width / previewDivisor),
                    Math.Max(2, video.Source.Height / previewDivisor), request.Token, fx, video.VideoEffects));
            if (request.IsCancellationRequested || document.Position != position ||
                document.Sequence != sequence && !keepLiveUntilRendered) return;
            liveFrame = new(sequence, position, video, image);
            if (livePlacement is { } pending) ShowLivePreview(pending);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error("Editor transform preview", ex); }
        finally { if (ReferenceEquals(liveRequest, request)) liveRequest = null; }
    }

    private void ShowLivePreview(Placement placement)
    {
        livePlacement = placement;
        if (liveFrame is not { } frame || frame.Position != document.Position ||
            frame.Sequence != document.Sequence && !keepLiveUntilRendered) return;
        if (LiveViewport.Visibility == Visibility.Visible && !heldLivePicture)
        {
            var picture = livePictures.First(picture => picture.Element?.Id == liveElement);
            ApplyLivePlacement(picture, placement);
            return;
        }
        else
        {
            heldLivePicture = false;
            LiveScene.Children.Clear();
            livePictures.Clear();
            liveElement = selectedElement;
            var fx = frame.Video.Effects;
            AddPicture(null, new Image { Source = frame.Image, Stretch = Stretch.Fill },
                new(fx.X, fx.Y, fx.ScaleX, fx.ScaleY, fx.Rotation, fx.AspectLocked));
            foreach (var item in VisibleViewportLayers())
            {
                FrameworkElement view = item.Kind == ElementKind.Image
                    ? new Image { Source = ViewportImage(item.Value), Stretch = Stretch.Fill }
                    : new Viewbox { Stretch = Stretch.Fill, Child = ViewportCaption(item, 40) };
                AddPicture(item, view, PlacementOf(item));
            }
            LiveViewport.Visibility = Visibility.Visible;
        }
        PositionLiveScene();

        void AddPicture(EditElement? item, FrameworkElement view, Placement original)
        {
            view.RenderTransformOrigin = new Point(.5, .5);
            view.RenderTransform = new CompositeTransform();
            livePictures.Add(new(item, view, original));
            LiveScene.Children.Add(view);
        }
    }

    private void PositionLiveScene()
    {
        if (liveFrame is not { } active || livePlacement is not { } changed) return;
        var frame = CurrentViewportFrame();
        var local = new Rect(0, 0, frame.Width, frame.Height);
        LiveScene.Width = frame.Width;
        LiveScene.Height = frame.Height;
        LiveSceneClip.Rect = local;
        Canvas.SetLeft(LiveScene, frame.X);
        Canvas.SetTop(LiveScene, frame.Y);
        foreach (var picture in livePictures)
        {
            var placement = picture.Element?.Id == liveElement ? changed : picture.Original;
            var size = ElementSize(local, picture.Element, active.Video);
            Canvas.SetLeft(picture.Visual, (local.Width - size.Width) / 2);
            Canvas.SetTop(picture.Visual, (local.Height - size.Height) / 2);
            picture.Visual.Width = size.Width;
            picture.Visual.Height = size.Height;
            ApplyLivePlacement(picture, placement);
        }
    }

    private void ApplyLivePlacement(LivePicture picture, Placement placement)
    {
        var transform = (CompositeTransform)picture.Visual.RenderTransform;
        transform.ScaleX = placement.Width;
        transform.ScaleY = placement.Height;
        transform.Rotation = placement.Angle;
        transform.TranslateX = placement.X * LiveScene.Width;
        transform.TranslateY = placement.Y * LiveScene.Height;
    }

    private void HoldLivePreview()
    {
        keepLiveUntilRendered = livePlacement != null;
    }

    private async void FinishLivePreview(EditPreviewStream stream)
    {
        if ((!keepLiveUntilRendered && !heldLivePicture) || ReferenceEquals(liveReleaseStream, stream)) return;
        liveReleaseStream = stream;
        // Give the paused decoder time to present the seeked frame before removing the editable picture.
        await Task.Delay(100);
        if (ReferenceEquals(liveReleaseStream, stream))
        {
            liveReleaseStream = null;
            if (!closed && transformGesture == null && ReferenceEquals(stream, previewStream) && OpenedBlockContainsPosition())
                ClearLivePreview();
        }
    }

    private void ClearLivePreview(bool preservePicture = false)
    {
        liveRequest?.Cancel();
        liveRequest = null;
        livePlacement = null;
        keepLiveUntilRendered = false;
        committedLiveSequence = null;
        liveReleaseStream = null;
        heldLivePicture = preservePicture && LiveViewport.Visibility == Visibility.Visible;
        if (!heldLivePicture) LiveViewport.Visibility = Visibility.Collapsed;
    }

    private void DiscardHeldLivePicture()
    {
        if (heldLivePicture) ClearLivePreview();
    }
}
