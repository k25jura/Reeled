using System.Buffers.Binary;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    public async Task<byte[]> ThumbnailAsync(SourceMedia source, TimeSpan time, CancellationToken ct = default)
    {
        double seconds = Math.Clamp(time.TotalSeconds, 0, Math.Max(0, source.Duration.TotalSeconds - 1 / source.FrameRate));
        async Task<byte[]> Read(double position) => await CaptureAsync(Ffmpeg, ["-nostdin", "-v", "error", "-ss",
            Number(position), "-i", source.Path, "-map", $"0:{source.VideoStreamIndex}", "-frames:v", "1",
            "-vf", "scale=240:135:force_original_aspect_ratio=decrease", "-c:v", "mjpeg", "-f", "image2pipe", "pipe:1"], ct).ConfigureAwait(false);
        var jpeg = await Read(seconds).ConfigureAwait(false);
        if (jpeg.Length == 0 && seconds > 0) jpeg = await Read(0).ConfigureAwait(false);
        return jpeg.Length > 0 ? jpeg : throw new InvalidDataException("The clip has no decodable thumbnail.");
    }

    /// <summary>Returns absolute peak amplitude in equal time bins for one unmixed source stream.</summary>
    public async Task<float[]> WaveformAsync(EditSegment segment, int streamIndex, int bins, CancellationToken ct = default)
    {
        if (bins is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(bins));
        if (!segment.Source.AudioStreams.Any(s => s.StreamIndex == streamIndex) || segment.Duration <= TimeSpan.Zero)
            throw new ArgumentException("Invalid audio range.");
        const int rate = 8000;
        var peaks = new float[bins];
        var buffer = new byte[16385];
        long samples = Math.Max(1, (long)Math.Ceiling(segment.Duration.TotalSeconds * rate));
        await RunAsync(Ffmpeg, ["-nostdin", "-v", "error", "-ss", Number(segment.In.TotalSeconds), "-t",
            Number(segment.Duration.TotalSeconds), "-i", segment.Source.Path, "-map", $"0:{streamIndex}",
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
