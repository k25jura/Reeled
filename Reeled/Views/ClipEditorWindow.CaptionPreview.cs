using Reeled.Models.Editing;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record CaptionBounds(int Width, int Height);
    private readonly Dictionary<(string, CaptionStyle, LayerAppearance), CaptionBounds> captionPreviews = [];
    private readonly HashSet<(string, CaptionStyle, LayerAppearance)> loadingCaptionPreviews = [];

    private static (string, CaptionStyle, LayerAppearance) CaptionPreviewKey(EditElement item) =>
        (item.Value, item.TextStyle ?? CaptionStyle.Default, item.Appearance with { Opacity = 1 });

    private CaptionBounds? GetCaptionPreview(EditElement item)
    {
        var key = CaptionPreviewKey(item);
        if (captionPreviews.TryGetValue(key, out var preview)) return preview;
        if (loadingCaptionPreviews.Add(key)) _ = LoadCaptionPreviewAsync(item, key);
        return null;
    }

    private async Task LoadCaptionPreviewAsync(EditElement item, (string, CaptionStyle, LayerAppearance) key)
    {
        try
        {
            var picture = await renderer.CaptionPictureAsync(item, lifetime.Token);
            if (closed) return;
            if (captionPreviews.Count >= 16) captionPreviews.Remove(captionPreviews.Keys.First());
            captionPreviews[key] = new(picture.Width, picture.Height);
            PreviewCanvas?.Invalidate();
            UpdateViewportTransform();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Helpers.Log.Error("Editor caption bounds", ex); }
        finally { loadingCaptionPreviews.Remove(key); }
    }
}
