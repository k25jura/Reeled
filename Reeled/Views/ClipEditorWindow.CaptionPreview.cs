using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Windows.Graphics.Imaging;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record CaptionPreview(SoftwareBitmapSource Source, int Width, int Height);
    private readonly Dictionary<(string, CaptionStyle, LayerAppearance), CaptionPreview> captionPreviews = [];
    private readonly HashSet<(string, CaptionStyle, LayerAppearance)> loadingCaptionPreviews = [];

    private static (string, CaptionStyle, LayerAppearance) CaptionPreviewKey(EditElement item) =>
        (item.Value, item.TextStyle ?? CaptionStyle.Default, item.Appearance with { Opacity = 1 });

    private CaptionPreview? GetCaptionPreview(EditElement item)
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
            var bgra = await Task.Run(() => ToPremultipliedBgra(picture.Rgba), lifetime.Token);
            if (closed) return;
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8,
                picture.Width, picture.Height, BitmapAlphaMode.Premultiplied);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            if (closed) return;
            if (captionPreviews.Count >= 12) captionPreviews.Remove(captionPreviews.Keys.First());
            captionPreviews[key] = new(source, picture.Width, picture.Height);
            foreach (var visual in livePictures)
                if (visual is { Element: { Kind: ElementKind.Text } caption, Visual: Microsoft.UI.Xaml.Controls.Image image } &&
                    CaptionPreviewKey(caption) == key) image.Source = source;
            PositionLiveScene();
            UpdateViewportTransform();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Helpers.Log.Error("Editor caption bounds", ex); }
        finally { loadingCaptionPreviews.Remove(key); }
    }

    private static byte[] ToPremultipliedBgra(byte[] rgba)
    {
        var result = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            result[i] = (byte)(rgba[i + 2] * alpha / 255);
            result[i + 1] = (byte)(rgba[i + 1] * alpha / 255);
            result[i + 2] = (byte)(rgba[i] * alpha / 255);
            result[i + 3] = (byte)alpha;
        }
        return result;
    }
}
