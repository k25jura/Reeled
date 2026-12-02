using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    public Task PreviewAsync(EditSequence sequence, string outputPath, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (sequence.Duration <= TimeSpan.Zero) throw new ArgumentException("The timeline is empty.");
        return RenderAsync(sequence, outputPath, PreviewOptions(sequence), progress, ct);
    }

    internal static ExportOptions PreviewOptions(EditSequence sequence, int divisor = 1)
    {
        var source = sequence.PrimarySource;
        var (width, height, fps) = FrameSize(source, sequence.Canvas.Width, sequence.Canvas.Height, sequence.Canvas.FrameRate);
        return new ExportOptions
        {
            IsPreview = true, Encoder = VideoEncoder.Auto, Width = Even(width / (double)divisor),
            Height = Even(height / (double)divisor), FrameRate = Math.Min(60, fps), Quality = 20, AudioKbps = 160
        };
    }

    internal Task RenderPreviewBufferAsync(EditSequence sequence, string path, ExportOptions options, CancellationToken ct) =>
        RenderAsync(sequence, path, options with { Encoder = VideoEncoder.Software, IsPreviewBuffer = true }, ct: ct);

    internal async Task<byte[]> RenderInspectorFrameAsync(EditSequence sequence, TimeSpan position, int divisor, CancellationToken ct)
    {
        var options = PreviewOptions(sequence, divisor);
        var frame = TimeSpan.FromSeconds(1 / options.FrameRate);
        var start = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Math.Max(0, (sequence.Duration - frame).Ticks)));
        var end = start + frame * 2;
        if (end > sequence.Duration) end = sequence.Duration;
        var slice = PreviewWindow.Slice(sequence with { Elements = [.. sequence.Elements.Where(item => item.Kind != ElementKind.Audio)],
            SoloAddedAudio = true }, start, end, start);
        var working = Path.Combine(Path.GetTempPath(), $"reeled-render-{Guid.NewGuid():N}");
        try
        {
            var args = await BuildRenderArgumentsAsync(slice, options, working, ct, pictureOnly: true).ConfigureAwait(false);
            args.AddRange(["-map", "[video]", "-frames:v", "1", "-c:v", "png", "-threads:v", "1", "-f", "image2pipe", "pipe:1"]);
            var image = await CaptureAsync(Ffmpeg, args, ct, working).ConfigureAwait(false);
            return image.Length > 0 ? image : throw new InvalidDataException("No frame was rendered for the inspector preview.");
        }
        finally
        {
            if (Directory.Exists(working)) Directory.Delete(working, recursive: true);
        }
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
        var working = Path.Combine(Path.GetTempPath(), $"reeled-render-{Guid.NewGuid():N}");
        try
        {
            var args = await BuildRenderArgumentsAsync(sequence, options, working, ct).ConfigureAwait(false);
            args.AddRange(["-map", "[video]", "-map", "[audio]", "-map_metadata", "-1"]);
            if (sequence.PreviewPreroll > TimeSpan.Zero) args.AddRange(["-ss", Number(sequence.PreviewPreroll.TotalSeconds)]);
            double seconds = (sequence.Duration - sequence.PreviewPreroll).TotalSeconds;
            args.AddRange(["-t", Number(seconds)]);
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
                    }, ct, working).ConfigureAwait(false);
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
            if (Directory.Exists(working)) Directory.Delete(working, recursive: true);
        }
    }

    private static async Task<List<string>> BuildRenderArgumentsAsync(EditSequence sequence, ExportOptions options,
        string working, CancellationToken ct, bool pictureOnly = false)
    {
        Directory.CreateDirectory(working);
        var graphFile = Path.Combine(working, "graph.ffgraph");
        var args = new List<string> { "-nostdin", "-hide_banner", "-v", "error", "-y", "-filter_complex_threads", "2" };
        foreach (var segment in sequence.Segments)
        {
            var preroll = VideoReadPreroll(segment);
            args.AddRange(["-ss", Number((segment.In - preroll).TotalSeconds), "-t", Number((segment.SourceDuration + preroll).TotalSeconds),
                "-threads", "2", "-i", Path.GetFullPath(segment.Source.Path)]);
        }
        bool soloAddedAudio = sequence.HasSoloedAddedAudio;
        var timelineDuration = sequence.Duration;
        var elements = sequence.Elements.Where(item => item.Start < timelineDuration &&
            (item.Kind != ElementKind.Audio || (!item.AudioMuted && (!soloAddedAudio || item.AudioSolo) && item.Gain > 0)))
            .OrderBy(item => item.Kind != ElementKind.Audio && !item.BehindVideo).ToArray();
        foreach (var (item, index) in elements.Select((item, index) => (item, index)))
        {
            if (item.Kind == ElementKind.Text)
            {
                var style = item.TextStyle ?? CaptionStyle.Default;
                if (CaptionAss.Required(style, item.Appearance))
                {
                    var (width, height, _) = FrameSize(sequence.PrimarySource, options.Width, options.Height, options.FrameRate);
                    await File.WriteAllTextAsync(Path.Combine(working, $"caption{index}.ass"), CaptionAss.Create(item, width, height), ct).ConfigureAwait(false);
                    continue;
                }
                var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
                var font = Path.Combine(fonts, style.FileName);
                if (!File.Exists(font)) font = Path.Combine(fonts, CaptionStyle.Default.FileName);
                File.Copy(font, Path.Combine(working, $"font{index}.ttf"));
                await File.WriteAllTextAsync(Path.Combine(working, $"text{index}.txt"), style.FormatText(item.Value), ct).ConfigureAwait(false);
            }
            else if (item.Kind is ElementKind.Audio or ElementKind.Video)
                args.AddRange(["-ss", Number(item.SourceOffset.TotalSeconds), "-t", Number(item.Length.TotalSeconds * item.PlaybackRate), "-i", item.Value]);
            else args.AddRange(["-i", item.Value]);
        }
        string graph = BuildGraph(sequence, options, elements);
        if (pictureOnly) graph += ";[audio]anullsink";
        await File.WriteAllTextAsync(graphFile, graph, ct).ConfigureAwait(false);
        args.AddRange(["-/filter_complex", graphFile]);
        return args;
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);

    internal static (int Width, int Height, double Fps) FrameSize(SourceMedia? source, int width, int height, double fps)
    {
        double aspect = (source?.Width ?? 1920) / (double)(source?.Height ?? 1080);
        int outputWidth = Even(width > 0 ? width : height > 0 ? height * aspect : source?.Width ?? 1920);
        return (outputWidth, Even(height > 0 ? height : outputWidth / aspect), fps > 0 ? fps : source?.FrameRate ?? 30);
    }

    private static void Validate(EditSequence sequence, string outputPath, ExportOptions options)
    {
        if (sequence.Duration <= TimeSpan.Zero) throw new ArgumentException("The timeline is empty.");
        if (options.AudioKbps is < 8 or > 512 || options.VideoKbps is < 0 or > 500000 ||
            options.Quality is < 0 or > 51 || !double.IsFinite(options.FrameRate) || options.FrameRate is < 0 or > 1000 ||
            !double.IsFinite(options.TargetSizeMb) || options.TargetSizeMb < 0 ||
            options.Width is < 0 or > 16384 || options.Height is < 0 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid export settings.");
        foreach (var s in sequence.Segments)
        {
            if (s.In < TimeSpan.Zero || s.Out > s.Source.Duration || s.SourceDuration <= TimeSpan.Zero ||
                !InRange(s.PlaybackRate, .25, 4))
                throw new ArgumentException("A clip has an invalid source range.");
            if (s.Source.Width <= 0 || s.Source.Height <= 0 || !InRange(s.Source.FrameRate, .001, 1000) ||
                !InRange(s.Effects.Brightness, -1, 1) || !InRange(s.Effects.Contrast, 0, 2) ||
                !InRange(s.Effects.Saturation, 0, 2) || !InRange(s.Effects.Scale, .1, 3) ||
                !InRange(s.Effects.X, -1, 1) || !InRange(s.Effects.Y, -1, 1) ||
                !ValidTransform(s.Effects.ScaleX, s.Effects.ScaleY, s.Effects.Rotation) ||
                !ValidAppearance(s.Appearance) || !ValidMotion(s.Keyframes, .1, 3))
                throw new ArgumentException("A clip has invalid video properties.");
            if (s.VideoEffects.Any(effect => !ValidEffect(effect, audio: false)))
                throw new ArgumentException("A clip has invalid effect settings.");
            if (string.Equals(outputPath, Path.GetFullPath(s.Source.Path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose an export path different from the source clips.");
            if (s.Tracks.Any(t => !double.IsFinite(t.Gain) || t.Gain < 0 || t.AudioEffects.Any(effect => !ValidEffect(effect, audio: true)) ||
                !s.Source.AudioStreams.Any(a => a.StreamIndex == t.StreamIndex)) ||
                s.Tracks.DistinctBy(t => t.StreamIndex).Count() != s.Tracks.Length)
                throw new ArgumentException("A clip contains an invalid audio track setting.");
        }
        foreach (var item in sequence.Elements)
        {
            if (!Enum.IsDefined(item.Kind) || item.Start < TimeSpan.Zero || item.Length <= TimeSpan.Zero ||
                item.SourceOffset < TimeSpan.Zero || item.AudioStreamIndex is < 0 || !InRange(item.X, -1, 1) || !InRange(item.Y, -1, 1) ||
                !InRange(item.Size, .01, 1) || !InRange(item.Gain, 0, item.AudioStreamIndex.HasValue ? double.MaxValue : 2) ||
                !ValidTransform(item.ScaleX, item.ScaleY, item.Rotation) || !InRange(item.PlaybackRate, .25, 4) ||
                !ValidAppearance(item.Appearance) || !ValidMotion(item.Keyframes, .01, 1) ||
                item.LayerEffects.Any(effect => !ValidEffect(effect, item.Kind == ElementKind.Audio)) ||
                item.Kind == ElementKind.Video && (item.VisualMedia == null || item.VisualMedia.Path != item.Value))
                throw new ArgumentException("An added element has invalid properties.");
            if (item.Kind == ElementKind.Text)
            {
                if (item.Value.Length > 2000) throw new ArgumentException("A text layer is too long.");
                if (item.TextStyle is { } style && (style.SystemFamily is { Length: > 255 } || style.CustomRgb is > 0xffffff ||
                    style.LetterSpacing is < 0 or > 750 || style.LineSpacing is < 70 or > 250 ||
                    !Enum.IsDefined(style.Alignment) || style.Baseline is < -200 or > 200))
                    throw new ArgumentException("A text layer has invalid font properties.");
                continue;
            }
            if (!Path.IsPathFullyQualified(item.Value) || !File.Exists(item.Value))
                throw new FileNotFoundException("An added media file is missing.", item.Value);
            if (string.Equals(outputPath, Path.GetFullPath(item.Value), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose an export path different from the project assets.");
        }
    }

    private static bool InRange(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;

    private static bool ValidAppearance(LayerAppearance appearance) => appearance != null &&
        InRange(appearance.Opacity, 0, 1) && InRange(appearance.StrokeWidth, .5, 48) && InRange(appearance.ShadowDistance, 1, 64) &&
        new[] { appearance.Fill, appearance.Stroke, appearance.Background, appearance.Shadow }.All(paint =>
            paint == null || paint.Color <= 0xffffff && paint.EndColor is not > 0xffffff && InRange(paint.Angle, 0, 360));

    private static bool ValidMotion(System.Collections.Immutable.ImmutableArray<MotionKeyframe> keys, double minimum, double maximum) =>
        !keys.IsDefault && keys.Length <= 256 && keys.Select((key, index) => key != null && key.Value is { } pose &&
            (index == 0 || keys[index - 1].Time < key.Time) && Enum.IsDefined(key.Easing) && InRange(pose.X, -1, 1) &&
            InRange(pose.Y, -1, 1) && InRange(pose.Scale, minimum, maximum) && InRange(pose.Opacity, 0, 1) &&
            ValidTransform(pose.ScaleX, pose.ScaleY, pose.Rotation)).All(valid => valid);
    private static bool ValidEffect(ClipEffect effect, bool audio) => effect.IsAudio == audio && effect.Kind switch
    {
        ClipEffectKind.Color => InRange(effect.Amount, -1, 1) && InRange(effect.Contrast, 0, 2) && InRange(effect.Saturation, 0, 2),
        ClipEffectKind.Monochrome or ClipEffectKind.Echo or ClipEffectKind.Reverb => InRange(effect.Amount, 0, 1),
        ClipEffectKind.Fisheye or ClipEffectKind.Vignette or ClipEffectKind.Sepia or ClipEffectKind.Sharpen => InRange(effect.Amount, 0, 1),
        ClipEffectKind.Blur => InRange(effect.Amount, 0, 30),
        ClipEffectKind.Pixelate => InRange(effect.Amount, 2, 80),
        ClipEffectKind.RgbSplit => InRange(effect.Amount, 0, 24),
        ClipEffectKind.Pitch => InRange(effect.Amount, -12, 12),
        ClipEffectKind.LowPass => InRange(effect.Amount, 100, 16000),
        ClipEffectKind.Mirror or ClipEffectKind.Invert => true,
        _ => false
    };
    private static bool ValidTransform(double x, double y, double angle) =>
        InRange(x, VideoAdjustment.MinimumAxisScale, VideoAdjustment.MaximumAxisScale) &&
        InRange(y, VideoAdjustment.MinimumAxisScale, VideoAdjustment.MaximumAxisScale) && InRange(angle, -180, 180);

    private static string Flip(bool x, bool y) => (x ? ",hflip" : "") + (y ? ",vflip" : "");

    private static string Rotate(double degrees)
    {
        if (degrees == 0) return "";
        var radians = Number(degrees * Math.PI / 180);
        return $",format=rgba,rotate={radians}:ow=ceil(rotw({radians})/2)*2:oh=ceil(roth({radians})/2)*2:c=black@0";
    }

    internal static void ValidateProject(EditSequence sequence)
    {
        if (sequence.Canvas.Width is < 0 or > 7680 || sequence.Canvas.Height is < 0 or > 4320 ||
            (sequence.Canvas.CustomResolution && (sequence.Canvas.Width == 0 || sequence.Canvas.Height == 0)) ||
            !InRange(sequence.Canvas.FrameRate, 0, 240))
            throw new ArgumentException("The project frame is invalid.");
        Validate(sequence, "", new ExportOptions());
        foreach (var segment in sequence.Segments)
        {
            if (!Path.IsPathFullyQualified(segment.Source.Path) || !File.Exists(segment.Source.Path))
                throw new FileNotFoundException("A project clip is missing.", segment.Source.Path);
        }
    }

    private static string BuildGraph(EditSequence sequence, ExportOptions options, EditElement[] elements)
    {
        var segments = sequence.Segments;
        bool soloAddedAudio = sequence.HasSoloedAddedAudio;
        var source = sequence.PrimarySource;
        var (width, height, frameRate) = FrameSize(source, options.Width, options.Height, options.FrameRate);
        string fps = Number(frameRate);
        var graph = new List<string>();
        bool underlays = elements.Any(item => item.Kind != ElementKind.Audio && item.BehindVideo);
        string baseColor = underlays ? "black@0" : "black";
        string baseFormat = underlays ? ",format=yuva420p" : "";
        var inputs = new System.Text.StringBuilder();
        for (int i = 0; i < segments.Length; i++)
        {
            var s = segments[i];
            string duration = Number(s.Duration.TotalSeconds);
            string preroll = Number(VideoReadPreroll(s).TotalSeconds);
            double scale = Math.Min((double)width / s.Source.Width, (double)height / s.Source.Height);
            var fx = s.Effects;
            bool custom = !s.Keyframes.IsEmpty || s.Appearance != LayerAppearance.Default;
            var motion = new MotionFilter(s.Keyframes, MotionPose.From(s), s.MotionOffset);
            string filters = VideoFilters(fx, s.VideoEffects);
            string video = $"[{i}:{s.Source.VideoStreamIndex}]settb=AVTB,setpts=(PTS-{preroll}/TB)/{Number(s.PlaybackRate)}," +
                $"scale={Even(s.Source.Width * scale * (custom ? 1 : fx.Scale * fx.ScaleX))}:{Even(s.Source.Height * scale * (custom ? 1 : fx.Scale * fx.ScaleY))}," +
                $"setsar=1,format=yuv420p{filters},tpad=stop_mode=clone:stop=-1," +
                (s.InterpolateFrames ? $"framerate=fps={fps}:interp_start=0:interp_end=255," : "") +
                $"fps={fps}:start_time=0,trim=duration={duration},settb=AVTB{baseFormat}";
            if (s.VideoRemoved)
                graph.Add($"color=c={baseColor}:s={width}x{height}:r={fps}:d={duration}{baseFormat}[v{i}]");
            else if (!custom && fx.Scale == 1 && fx.X == 0 && fx.Y == 0 && fx.ScaleX == 1 && fx.ScaleY == 1 && fx.Rotation == 0)
                graph.Add($"{video}{Flip(fx.FlipX, fx.FlipY)},pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:color={baseColor}[v{i}]");
            else
            {
                var allowance = PaintAllowance(s.Appearance, height);
                string transform = custom ? MediaAppearance(s.Appearance with { Background = null }, height) +
                    motion.Transform(1, width, height, s.Source.Width * scale + allowance, s.Source.Height * scale + allowance)
                    : Flip(fx.FlipX, fx.FlipY) + Rotate(fx.Rotation);
                graph.Add($"{video}{transform}[picture{i}]");
                var canvas = s.Appearance.Background is { } paint ? PaintCanvas(paint, width, height, fps, duration) :
                    $"color=c={baseColor}:s={width}x{height}:r={fps}:d={duration}{baseFormat}";
                graph.Add($"{canvas}[canvas{i}]");
                graph.Add($"[canvas{i}][picture{i}]overlay={motion.Position("t", width, height)}:shortest=1" +
                    (underlays ? ":format=auto" : "") + $"[v{i}]");
            }
            bool solo = s.Tracks.Any(t => !t.IsDetached && t.Solo);
            var active = soloAddedAudio ? [] :
                s.Tracks.Where(t => !t.IsDetached && !t.Muted && (!solo || t.Solo) && t.Gain > 0).ToArray();
            var tracks = new System.Text.StringBuilder();
            foreach (var t in active)
            {
                string label = $"[a{i}_{t.StreamIndex}]";
                graph.Add($"[{i}:{t.StreamIndex}]atrim=start={preroll},asetpts=PTS-STARTPTS,aresample=48000:async=1:first_pts=0{AudioSpeed(s.PlaybackRate, s.PreservePitch)},aformat=sample_fmts=fltp:channel_layouts=stereo," +
                    $"volume={Number(t.Gain)}{AudioFilters(t.AudioEffects)},apad,atrim=duration={duration}{label}");
                tracks.Append(label);
            }
            if (active.Length == 0) graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={duration}[a{i}]");
            else
            {
                graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={duration}[silence{i}]");
                graph.Add($"[silence{i}]{tracks}amix=inputs={active.Length + 1}:duration=first:normalize=0[a{i}]");
            }
            inputs.Append($"[v{i}][a{i}]");
        }
        int partCount = segments.Length;
        if (sequence.Duration > sequence.VideoDuration)
        {
            string extra = Number((sequence.Duration - sequence.VideoDuration).TotalSeconds);
            graph.Add($"color=c={baseColor}:s={width}x{height}:r={fps}:d={extra}{baseFormat}[tailv]");
            graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={extra}[taila]");
            inputs.Append("[tailv][taila]");
            partCount++;
        }
        graph.Add($"{inputs}concat=n={partCount}:v=1:a=1[basev][basea]");
        string videoLabel = "[basev]";
        if (underlays)
        {
            graph.Add($"color=c=black:s={width}x{height}:r={fps}:d={Number(sequence.Duration.TotalSeconds)}[projectbackground]");
            videoLabel = "[projectbackground]";
        }
        bool basePlaced = !underlays;
        var audioLabels = new List<string> { "[basea]" };
        int input = segments.Length;
        for (int i = 0; i < elements.Length; i++)
        {
            var item = elements[i];
            string enable = $"enable='gte(t,{Number(item.Start.TotalSeconds)})*lt(t,{Number(item.End.TotalSeconds)})'";
            if (item.Kind == ElementKind.Audio)
            {
                long samples = (long)Math.Round(item.Start.TotalSeconds * PreviewSamples.AudioRate);
                string label = $"[extra{i}]";
                string stream = item.AudioStreamIndex is int embedded ? embedded.ToString(System.Globalization.CultureInfo.InvariantCulture) : "a:0";
                graph.Add($"[{input++}:{stream}]asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo," +
                    $"volume={Number(item.Gain)}{AudioSpeed(item.PlaybackRate, item.PreservePitch)}{AudioFilters(item.LayerEffects)}," +
                    $"atrim=duration={Number(item.Length.TotalSeconds)},adelay={samples}S:all=1{label}");
                audioLabels.Add(label);
                continue;
            }
            if (!item.BehindVideo) PlaceBase();
            string next = $"[layer{i}]";
            string effects = VideoFilters(VideoAdjustment.Default, item.LayerEffects);
            bool custom = !item.Keyframes.IsEmpty || item.Appearance != LayerAppearance.Default;
            var motion = new MotionFilter(item.Keyframes, MotionPose.From(item), item.MotionOffset);
            string shift = $",setpts=PTS+{Number(item.Start.TotalSeconds)}/TB";
            string duration = Number(item.Length.TotalSeconds);
            var clock = $"(t-{Number(item.Start.TotalSeconds)})";
            if (item.Kind == ElementKind.Text)
            {
                var style = item.TextStyle ?? CaptionStyle.Default;
                int fontSize = Math.Max(2, (int)Math.Round(height * item.Size));
                uint color = style.Rgb;
                string draw = $"drawtext=fontfile=font{i}.ttf:textfile=text{i}.txt:expansion=none:fontcolor=0x{color:X6}:" +
                    $"fontsize={fontSize}:borderw={Math.Max(1, (int)Math.Round(height / 540d))}:bordercolor={(color == 0 ? "white" : "black")}";
                bool useAss = CaptionAss.Required(style, item.Appearance);
                if (!custom && !useAss && effects.Length == 0 && item.ScaleX == 1 && item.ScaleY == 1 && item.Rotation == 0 && !item.FlipX && !item.FlipY)
                {
                    graph.Add($"{videoLabel}{draw}:x=(w-tw)/2+({Number(item.X * width)}):" +
                        $"y=(h-th)/2+({Number(item.Y * height)}):{enable}{next}");
                    videoLabel = next;
                    continue;
                }
                // Render the caption once, then reuse its transparent surface for every output frame.
                var caption = useAss ? $"ass=caption{i}.ass:alpha=1{CaptionAppearance(item.Appearance, style)}" : $"{draw}:x=(w-tw)/2:y=(h-th)/2";
                string animatedTiming = motion.ChangesPicture ? $",fps={fps},tpad=stop_mode=clone:stop=-1,trim=duration={duration}" : "";
                string transform = custom ?
                    animatedTiming + motion.Transform(item.Size, width, height, width, height) + (motion.ChangesPicture ? shift : "") :
                    $",scale={Even(width * item.ScaleX)}:{Even(height * item.ScaleY)}{Flip(item.FlipX, item.FlipY)}{Rotate(item.Rotation)}";
                graph.Add($"color=c=black@0:s={width}x{height}:r=1:d=1,format=rgba,{caption}{effects}{transform}[image{i}]");
            }
            else
            {
                string stretch = item.ScaleY == item.ScaleX ? "" : $",scale=iw:max(2\\,trunc(ih*{Number(item.ScaleY / item.ScaleX)}/2)*2)";
                var inputLabel = item.Kind == ElementKind.Video ? $"[{input++}:{item.VisualMedia!.VideoStreamIndex}]" : $"[{input++}:v:0]";
                var timing = item.Kind == ElementKind.Video ? $"setpts=(PTS-STARTPTS)/{Number(item.PlaybackRate)}," +
                    (item.InterpolateFrames ? $"framerate=fps={fps}:interp_start=0:interp_end=255," : "") : "";
                if (custom)
                {
                    var allowance = PaintAllowance(item.Appearance, height);
                    var nominalWidth = width * item.Size + allowance;
                    var nominalHeight = item.VisualMedia is { } visual ? width * item.Size * visual.Height / visual.Width + allowance : height * 3d;
                    bool timed = item.Kind == ElementKind.Video || motion.ChangesPicture;
                    string hold = timed ? $",tpad=stop_mode=clone:stop=-1,fps={fps},trim=duration={duration}" : "";
                    graph.Add($"{inputLabel}{timing}scale={Even(width * item.Size)}:-2{effects}{MediaAppearance(item.Appearance, height)}{hold}" +
                        $"{motion.Transform(item.Size, width, height, nominalWidth, nominalHeight)}{(timed ? shift : "")}[image{i}]");
                }
                else
                    graph.Add($"{inputLabel}{timing}scale={Even(width * item.Size * item.ScaleX)}:-2{stretch}{effects}{Flip(item.FlipX, item.FlipY)}{Rotate(item.Rotation)}" +
                        (item.Kind == ElementKind.Video ? shift : "") + $"[image{i}]");
            }
            graph.Add($"{videoLabel}[image{i}]overlay={motion.Position(clock, width, height)}:{enable}{next}");
            videoLabel = next;
        }
        PlaceBase();
        graph.Add($"{videoLabel}null[video]");
        graph.Add($"{string.Concat(audioLabels)}amix=inputs={audioLabels.Count}:duration=first:normalize=0[audio]");
        return string.Join(";\n", graph);

        void PlaceBase()
        {
            if (basePlaced) return;
            graph.Add($"{videoLabel}[basev]overlay[compositedbase]");
            videoLabel = "[compositedbase]";
            basePlaced = true;
        }
    }

    private static TimeSpan VideoReadPreroll(EditSegment segment)
    {
        // Accurate input seeking skips the frame that already covers an in-point between frames.
        // Keep enough of the source to seed the decoder and the blend filter, including at the last frame.
        var history = TimeSpan.FromSeconds((segment.InterpolateFrames ? 3 : 2) / segment.Source.FrameRate);
        return history < segment.In ? history : segment.In;
    }

    private static string AudioSpeed(double rate, bool preservePitch)
    {
        if (rate == 1) return "";
        if (!preservePitch) return $",asetrate={Math.Round(48000 * rate)},aresample=48000";
        double first = Math.Clamp(rate, .5, 2);
        return first == rate ? $",atempo={Number(rate)}" : $",atempo={Number(first)},atempo={Number(rate / first)}";
    }

    private static string AudioFilters(IEnumerable<ClipEffect> effects) => string.Concat(effects.Where(effect => effect.Enabled).Select(effect => effect.Kind switch
    {
        ClipEffectKind.Echo => $",aecho=1:0.8:240:{Number(effect.Amount * .65)}",
        ClipEffectKind.Reverb => $",aecho=1:0.78:29|53|89|137:{Number(effect.Amount * .35)}|{Number(effect.Amount * .25)}|{Number(effect.Amount * .18)}|{Number(effect.Amount * .12)}",
        ClipEffectKind.Pitch => $",asetrate={Math.Round(48000 * Math.Pow(2, effect.Amount / 12))},aresample=48000{AudioSpeed(Math.Pow(2, -effect.Amount / 12), true)}",
        ClipEffectKind.LowPass => $",lowpass=f={Number(effect.Amount)}",
        _ => ""
    }));

    private static void AddEncoding(List<string> args, ExportOptions o, VideoEncoder encoder, int rate)
    {
        if (o.IsPreviewBuffer)
        {
            // Intra frames allow a cached block to start at any frame. PCM has no encoder delay at joins.
            args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "1",
                "-crf", Number(o.Quality), "-threads:v", "4", "-r", Number(o.FrameRate),
                "-c:a", "pcm_s16le", "-ar", PreviewSamples.AudioRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-ac", "2", "-f", "avi"]);
            return;
        }
        args.AddRange(["-c:v", Codec(o.Container, encoder), "-threads", "4"]);
        if (o.Container == ExportContainer.WebM && encoder == VideoEncoder.Software)
            args.AddRange(["-row-mt", "1", "-cpu-used", "4"]);
        if (o.Container == ExportContainer.Mp4 && encoder == VideoEncoder.Software)
            args.AddRange(["-preset", o.IsPreview ? "ultrafast" : "veryfast"]);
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
