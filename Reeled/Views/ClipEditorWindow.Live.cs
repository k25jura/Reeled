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
    private sealed record LiveFrame(EditSequence Sequence, TimeSpan Position, EditSegment? Video, BitmapImage? Image,
        Dictionary<Guid, BitmapImage> OverlayFrames);
    private CancellationTokenSource? liveRequest;
    private LiveFrame? liveFrame;
    private readonly List<LivePicture> livePictures = new();
    private Placement? livePlacement;
    private Guid? liveElement;
    private bool keepLiveUntilRendered;
    private bool heldLivePicture;
    private EditPreviewStream? liveReleaseStream;
    private EditSequence? committedLiveSequence;
    private bool inspectorVisualDragging;
    private EditElement? inspectorCaption;
    private Placement? inspectorPlacement;
    private double? inspectorOpacity;
    private EditSequence? inspectorDraft;
    private CancellationTokenSource? inspectorFrameRequest;

    private static TextBlock ViewportCaption(EditElement item, double fontSize)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        uint rgb = style.Rgb;
        return new TextBlock
        {
            Text = style.FormatText(item.Value), FontSize = fontSize, FontFamily = new FontFamily(style.Family),
            CharacterSpacing = style.LetterSpacing, LineHeight = fontSize * style.LineSpacing / 100,
            FontWeight = style.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
            FontStyle = style.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            Foreground = item.Appearance.HideCaptionFill ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) :
                PaintBrush(item.Appearance.Fill ?? new LayerPaint(rgb)),
            TextDecorations = (style.Underline ? Windows.UI.Text.TextDecorations.Underline : Windows.UI.Text.TextDecorations.None) |
                (style.Strikeout ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None),
            TextAlignment = style.Alignment switch { CaptionAlignment.Left => TextAlignment.Left,
                CaptionAlignment.Right => TextAlignment.Right, _ => TextAlignment.Center }
        };
    }

    private IEnumerable<EditElement> VisibleViewportLayers() => document.Sequence.Elements.Where(item =>
        item.Kind != ElementKind.Audio && item.Start <= document.Position && document.Position < item.End).Select(AtPlayhead);

    private static Placement PlacementOf(EditElement item) => new(item.X, item.Y, item.ScaleX, item.ScaleY, item.Rotation,
        item.AspectLocked, item.FlipX, item.FlipY);

    private static Placement PlacementOf(VideoAdjustment fx) => new(fx.X, fx.Y, fx.ScaleX, fx.ScaleY, fx.Rotation,
        fx.AspectLocked, fx.FlipX, fx.FlipY);

    private static Rect BoundsOf(Rect frame, Size size, Placement placement) => new(
        frame.X + (.5 + placement.X) * frame.Width - size.Width * placement.Width / 2,
        frame.Y + (.5 + placement.Y) * frame.Height - size.Height * placement.Height / 2,
        size.Width * placement.Width, size.Height * placement.Height);

    private void SelectViewportLayer(Point cursor)
    {
        if (document.Duration <= TimeSpan.Zero || previewFullscreen) return;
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
        var layers = VisibleViewportLayers().ToArray();
        foreach (var item in layers.Where(item => !item.BehindVideo).Reverse())
        {
            if (Contains(ElementSize(frame, item), PlacementOf(item))) return item;
        }
        int index = document.At(document.Position);
        if (index >= 0 && document.Sequence.Segments[index] is { VideoRemoved: false } segment)
        {
            var resolved = AtPlayhead(segment, index);
            if (Contains(ElementSize(frame, null, resolved), PlacementOf(resolved.Effects)))
                return null;
        }
        return layers.Where(item => item.BehindVideo).Reverse().FirstOrDefault(item => Contains(ElementSize(frame, item), PlacementOf(item)));

        bool Contains(Size size, Placement placement)
        {
            var box = BoundsOf(frame, size, placement);
            double angle = placement.Angle * Math.PI / 180;
            double dx = cursor.X - box.X - box.Width / 2, dy = cursor.Y - box.Y - box.Height / 2;
            return Math.Abs(dx * Math.Cos(angle) + dy * Math.Sin(angle)) <= box.Width / 2 &&
                Math.Abs(dy * Math.Cos(angle) - dx * Math.Sin(angle)) <= box.Height / 2;
        }
    }

    private async void PrepareLiveSelection()
    {
        if (closed || scrubbing || CurrentPlacement() == null || playWhenReady) return;
        var sequence = document.Sequence;
        var position = document.Position;
        if (liveFrame?.Sequence == sequence && liveFrame.Position == position || liveRequest != null) return;
        var index = document.At(position);
        var overlays = VisibleViewportLayers().ToArray();
        foreach (var overlay in overlays.Where(item => item.Kind == ElementKind.Image)) ViewportImage(overlay.Value);
        var video = index >= 0 && !sequence.Segments[index].VideoRemoved ? AtPlayhead(sequence.Segments[index], index) : null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        liveRequest = request;
        try
        {
            BitmapImage? image = null;
            if (video != null)
            {
                var sourceTime = video.SourceAt(position - document.StartOf(index));
                if (sourceTime >= video.Out) sourceTime = video.Out - TimeSpan.FromTicks(1);
                var fx = video.Effects;
                image = fx.Brightness == 0 && fx.Saturation == 1 && fx.Contrast == 1 && !video.VideoEffects.Any(effect => effect.Enabled)
                    ? await MonitorFrameAsync(video.Source, sourceTime, request.Token)
                    : await DecodeAsync(await renderer.FrameAsync(video.Source, sourceTime, Math.Max(2, video.Source.Width / previewDivisor),
                        Math.Max(2, video.Source.Height / previewDivisor), request.Token, fx, video.VideoEffects));
            }
            var overlayFrames = new Dictionary<Guid, BitmapImage>();
            foreach (var overlay in overlays.Where(item => item.VisualMedia != null))
                overlayFrames[overlay.Id] = await MonitorFrameAsync(overlay.VisualMedia!,
                    overlay.SourceOffset + (position - overlay.Start) * overlay.PlaybackRate, request.Token);
            if (request.IsCancellationRequested || document.Position != position ||
                document.Sequence != sequence && !keepLiveUntilRendered) return;
            liveFrame = new(sequence, position, video, image, overlayFrames);
            if (livePlacement is { } pending)
            {
                ShowLivePreview(pending);
                UpdateViewportTransform();
            }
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
            var picture = livePictures.FirstOrDefault(picture => picture.Element?.Id == liveElement);
            if (picture?.Visual is Viewbox { Child: TextBlock text } && inspectorCaption?.TextStyle is { } style)
            {
                text.CharacterSpacing = style.LetterSpacing;
                text.LineHeight = text.FontSize * style.LineSpacing / 100;
                PositionLiveScene();
                return;
            }
            if (picture != null)
            {
                if (inspectorOpacity.HasValue) picture.Visual.Opacity = inspectorOpacity.Value;
                ApplyLivePlacement(picture, placement);
            }
            return;
        }
        else
        {
            heldLivePicture = false;
            LiveScene.Children.Clear();
            livePictures.Clear();
            liveElement = selectedElement;
            var layers = VisibleViewportLayers().ToArray();
            foreach (var item in layers.Where(item => item.BehindVideo)) AddLayer(item);
            if (frame.Video is { } video)
            {
                var fx = video.Effects;
                AddPicture(null, new Image { Source = frame.Image, Stretch = Stretch.Fill, Opacity = video.Appearance.Opacity },
                    PlacementOf(fx));
            }
            foreach (var item in layers.Where(item => !item.BehindVideo)) AddLayer(item);
            LiveViewport.Visibility = Visibility.Visible;
        }
        PositionLiveScene();

        void AddLayer(EditElement item)
        {
            FrameworkElement view = item.Kind switch
            {
                ElementKind.Image => new Image { Source = ViewportImage(item.Value), Stretch = Stretch.Fill },
                ElementKind.Video => new Image { Source = frame.OverlayFrames.GetValueOrDefault(item.Id), Stretch = Stretch.Fill },
                _ => new Viewbox { Stretch = Stretch.Fill, Child = ViewportCaption(inspectorCaption is { } draft && draft.Id == item.Id ? draft : item, 40) }
            };
            view.Opacity = item.Appearance.Opacity;
            AddPicture(item, view, PlacementOf(item));
        }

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
            if (picture.Element?.Id == liveElement && inspectorOpacity.HasValue) picture.Visual.Opacity = inspectorOpacity.Value;
            var element = inspectorCaption != null && inspectorCaption.Id == picture.Element?.Id ? inspectorCaption : picture.Element;
            var size = ElementSize(local, element, active.Video);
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
        transform.ScaleX = placement.Width * (placement.FlipX ? -1 : 1);
        transform.ScaleY = placement.Height * (placement.FlipY ? -1 : 1);
        transform.Rotation = placement.Angle;
        transform.TranslateX = placement.X * LiveScene.Width;
        transform.TranslateY = placement.Y * LiveScene.Height;
    }

    private void HoldLivePreview()
    {
        keepLiveUntilRendered = livePlacement != null;
    }

    private void PreviewInspectorTransform(VideoAdjustment original, VideoAdjustment draft)
    {
        if (!TryStartInspectorPreview()) return;
        double sizeRatio = draft.Scale / original.Scale;
        inspectorPlacement = new(draft.X, draft.Y, draft.ScaleX * sizeRatio, draft.ScaleY * sizeRatio,
            draft.Rotation, draft.AspectLocked, draft.FlipX, draft.FlipY);
        ShowLivePreview(inspectorPlacement);
        UpdateViewportTransform();
    }

    private void PreviewInspectorCaption(EditElement draft)
    {
        if (!TryStartInspectorPreview()) return;
        inspectorCaption = AtPlayhead(draft);
        inspectorPlacement = PlacementOf(inspectorCaption);
        ShowLivePreview(inspectorPlacement);
        UpdateViewportTransform();
    }

    private void PreviewInspectorOpacity(double value)
    {
        if (!TryStartInspectorPreview() || CurrentPlacement() is not { } placement) return;
        inspectorOpacity = value;
        ShowLivePreview(inspectorPlacement = placement);
    }

    private void PreviewInspectorFrame(EditSequence draft)
    {
        if (!TryStartInspectorPreview(prepareLayers: false)) return;
        inspectorDraft = draft;
        if (inspectorFrameRequest == null) RenderInspectorFrames();
    }

    private async void RenderInspectorFrames()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        inspectorFrameRequest = request;
        var position = document.Position;
        try
        {
            // Keep at most one render in flight and replace queued drafts with the newest pointer value.
            while (inspectorDraft is { } draft && !request.IsCancellationRequested)
            {
                inspectorDraft = null;
                try
                {
                    var picture = await DecodeAsync(await renderer.RenderInspectorFrameAsync(draft, position, previewDivisor, request.Token));
                    if (request.IsCancellationRequested || position != document.Position) break;
                    InspectorFrame.Source = picture;
                    InspectorFrame.Visibility = Visibility.Visible;
                    UpdateViewportTransform();
                }
                catch (InvalidDataException ex) { Log.Error("Editor inspector preview", ex); }
                if (inspectorDraft != null) await Task.Delay(32, request.Token);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error("Editor inspector preview", ex); }
        finally
        {
            inspectorFrameRequest = null;
            if (!closed && inspectorDraft != null) RenderInspectorFrames();
        }
    }

    private bool TryStartInspectorPreview(bool prepareLayers = true)
    {
        if (closed || scrubbing || previewFullscreen) return false;
        if (inspectorVisualDragging) return true;
        if (SelectedElement() == null && selectedAudio == null) transformSegment = document.Selection;
        if (CurrentPlacement() == null) return false;
        player.Pause();
        playWhenReady = false;
        if (keepLiveUntilRendered) ClearLivePreview(preservePicture: true);
        inspectorVisualDragging = true;
        if (prepareLayers) PrepareLiveSelection();
        UpdateTransport();
        return true;
    }

    private void FinishInspectorPreview(bool changed)
    {
        if (!inspectorVisualDragging) return;
        inspectorVisualDragging = false;
        if (changed)
        {
            HoldLivePreview();
            keepLiveUntilRendered |= inspectorFrameRequest != null || InspectorFrame.Visibility == Visibility.Visible;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed && keepLiveUntilRendered && committedLiveSequence == null)
                {
                    ClearLivePreview();
                    UpdateViewportTransform();
                }
            });
        }
        else
        {
            ClearLivePreview();
            UpdateViewportTransform();
        }
    }

    private void RefreshInspectorEdit()
    {
        if (keepLiveUntilRendered) committedLiveSequence = document.Sequence;
        RefreshEdit(refreshInspector: false);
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
            if (!closed && transformGesture == null && !inspectorVisualDragging &&
                ReferenceEquals(stream, previewStream) && OpenedBlockContainsPosition())
                ClearLivePreview();
        }
    }

    private void ClearLivePreview(bool preservePicture = false)
    {
        liveRequest?.Cancel();
        liveRequest = null;
        livePlacement = null;
        inspectorPlacement = null;
        inspectorCaption = null;
        inspectorOpacity = null;
        inspectorVisualDragging = false;
        inspectorDraft = null;
        inspectorFrameRequest?.Cancel();
        InspectorFrame.Visibility = Visibility.Collapsed;
        InspectorFrame.Source = null;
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
