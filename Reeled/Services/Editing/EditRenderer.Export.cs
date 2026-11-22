using System.Collections.Immutable;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    public Task PreviewAsync(EditSequence sequence, string outputPath, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (sequence.Segments.IsDefaultOrEmpty) throw new ArgumentException("The timeline is empty.");
        var source = sequence.Segments[0].Source;
        double scale = Math.Min(1, 640d / Math.Max(source.Width, source.Height));
        return RenderAsync(sequence, outputPath, new ExportOptions
        {
            Encoder = VideoEncoder.Software, Width = Even(source.Width * scale), Height = Even(source.Height * scale),
            FrameRate = Math.Min(30, source.FrameRate), Quality = 28, AudioKbps = 96
        }, progress, ct);
    }

    public async Task RenderAsync(EditSequence sequence, string outputPath, ExportOptions options,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        outputPath = Path.GetFullPath(outputPath);
        Validate(sequence, outputPath, options);
        string ffmpeg = Ffmpeg;
        var encoder = options.Encoder;
        if (encoder == VideoEncoder.Auto)
        {
            var choices = await GetEncodersAsync(options.Container, ct).ConfigureAwait(false);
            if (choices.IsEmpty) throw new InvalidOperationException("No usable encoder is available for this format.");
            encoder = choices[0];
        }
        var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".reeled-{Guid.NewGuid():N}.tmp");
        var graphFile = Path.Combine(Path.GetTempPath(), $"reeled-{Guid.NewGuid():N}.ffgraph");
        try
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-v", "error", "-y", "-filter_complex_threads", "2" };
            foreach (var segment in sequence.Segments)
                args.AddRange(["-ss", Number(segment.In.TotalSeconds), "-t", Number(segment.Duration.TotalSeconds),
                    "-threads", "2", "-i", Path.GetFullPath(segment.Source.Path)]);
            await File.WriteAllTextAsync(graphFile, BuildGraph(sequence.Segments, options), ct).ConfigureAwait(false);
            args.AddRange(["-/filter_complex", graphFile, "-map", "[video]", "-map", "[audio]", "-map_metadata", "-1"]);
            double seconds = sequence.Duration.TotalSeconds;
            long budget = checked((long)(options.TargetSizeMb * 1048576d));
            int videoRate = options.VideoKbps;
            if (budget > 0)
                videoRate = (int)Math.Min(500000, (budget * 8d / seconds / 1000 * .94) - options.AudioKbps);
            double reported = 0;
            void Report(double fraction)
            {
                if (fraction <= reported) return;
                progress?.Report(fraction);
                reported = fraction;
            }
            for (int attempt = 0; ; attempt++)
            {
                if (budget > 0 && videoRate < 30)
                    throw new InvalidOperationException("The target size is too small for this duration and audio bitrate.");
                var pass = new List<string>(args);
                AddEncoding(pass, options, encoder, videoRate);
                pass.AddRange(["-progress", "pipe:1", "-nostats", temporary]);
                try
                {
                    await RunAsync(ffmpeg, pass, async stream =>
                    {
                        using var lines = new StreamReader(stream);
                        while (await lines.ReadLineAsync().ConfigureAwait(false) is { } line)
                        {
                            if (!line.StartsWith("out_time_us=", StringComparison.Ordinal)) continue;
                            double fraction = Math.Clamp(Parse(line[12..]) / 1e6 / seconds, 0, 1);
                            Report(Math.Min(.99, budget > 0 ? 1 - Math.Pow(.2, attempt) * (1 - .8 * fraction) : fraction));
                        }
                    }, ct).ConfigureAwait(false);
                }
                catch (InvalidDataException) when (encoder != VideoEncoder.Software && options.Encoder == VideoEncoder.Auto)
                {
                    encoder = VideoEncoder.Software;
                    continue;
                }
                long bytes = new FileInfo(temporary).Length;
                if (budget == 0 || bytes <= budget) break;
                if (attempt >= 2) throw new InvalidOperationException("The rendered file exceeds the target size. Increase the target or reduce the audio bitrate.");
                videoRate = (int)((videoRate + options.AudioKbps) * (budget / (double)bytes) * .90 - options.AudioKbps);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, outputPath, overwrite: true);
            progress?.Report(1);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(graphFile);
        }
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);

    private static void Validate(EditSequence sequence, string outputPath, ExportOptions options)
    {
        if (sequence.Segments.IsDefaultOrEmpty) throw new ArgumentException("The timeline is empty.");
        if (options.AudioKbps is < 8 or > 512 || options.VideoKbps is < 0 or > 500000 ||
            options.Quality is < 0 or > 51 || !double.IsFinite(options.FrameRate) || options.FrameRate is < 0 or > 1000 ||
            !double.IsFinite(options.TargetSizeMb) || options.TargetSizeMb < 0 ||
            options.Width is < 0 or > 16384 || options.Height is < 0 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid export settings.");
        foreach (var s in sequence.Segments)
        {
            if (s.In < TimeSpan.Zero || s.Out > s.Source.Duration || s.Duration <= TimeSpan.Zero)
                throw new ArgumentException("A clip has an invalid source range.");
            if (string.Equals(outputPath, Path.GetFullPath(s.Source.Path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose an export path different from the source clips.");
            if (s.Tracks.Any(t => !double.IsFinite(t.Gain) || t.Gain < 0 ||
                !s.Source.AudioStreams.Any(a => a.StreamIndex == t.StreamIndex)) ||
                s.Tracks.DistinctBy(t => t.StreamIndex).Count() != s.Tracks.Length)
                throw new ArgumentException("A clip contains an invalid audio track setting.");
        }
    }

    private static string BuildGraph(ImmutableArray<EditSegment> segments, ExportOptions options)
    {
        var source = segments[0].Source;
        double aspect = (double)source.Width / source.Height;
        int width = Even(options.Width > 0 ? options.Width : options.Height > 0 ? options.Height * aspect : source.Width);
        int height = Even(options.Height > 0 ? options.Height : width / aspect);
        string fps = Number(options.FrameRate > 0 ? options.FrameRate : source.FrameRate);
        var graph = new List<string>();
        var inputs = new System.Text.StringBuilder();
        for (int i = 0; i < segments.Length; i++)
        {
            var s = segments[i];
            string duration = Number(s.Duration.TotalSeconds);
            double scale = Math.Min((double)width / s.Source.Width, (double)height / s.Source.Height);
            graph.Add($"[{i}:{s.Source.VideoStreamIndex}]setpts=PTS-STARTPTS,scale={Even(s.Source.Width * scale)}:{Even(s.Source.Height * scale)}," +
                $"setsar=1,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,format=yuv420p,fps={fps},tpad=stop_mode=clone:stop_duration={duration},trim=duration={duration},settb=AVTB[v{i}]");
            bool solo = s.Tracks.Any(t => t.Solo);
            var active = s.Tracks.Where(t => !t.Muted && (!solo || t.Solo) && t.Gain > 0).ToArray();
            var tracks = new System.Text.StringBuilder();
            foreach (var t in active)
            {
                string label = $"[a{i}_{t.StreamIndex}]";
                graph.Add($"[{i}:{t.StreamIndex}]aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo," +
                    $"volume={Number(t.Gain)},apad,atrim=duration={duration}{label}");
                tracks.Append(label);
            }
            if (active.Length == 0) graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={duration}[a{i}]");
            else graph.Add($"{tracks}amix=inputs={active.Length}:normalize=0[a{i}]");
            inputs.Append($"[v{i}][a{i}]");
        }
        graph.Add($"{inputs}concat=n={segments.Length}:v=1:a=1[video][audio]");
        return string.Join(";\n", graph);
    }

    private static void AddEncoding(List<string> args, ExportOptions o, VideoEncoder encoder, int rate)
    {
        args.AddRange(["-c:v", Codec(o.Container, encoder), "-threads", "4"]);
        if (o.Container == ExportContainer.WebM && encoder == VideoEncoder.Software)
            args.AddRange(["-row-mt", "1", "-cpu-used", "4"]);
        if (o.Container == ExportContainer.Mp4 && encoder == VideoEncoder.Software)
            args.AddRange(["-preset", "veryfast"]);
        if (rate > 0) args.AddRange(["-b:v", $"{rate}k"]);
        else
        {
            string q = Number(o.Quality);
            switch (encoder)
            {
                case VideoEncoder.Software:
                    args.AddRange(["-crf", q]);
                    if (o.Container == ExportContainer.WebM) args.AddRange(["-b:v", "0"]);
                    break;
                case VideoEncoder.Nvenc: args.AddRange(["-rc", "vbr", "-cq", q, "-b:v", "0"]); break;
                case VideoEncoder.Amf: args.AddRange(["-rc", "cqp", "-qp_i", q, "-qp_p", q]); break;
                case VideoEncoder.Qsv: args.AddRange(["-global_quality", q]); break;
            }
        }
        args.AddRange(["-c:a", o.Container == ExportContainer.Mp4 ? "aac" : "libopus",
            "-b:a", $"{o.AudioKbps}k", "-ar", "48000", "-ac", "2"]);
        if (o.Container == ExportContainer.Mp4) args.AddRange(["-movflags", "+faststart"]);
        args.AddRange(["-f", o.Container == ExportContainer.Mp4 ? "mp4" : "webm"]);
    }
}
