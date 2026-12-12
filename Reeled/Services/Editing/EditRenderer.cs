using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Reeled.Models.Editing;
using Reeled.Services.Sharing;
using VideoEncoder = Reeled.Models.Editing.VideoEncoder;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    internal static string Ffmpeg => FfmpegLocator.Find() ?? throw new FileNotFoundException("FFmpeg was not found.");

    private static Task<string> ResolveFfprobeAsync(CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var probe = Path.Combine(Path.GetDirectoryName(Ffmpeg)!, "ffprobe.exe");
        return File.Exists(probe) ? probe : "ffprobe.exe";
    }, ct);

    public async Task<TimeSpan> ProbeAudioDurationAsync(string path, CancellationToken ct = default)
    {
        var probe = await ResolveFfprobeAsync(ct).ConfigureAwait(false);
        var json = await CaptureAsync(probe, ["-v", "error", "-select_streams", "a:0", "-show_entries",
            "stream=duration:format=duration", "-of", "json", "-i", path], ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() == 0) throw new InvalidDataException("The file has no audio stream.");
        double duration = Parse(Text(streams[0], "duration"));
        if (duration <= 0) duration = Parse(Text(document.RootElement.GetProperty("format"), "duration"));
        if (duration <= 0 || !double.IsFinite(duration)) throw new InvalidDataException("The audio file has no duration.");
        return TimeSpan.FromSeconds(duration);
    }
    private readonly Dictionary<(string, ExportContainer), ImmutableArray<VideoEncoder>> _encoders = new();

    public async Task<SourceMedia> ProbeAsync(string path, CancellationToken ct = default)
    {
        path = Path.GetFullPath(path);
        var probe = await ResolveFfprobeAsync(ct).ConfigureAwait(false);
        var json = await CaptureAsync(probe, ["-v", "error", "-show_format", "-show_streams", "-of", "json", "-i", path], ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.FirstOrDefault(s => Text(s, "codec_type") == "video" &&
            !(s.TryGetProperty("disposition", out var d) && Text(d, "attached_pic") == "1"));
        if (video.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("The file has no video stream.");
        var audio = ImmutableArray.CreateBuilder<SourceAudio>();
        foreach (var s in streams.Where(s => Text(s, "codec_type") == "audio"))
        {
            string? name = null;
            if (s.TryGetProperty("tags", out var tags))
            {
                name = Text(tags, "title");
                if (string.IsNullOrWhiteSpace(name))
                {
                    var handler = Text(tags, "handler_name");
                    if (handler is not null && !handler.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase) &&
                        !handler.Equals("SoundHandle", StringComparison.OrdinalIgnoreCase))
                        name = handler;
                }
            }
            audio.Add(new SourceAudio(s.GetProperty("index").GetInt32(), name?.Trim() ?? ""));
        }
        double duration = Parse(Text(doc.RootElement.GetProperty("format"), "duration"));
        if (duration <= 0) duration = streams.Max(s => Parse(Text(s, "duration")));
        if (duration <= 0) throw new InvalidDataException("The file does not report a duration.");
        int width = video.GetProperty("width").GetInt32(), height = video.GetProperty("height").GetInt32();
        double sar = Ratio(Text(video, "sample_aspect_ratio"), ':');
        if (sar > 0) width = Math.Max(1, (int)Math.Round(width * sar));
        if (video.TryGetProperty("side_data_list", out var sideData) &&
            sideData.EnumerateArray().Any(d => Math.Abs(Parse(Text(d, "rotation"))) % 180 == 90))
            (width, height) = (height, width);
        double fps = Ratio(Text(video, "avg_frame_rate"), '/');
        if (fps <= 0) fps = Ratio(Text(video, "r_frame_rate"), '/');
        return new(path, TimeSpan.FromSeconds(duration), width, height, fps > 0 ? fps : 30,
            video.GetProperty("index").GetInt32(), audio.ToImmutable());
    }

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) ? value.ToString() : null;

    private static double Parse(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : 0;

    private static double Ratio(string? value, char separator)
    {
        var parts = value?.Split(separator);
        return parts?.Length == 2 && Parse(parts[1]) > 0 ? Parse(parts[0]) / Parse(parts[1]) : 0;
    }

    public async Task<ImmutableArray<VideoEncoder>> GetEncodersAsync(ExportContainer container, CancellationToken ct = default)
    {
        string ffmpeg = Ffmpeg;
        var key = (ffmpeg, container);
        lock (_encoders)
            if (_encoders.TryGetValue(key, out var found)) return found;
        var available = ImmutableArray.CreateBuilder<VideoEncoder>();
        VideoEncoder[] candidates = container == ExportContainer.Mp4
            ? [VideoEncoder.Nvenc, VideoEncoder.Amf, VideoEncoder.Qsv, VideoEncoder.Software]
            : [VideoEncoder.Qsv, VideoEncoder.Software];
        foreach (var candidate in candidates)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await CaptureAsync(ffmpeg, ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=320x240:r=30",
                    "-frames:v", "2", "-c:v", Codec(container, candidate), "-f", "null", "-"], timeout.Token).ConfigureAwait(false);
                available.Add(candidate);
            }
            catch (InvalidDataException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        ct.ThrowIfCancellationRequested();
        lock (_encoders) return _encoders[key] = available.ToImmutable();
    }

    private static string Codec(ExportContainer container, VideoEncoder encoder) => (container, encoder) switch
    {
        (ExportContainer.Mp4, VideoEncoder.Software) => "libx264",
        (ExportContainer.Mp4, VideoEncoder.Nvenc) => "h264_nvenc",
        (ExportContainer.Mp4, VideoEncoder.Amf) => "h264_amf",
        (ExportContainer.Mp4, VideoEncoder.Qsv) => "h264_qsv",
        (ExportContainer.WebM, VideoEncoder.Software) => "libvpx-vp9",
        (ExportContainer.WebM, VideoEncoder.Qsv) => "vp9_qsv",
        _ => throw new ArgumentException("The selected encoder does not support this format.")
    };
}
