using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    internal sealed record CaptionPicture(byte[] Rgba, int Width, int Height)
    {
        public async Task WritePamAsync(string path, CancellationToken ct)
        {
            await using var file = File.Create(path);
            await file.WriteAsync(Encoding.ASCII.GetBytes($"P7\nWIDTH {Width}\nHEIGHT {Height}\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n"), ct).ConfigureAwait(false);
            await file.WriteAsync(Rgba, ct).ConfigureAwait(false);
        }
    }

    private sealed record CaptionMask(byte[] Source, int Stride, int Rows, int Left, int Top, int Right, int Bottom);

    private readonly record struct CaptionMaskKey(string Text, CaptionStyle GeometryStyle, bool HasStroke, double StrokeWidth,
        bool HasBackground, bool HasShadow, double ShadowDistance, bool HideCaptionFill);

    private readonly Dictionary<(string Text, CaptionStyle Style, LayerAppearance Appearance), Task<CaptionPicture>> captionPictures = [];
    private readonly Dictionary<CaptionMaskKey, Task<CaptionMask>> captionMasks = [];

    internal async Task<CaptionPicture> CaptionPictureAsync(EditElement item, CancellationToken ct)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        var appearance = item.Appearance with { Opacity = 1 };
        var key = (item.Value, style, appearance);
        Task<CaptionPicture> task;
        lock (captionPictures)
        {
            if (!captionPictures.TryGetValue(key, out task!))
            {
                if (captionPictures.Count >= 16) captionPictures.Remove(captionPictures.Keys.First());
                captionPictures[key] = task = RenderCaptionWithCachedMaskAsync(key.Value, key.Item2, key.Item3);
            }
        }
        try { return await task.WaitAsync(ct).ConfigureAwait(false); }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            lock (captionPictures)
                if (captionPictures.TryGetValue(key, out var current) && current == task) captionPictures.Remove(key);
            throw;
        }
    }

    private async Task<CaptionPicture> RenderCaptionWithCachedMaskAsync(string text, CaptionStyle style, LayerAppearance appearance)
    {
        var maskKey = new CaptionMaskKey(text, style with { Color = CaptionColor.White, CustomRgb = null, Baseline = 0 },
            appearance.Stroke != null, appearance.Stroke != null ? appearance.StrokeWidth : 0,
            appearance.Background != null, appearance.Shadow != null, appearance.Shadow != null ? appearance.ShadowDistance : 0,
            appearance.HideCaptionFill);
        Task<CaptionMask> maskTask;
        lock (captionMasks)
        {
            if (!captionMasks.TryGetValue(maskKey, out maskTask!))
            {
                if (captionMasks.Count >= 16) captionMasks.Remove(captionMasks.Keys.First());
                captionMasks[maskKey] = maskTask = RenderCaptionMaskAsync(text, style, appearance);
            }
        }
        CaptionMask mask;
        try { mask = await maskTask.ConfigureAwait(false); }
        catch
        {
            lock (captionMasks)
                if (captionMasks.TryGetValue(maskKey, out var current) && current == maskTask) captionMasks.Remove(maskKey);
            throw;
        }
        return PaintCaption(mask, style, appearance);
    }

    private static async Task<CaptionMask> RenderCaptionMaskAsync(string text, CaptionStyle style, LayerAppearance appearance)
    {
        const int font = CaptionAss.FontSize;
        var lines = style.FormatText(text).ReplaceLineEndings("\n").Split('\n');
        int width = Math.Clamp(Even(lines.Max(line => line.Length) * font * (1.25 + Math.Max(0, style.LetterSpacing / 1000d)) + 320), 352, 12288);
        int height = Math.Clamp(Even(lines.Length * font * style.LineSpacing / 100d + 320), 352, 12288);
        // Bound memory for unusually long or heavily spaced captions.
        height = Math.Min(height, Math.Max(352, 16000000 / width / 2 * 2));
        string work = Path.Combine(Path.GetTempPath(), $"reeled-caption-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(work, "caption.ass"), CaptionAss.Create(lines, style, appearance, width, height), limit.Token)
                .ConfigureAwait(false);
            var rgba = await CaptureAsync(Ffmpeg, ["-v", "error", "-filter_threads", "1", "-f", "lavfi", "-i",
                $"color=black@0:s={width}x{height}:r=1,format=rgba", "-vf", "ass=caption.ass:alpha=1",
                "-frames:v", "1", "-pix_fmt", "rgba", "-c:v", "rawvideo", "-threads:v", "1", "-f", "rawvideo", "pipe:1"],
                limit.Token, work).ConfigureAwait(false);
            if (rgba.Length != height * width * 4) throw new InvalidDataException("The caption mask has an unexpected size.");
            ReadOnlySpan<byte> src = rgba;
            int left = width, top = height, right = -1, bottom = -1;
            for (int y = 0; y < height; y++)
            {
                int rowStart = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    if (src[rowStart + x * 4 + 3] == 0) continue;
                    if (x < left) left = x;
                    if (x > right) right = x;
                    if (y < top) top = y;
                    bottom = y;
                }
            }
            return new(rgba, width, height, left, top, right, bottom);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static CaptionPicture PaintCaption(CaptionMask mask, CaptionStyle style, LayerAppearance appearance)
    {
        if (mask.Right < 0) return new(new byte[16], 2, 2);
        ReadOnlySpan<byte> src = mask.Source;
        int stride = mask.Stride, left = mask.Left, top = mask.Top, right = mask.Right, bottom = mask.Bottom;
        int baseline = (int)Math.Round(CaptionAss.FontSize * style.Baseline / 100d);
        int inkWidth = right - left + 1, inkHeight = bottom - top + 1;
        double shadowStrength = Math.Clamp(appearance.ShadowOpacity, 0, 1);
        double blurSigma = appearance.Shadow != null ? Math.Max(0, appearance.ShadowBlur * CaptionAss.FontSize / 36.0) : 0;
        int blurPad = blurSigma >= 0.25 ? (int)Math.Ceiling(blurSigma * 2.5) : 0;
        int shadowOffset = appearance.Shadow != null ? (int)Math.Round(appearance.ShadowDistance * CaptionAss.FontSize / 36.0) : 0;
        int extraRight = blurPad > 0 ? blurPad + Math.Max(0, shadowOffset) : 0;
        int extraBottom = blurPad > 0 ? blurPad + Math.Max(0, shadowOffset) : 0;
        int width = inkWidth + blurPad + extraRight;
        int height = inkHeight + 2 * Math.Abs(baseline) + blurPad + extraBottom;
        var result = new byte[width * height * 4];
        Span<byte> dst = result;
        var fillPaint = appearance.Fill ?? new(style.Rgb);
        var borderPaint = appearance.Stroke ?? new(0);
        var bgPaint = appearance.Background ?? new(0);
        var shadowPaint = appearance.Shadow ?? new(0);

        bool fillGrad = fillPaint.IsGradient;
        bool borderGrad = borderPaint.IsGradient;
        bool bgGrad = bgPaint.IsGradient;
        bool shadowGrad = shadowPaint.IsGradient;
        var fill = fillGrad ? Ramp(fillPaint, inkWidth, inkHeight) : null;
        var border = borderGrad ? Ramp(borderPaint, inkWidth, inkHeight) : null;
        var background = bgGrad ? Ramp(bgPaint, inkWidth, inkHeight) : null;
        var shadow = shadowGrad ? Ramp(shadowPaint, width, height) : null;

        (uint Color, double Opacity) fillSolid = (fillPaint.Color, fillPaint.Opacity);
        (uint Color, double Opacity) borderSolid = (borderPaint.Color, borderPaint.Opacity);
        (uint Color, double Opacity) bgSolid = (bgPaint.Color, bgPaint.Opacity);
        (uint Color, double Opacity) shadowSolid = (shadowPaint.Color, shadowPaint.Opacity);

        int yShift = Math.Abs(baseline) - baseline + blurPad;
        int xShift = blurPad;

        if (blurPad > 0 && shadowStrength > 0.001)
        {
            // Build a blurred shadow from the foreground silhouette shifted by shadowOffset,
            // so blurred shadows work smoothly even at ShadowDistance = 0 and never blur the text itself.
            var shAlpha = new float[width * height];
            for (int y = 0; y < inkHeight; y++)
            {
                int srcRow = ((y + top) * stride + left) * 4;
                int dy = y + yShift + shadowOffset;
                if ((uint)dy >= (uint)height) continue;
                int shRow = dy * width;
                for (int x = 0; x < inkWidth; x++)
                {
                    int i = srcRow + x * 4;
                    byte alpha = src[i + 3];
                    if (alpha == 0) continue;
                    int r0 = src[i], g0 = src[i + 1], b0 = src[i + 2];
                    int neutral = r0 < g0 ? (r0 < b0 ? r0 : b0) : (g0 < b0 ? g0 : b0);
                    if ((r0 - neutral) + (g0 - neutral) + (b0 - neutral) == 0) continue;
                    int dx = x + xShift + shadowOffset;
                    if ((uint)dx < (uint)width) shAlpha[shRow + dx] = alpha / 255f;
                }
            }
            BoxBlurChannel(shAlpha, width, height, Math.Max(1, (int)Math.Round(blurSigma * 0.85)));
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                int dstRow = row * 4;
                for (int x = 0; x < width; x++)
                {
                    float sa = shAlpha[row + x];
                    if (sa <= 0.001f) continue;
                    var d = shadowGrad ? shadow!(x, y) : shadowSolid;
                    byte outA = (byte)Math.Clamp(Math.Round(sa * 255.0 * d.Opacity * shadowStrength), 0, 255);
                    if (outA == 0) continue;
                    int j = dstRow + x * 4;
                    dst[j] = (byte)(d.Color >> 16 & 255);
                    dst[j + 1] = (byte)(d.Color >> 8 & 255);
                    dst[j + 2] = (byte)(d.Color & 255);
                    dst[j + 3] = outA;
                }
            }
        }

        for (int y = 0; y < inkHeight; y++)
        {
            int srcRow = ((y + top) * stride + left) * 4;
            int dstRow = (y + yShift) * width * 4;
            for (int x = 0; x < inkWidth; x++)
            {
                int i = srcRow + x * 4;
                byte alpha = src[i + 3];
                if (alpha == 0) continue;
                int j = dstRow + (x + xShift) * 4;
                int r0 = src[i], g0 = src[i + 1], b0 = src[i + 2];
                int neutral = r0 < g0 ? (r0 < b0 ? r0 : b0) : (g0 < b0 ? g0 : b0);
                int red = r0 - neutral, green = g0 - neutral, blue = b0 - neutral;
                int sum = red + green + blue;
                if (sum == 0)
                {
                    if (blurPad > 0 || shadowStrength <= 0.001) continue;
                    var d = shadowGrad ? shadow!(x, y) : shadowSolid;
                    dst[j] = (byte)(d.Color >> 16 & 255);
                    dst[j + 1] = (byte)(d.Color >> 8 & 255);
                    dst[j + 2] = (byte)(d.Color & 255);
                    dst[j + 3] = (byte)Math.Clamp(Math.Round(alpha * d.Opacity * shadowStrength), 0, 255);
                    continue;
                }
                var a = green > 0 ? (fillGrad ? fill!(x, y) : fillSolid) : default;
                var b = red > 0 ? (borderGrad ? border!(x, y) : borderSolid) : default;
                var c = blue > 0 ? (bgGrad ? background!(x, y) : bgSolid) : default;
                double fillWeight = green * a.Opacity, borderWeight = red * b.Opacity, backgroundWeight = blue * c.Opacity;
                double weighted = fillWeight + borderWeight + backgroundWeight;
                if (weighted == 0) continue;
                double invWeighted = 1.0 / weighted;
                byte fgR = (byte)(((a.Color >> 16 & 255) * fillWeight + (b.Color >> 16 & 255) * borderWeight + (c.Color >> 16 & 255) * backgroundWeight) * invWeighted);
                byte fgG = (byte)(((a.Color >> 8 & 255) * fillWeight + (b.Color >> 8 & 255) * borderWeight + (c.Color >> 8 & 255) * backgroundWeight) * invWeighted);
                byte fgB = (byte)(((a.Color & 255) * fillWeight + (b.Color & 255) * borderWeight + (c.Color & 255) * backgroundWeight) * invWeighted);
                byte fgA = (byte)Math.Clamp(Math.Round(alpha * (weighted / sum)), 0, 255);
                if (blurPad == 0 || dst[j + 3] == 0 || fgA == 255)
                {
                    dst[j] = fgR;
                    dst[j + 1] = fgG;
                    dst[j + 2] = fgB;
                    dst[j + 3] = fgA;
                }
                else
                {
                    // Porter-Duff source-over composite foreground onto blurred shadow
                    double fa = fgA / 255.0;
                    double ba = dst[j + 3] / 255.0 * (1.0 - fa);
                    double oa = fa + ba;
                    if (oa > 0)
                    {
                        dst[j] = (byte)Math.Clamp(Math.Round((fgR * fa + dst[j] * ba) / oa), 0, 255);
                        dst[j + 1] = (byte)Math.Clamp(Math.Round((fgG * fa + dst[j + 1] * ba) / oa), 0, 255);
                        dst[j + 2] = (byte)Math.Clamp(Math.Round((fgB * fa + dst[j + 2] * ba) / oa), 0, 255);
                        dst[j + 3] = (byte)Math.Clamp(Math.Round(oa * 255.0), 0, 255);
                    }
                }
            }
        }
        return new(result, width, height);

        static Func<int, int, (uint Color, double Opacity)> Ramp(LayerPaint paint, int w, int h)
        {
            var stops = paint.Points().ToArray();
            var (dx, dy) = paint.Direction();
            double norm = Math.Abs(dx) + Math.Abs(dy);
            double horizontal = dx / norm / Math.Max(1, w - 1);
            double vertical = dy / norm / Math.Max(1, h - 1);
            double origin = .5 - .5 * (dx + dy) / norm;
            return (x, y) =>
            {
                double t = Math.Clamp(origin + x * horizontal + y * vertical, 0, 1);
                return LayerPaint.Sample(t, stops);
            };
        }
    }

    private static void BoxBlurChannel(float[] data, int width, int height, int radius)
    {
        if (radius <= 0 || width <= 1 || height <= 1) return;
        var temp = new float[data.Length];
        float inv = 1f / (2 * radius + 1);
        for (int pass = 0; pass < 3; pass++)
        {
            // Horizontal pass
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                float sum = 0;
                for (int k = -radius; k <= radius; k++)
                    sum += data[row + Math.Clamp(k, 0, width - 1)];
                for (int x = 0; x < width; x++)
                {
                    temp[row + x] = sum * inv;
                    sum += data[row + Math.Min(width - 1, x + radius + 1)] - data[row + Math.Max(0, x - radius)];
                }
            }
            // Vertical pass
            for (int x = 0; x < width; x++)
            {
                float sum = 0;
                for (int k = -radius; k <= radius; k++)
                    sum += temp[Math.Clamp(k, 0, height - 1) * width + x];
                for (int y = 0; y < height; y++)
                {
                    data[y * width + x] = sum * inv;
                    sum += temp[Math.Min(height - 1, y + radius + 1) * width + x] - temp[Math.Max(0, y - radius) * width + x];
                }
            }
        }
    }
}
