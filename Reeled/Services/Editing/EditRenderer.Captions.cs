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

    private readonly Dictionary<(string Text, CaptionStyle Style, LayerAppearance Appearance), Task<CaptionPicture>> captionPictures = [];

    internal async Task<CaptionPicture> CaptionPictureAsync(EditElement item, CancellationToken ct)
    {
        var key = (item.Value, item.TextStyle ?? CaptionStyle.Default, item.Appearance with { Opacity = 1 });
        Task<CaptionPicture> task;
        lock (captionPictures)
        {
            if (!captionPictures.TryGetValue(key, out task!))
            {
                if (captionPictures.Count >= 12) captionPictures.Remove(captionPictures.Keys.First());
                captionPictures[key] = task = RenderCaptionAsync(key.Value, key.Item2, key.Item3);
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

    private static async Task<CaptionPicture> RenderCaptionAsync(string text, CaptionStyle style, LayerAppearance appearance)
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
            return PaintCaption(rgba, width, height, style, appearance);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static CaptionPicture PaintCaption(byte[] source, int stride, int rows, CaptionStyle style, LayerAppearance appearance)
    {
        if (source.Length != rows * stride * 4) throw new InvalidDataException("The caption mask has an unexpected size.");
        int left = stride, top = rows, right = -1, bottom = -1;
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < stride; x++)
        {
            if (source[(y * stride + x) * 4 + 3] == 0) continue;
            left = Math.Min(x, left);
            top = Math.Min(y, top);
            right = Math.Max(x, right);
            bottom = Math.Max(y, bottom);
        }
        if (right < 0) return new(new byte[16], 2, 2);
        int baseline = (int)Math.Round(CaptionAss.FontSize * style.Baseline / 100d);
        int width = right - left + 1, inkHeight = bottom - top + 1;
        int height = inkHeight + 2 * Math.Abs(baseline);
        var result = new byte[width * height * 4];
        var fill = Ramp(appearance.Fill ?? new(style.Rgb));
        var border = Ramp(appearance.Stroke ?? new(0));
        var background = Ramp(appearance.Background ?? new(0));
        var shadow = Ramp(appearance.Shadow ?? new(0));
        for (int y = 0; y < inkHeight; y++)
        for (int x = 0; x < width; x++)
        {
            int i = ((y + top) * stride + x + left) * 4;
            if (source[i + 3] == 0) continue;
            int j = ((y + Math.Abs(baseline) - baseline) * width + x) * 4;
            int neutral = Math.Min(source[i], Math.Min(source[i + 1], source[i + 2]));
            int red = source[i] - neutral, green = source[i + 1] - neutral, blue = source[i + 2] - neutral;
            int sum = red + green + blue;
            uint a = green > 0 ? fill(x, y) : 0;
            uint b = red > 0 ? border(x, y) : 0;
            uint c = blue > 0 ? background(x, y) : 0;
            uint d = sum == 0 ? shadow(x, y) : 0;
            for (int channel = 0; channel < 3; channel++)
            {
                int shift = 16 - 8 * channel;
                uint Component(uint color) => color >> shift & 255;
                result[j + channel] = (byte)(sum == 0 ? Component(d) :
                    (Component(a) * green + Component(b) * red + Component(c) * blue) / sum);
            }
            result[j + 3] = source[i + 3];
        }
        return new(result, width, height);

        Func<int, int, uint> Ramp(LayerPaint paint)
        {
            if (!paint.IsGradient) return (_, _) => paint.Color;
            var stops = paint.Points().ToArray();
            var (dx, dy) = paint.Direction();
            return (x, y) =>
            {
                double t = Math.Clamp(.5 + ((x / (double)Math.Max(1, width - 1) - .5) * dx +
                    (y / (double)Math.Max(1, inkHeight - 1) - .5) * dy) / (Math.Abs(dx) + Math.Abs(dy)), 0, 1);
                int next = 1;
                while (next < stops.Length - 1 && t > stops[next].Position) next++;
                var left = stops[next - 1];
                var right = stops[next];
                var part = (t - left.Position) / (right.Position - left.Position);
                uint Channel(int shift)
                {
                    double a = left.Color >> shift & 255, b = right.Color >> shift & 255;
                    return (uint)Math.Round(a + (b - a) * part) << shift;
                }
                return Channel(16) | Channel(8) | Channel(0);
            };
        }
    }
}
