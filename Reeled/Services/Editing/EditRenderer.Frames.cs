using System.Buffers.Binary;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    public Task<byte[]> ThumbnailAsync(SourceMedia source, TimeSpan time, CancellationToken ct = default) =>
        FrameAsync(source, time, 240, 135, ct, fastSeek: true);

    internal async Task<byte[]> OverlayImageAsync(string path, int maxSize, CancellationToken ct)
    {
        var image = await CaptureAsync(Ffmpeg, ["-nostdin", "-v", "error", "-filter_threads", "1", "-threads", "1", "-i", path, "-an", "-sn", "-dn", "-map", "0:v:0",
            "-frames:v", "1", "-vf", $"scale=w='min(iw,{maxSize})':h='min(ih,{maxSize})':force_original_aspect_ratio=decrease,setsar=1,format=rgba",
            "-c:v", "png", "-threads:v", "1", "-f", "image2pipe", "pipe:1"], ct).ConfigureAwait(false);
        return image.Length > 0 ? image : throw new InvalidDataException("The image has no decodable picture.");
    }

    public async Task<byte[]> FrameAsync(SourceMedia source, TimeSpan time, int width, int height, CancellationToken ct = default,
        VideoAdjustment? color = null, IReadOnlyList<ClipEffect>? effects = null, bool fastSeek = false)
    {
        double seconds = Math.Clamp(time.TotalSeconds, 0, Math.Max(0, source.Duration.TotalSeconds - 1 / source.FrameRate));
        string filter = $"scale=w='min(iw,{width})':h='min(ih,{height})':force_original_aspect_ratio=decrease";
        if (color != null || effects != null) filter += VideoFilters(color ?? VideoAdjustment.Default, effects, allowOverflow: false);
        // The MJPEG encoder requires full-range YUV, even if a source or effect outputs limited range.
        filter += ",scale=out_range=pc,format=yuvj420p";
        async Task<byte[]> Read(double position)
        {
            var args = new List<string>(24) { "-nostdin", "-v", "error", "-filter_threads", "1" };
            if (fastSeek && position > 0) args.Add("-noaccurate_seek");
            args.AddRange(["-ss", Number(position), "-threads", "2", "-i", source.Path, "-an", "-sn", "-dn",
                "-map", $"0:{source.VideoStreamIndex}", "-frames:v", "1", "-vf", filter, "-q:v", "3",
                "-c:v", "mjpeg", "-color_range", "pc", "-threads", "1", "-f", "image2pipe", "pipe:1"]);
            return await CaptureAsync(Ffmpeg, args, ct).ConfigureAwait(false);
        }
        var jpeg = await Read(seconds).ConfigureAwait(false);
        if (jpeg.Length == 0 && seconds > 0) jpeg = await Read(0).ConfigureAwait(false);
        return jpeg.Length > 0 ? jpeg : throw new InvalidDataException("The clip has no decodable thumbnail.");
    }

    private static string VideoFilters(VideoAdjustment legacy, IReadOnlyList<ClipEffect>? effects, bool allowOverflow = true)
    {
        static string ColorFilter(double brightness, double contrast, double saturation) =>
            brightness == 0 && contrast == 1 && saturation == 1 ? "" :
            $",eq=brightness={Number(brightness)}:contrast={Number(contrast)}:saturation={Number(saturation)}";
        var filters = new System.Text.StringBuilder(ColorFilter(legacy.Brightness, legacy.Contrast, legacy.Saturation));
        if (effects == null) return filters.ToString();
        foreach (var effect in effects)
        {
            if (!effect.Enabled) continue;
            filters.Append(effect.Kind switch
            {
                ClipEffectKind.Color => ColorFilter(effect.Amount, effect.Contrast, effect.Saturation),
                ClipEffectKind.Monochrome => ColorFilter(0, 1, 1 - effect.Amount),
                ClipEffectKind.Blur when effect.Amount > 0 => PadEffect(effect, allowOverflow) + $",gblur=sigma={Number(effect.Amount)}",
                ClipEffectKind.Mirror => ",hflip",
                ClipEffectKind.Invert => ",negate=negate_alpha=0",
                ClipEffectKind.Pixelate => $",pixelize=w={(int)effect.Amount}:h={(int)effect.Amount}",
                ClipEffectKind.RgbSplit => $",rgbashift=rh={(int)effect.Amount}:bh={-(int)effect.Amount}",
                ClipEffectKind.Fisheye when effect.Amount != 0 => PadEffect(effect, allowOverflow) +
                    $",lenscorrection=k1={Number(-.65 * effect.Amount)}:k2={Number(.15 * effect.Amount)}:i=bilinear:fc=black@0",
                ClipEffectKind.Vignette when effect.Amount > 0 => $",vignette=angle={Number(Math.PI * effect.Amount / 2)}",
                ClipEffectKind.Sepia => Sepia(effect.Amount),
                ClipEffectKind.Sharpen when effect.Amount > 0 => $",unsharp=5:5:{Number(2 * effect.Amount)}",
                _ => ""
            });
        }
        return filters.ToString();

        static string Sepia(double amount) => ",colorchannelmixer=" + string.Join(":", new[]
        {
            1 - amount + .393 * amount, .769 * amount, .189 * amount, 0,
            .349 * amount, 1 - amount + .686 * amount, .168 * amount, 0,
            .272 * amount, .534 * amount, 1 - amount + .131 * amount, 0
        }.Select(Number));
    }

    private static bool ExtendsPicture(ClipEffect effect) => effect.Enabled && effect.ExpandBounds &&
        effect.Amount != 0 && effect.Kind is ClipEffectKind.Blur or ClipEffectKind.Fisheye;

    private static string PadEffect(ClipEffect effect, bool allowOverflow)
    {
        if (!allowOverflow || !ExtendsPicture(effect)) return "";
        if (effect.Kind == ClipEffectKind.Fisheye)
            return ",format=rgba,pad=2*ceil(iw*0.75):2*ceil(ih*0.75):(ow-iw)/2:(oh-ih)/2:black@0";
        int margin = 2 * (int)Math.Ceiling(effect.Amount * 1.5);
        return $",format=rgba,pad=iw+{2 * margin}:ih+{2 * margin}:{margin}:{margin}:black@0";
    }

    private static double EffectDimension(double size, IEnumerable<ClipEffect> effects)
    {
        foreach (var effect in effects.Where(ExtendsPicture))
            size = effect.Kind == ClipEffectKind.Fisheye ? 2 * Math.Ceiling(size * .75) : size + 4 * Math.Ceiling(effect.Amount * 1.5);
        return size;
    }

    /// <summary>Returns absolute peak amplitude in equal time bins for one unmixed source stream.</summary>
    public Task<float[]> WaveformAsync(EditSegment segment, int streamIndex, int bins, CancellationToken ct = default)
    {
        if (!segment.Source.AudioStreams.Any(s => s.StreamIndex == streamIndex) || segment.Duration <= TimeSpan.Zero)
            throw new ArgumentException("Invalid audio range.");
        return WaveformAsync(segment.Source.Path, streamIndex, segment.In, segment.Duration, bins, ct);
    }

    internal async Task<float[]> WaveformAsync(string path, int? streamIndex, TimeSpan start, TimeSpan duration, int bins,
        CancellationToken ct)
    {
        if (bins is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(bins));
        const int rate = 8000;
        var peaks = new float[bins];
        var buffer = new byte[16385];
        long samples = Math.Max(1, (long)Math.Ceiling(duration.TotalSeconds * rate));
        await RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-ss", Number(start.TotalSeconds), "-t",
            Number(duration.TotalSeconds), "-i", path, "-map", streamIndex is int absoluteStream ? $"0:{absoluteStream}" : "0:a:0",
            "-af", $"aresample={rate}:async=1:first_pts=0", "-ac", "1", "-ar", Number(rate), "-f", "s16le", "pipe:1"],
            async stream =>
            {
                long index = 0;
                int carry = 0, count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(carry, buffer.Length - carry), ct).ConfigureAwait(false)) > 0)
                {
                    count += carry;
                    for (int i = 0; i + 1 < count; i += 2, index++)
                    {
                        int bin = (int)Math.Min(bins - 1, index * bins / samples);
                        float amplitude = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i, 2))) / 32768f;
                        peaks[bin] = Math.Max(peaks[bin], amplitude);
                    }
                    carry = count % 2;
                    if (carry != 0) buffer[0] = buffer[count - 1];
                }
            }, ct).ConfigureAwait(false);
        return peaks;
    }
}
