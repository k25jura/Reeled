using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private EditorGpuCompositor.TransformOverride? liveTransformOverride;
    private Guid? liveElement;
    private bool inspectorVisualDragging;
    private Placement? inspectorPlacement;
    private EditElement? renderedInspectorCaption;
    private double? inspectorOpacity;
    private EditSequence? inspectorDraftSequence;

    private EditSequence ActivePreviewSequence => inspectorDraftSequence ?? document.Sequence;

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

    private IEnumerable<EditElement> VisibleViewportLayers() => ActivePreviewSequence.Elements.Where(item =>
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
        PausePlayback();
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

    private void ShowLivePreview(Placement placement)
    {
        liveElement = selectedElement;
        liveTransformOverride = new EditorGpuCompositor.TransformOverride(
            placement.X, placement.Y, placement.Width, placement.Height, placement.Angle,
            placement.FlipX, placement.FlipY);
        PreviewCanvas?.Invalidate();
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
        if (SelectedElement() is not { } current || draft.Id != current.Id ||
            document.Position < draft.Start || document.Position >= draft.End) return;
        renderedInspectorCaption = draft;
        var sequence = document.Sequence;
        PreviewInspectorFrame(sequence with { Elements = sequence.Elements.Replace(current, draft) });
    }

    private void PreviewInspectorOpacity(double value)
    {
        if (!TryStartInspectorPreview() || CurrentPlacement() is not { } placement) return;
        inspectorOpacity = value;
        ShowLivePreview(inspectorPlacement = placement);
    }

    private void PreviewInspectorFrame(EditSequence draft)
    {
        if (!TryStartInspectorPreview()) return;
        inspectorDraftSequence = draft;
        compositor.SyncDecoders(draft, document.Position, playing: false);
        PreviewCanvas?.Invalidate();
        UpdateViewportTransform();
    }

    private bool TryStartInspectorPreview()
    {
        if (closed || scrubbing || previewFullscreen) return false;
        if (inspectorVisualDragging) return true;
        if (SelectedElement() == null && selectedAudio == null) transformSegment = document.Selection;
        if (CurrentPlacement() == null) return false;
        PausePlayback();
        inspectorVisualDragging = true;
        UpdateTransport();
        return true;
    }

    private void FinishInspectorPreview(bool changed)
    {
        if (!inspectorVisualDragging) return;
        inspectorVisualDragging = false;
        if (!changed)
        {
            ClearLivePreview();
            UpdateViewportTransform();
        }
    }

    private void RefreshInspectorEdit()
    {
        ClearLivePreview();
        RefreshEdit(refreshInspector: false);
    }

    private void ClearLivePreview(bool preservePicture = false)
    {
        liveElement = null;
        liveTransformOverride = null;
        inspectorPlacement = null;
        renderedInspectorCaption = null;
        inspectorOpacity = null;
        inspectorVisualDragging = false;
        inspectorDraftSequence = null;
        if (!closed) PreviewCanvas?.Invalidate();
    }
}
