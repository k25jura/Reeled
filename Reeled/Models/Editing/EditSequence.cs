using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public sealed record SourceAudio(int StreamIndex, string Name);

public sealed record SourceMedia(string Path, TimeSpan Duration, int Width, int Height,
    double FrameRate, int VideoStreamIndex, ImmutableArray<SourceAudio> AudioStreams);

/// <summary>Gain is a linear amplitude multiplier. A muted solo track remains silent.</summary>
public sealed record TrackMix(int StreamIndex, double Gain = 1, bool Muted = false, bool Solo = false)
{
    public bool IsDetached { get; init; }
    public ImmutableArray<ClipEffect> AudioEffects { get; init; } = [];
}

public sealed record VideoAdjustment(double Brightness = 0, double Contrast = 1, double Saturation = 1,
    double X = 0, double Y = 0, double Scale = 1)
{
    public static VideoAdjustment Default { get; } = new();
    internal const double MinimumAxisScale = .001;
    internal const double MaximumAxisScale = 16;
    public double ScaleX { get; init; } = 1;
    public double ScaleY { get; init; } = 1;
    public double Rotation { get; init; }
    public bool AspectLocked { get; init; } = true;
    public bool FlipX { get; init; }
    public bool FlipY { get; init; }
}

public enum ElementKind { Audio, Image, Text, Video }
public enum CaptionFont { SegoeUI, Arial, Georgia, Consolas }
public enum CaptionColor { White, Yellow, Cyan, Black }

public sealed record CaptionStyle(CaptionFont Font = CaptionFont.SegoeUI, bool Bold = false, bool Italic = false,
    CaptionColor Color = CaptionColor.White)
{
    public static CaptionStyle Default { get; } = new();
    public string? SystemFamily { get; init; }
    public uint? CustomRgb { get; init; }
    public bool Uppercase { get; init; }
    public int LetterSpacing { get; init; }
    public int LineSpacing { get; init; } = 110;
    public CaptionAlignment Alignment { get; init; } = CaptionAlignment.Center;
    public bool Underline { get; init; }
    public bool Strikeout { get; init; }
    public int Baseline { get; init; }
    internal string FormatText(string text) => Uppercase ? text.ToUpperInvariant() : text;
    internal string Family => SystemFamily ?? (Font switch
    {
        CaptionFont.Arial => "Arial",
        CaptionFont.Georgia => "Georgia",
        CaptionFont.Consolas => "Consolas",
        _ => "Segoe UI"
    });

    internal uint Rgb => CustomRgb ?? (Color switch
    {
        CaptionColor.Yellow => 0xFDE047,
        CaptionColor.Cyan => 0x67E8F9,
        CaptionColor.Black => 0x000000,
        _ => 0xFFFFFF
    });

    internal string FileName => Font switch
    {
        CaptionFont.Arial => Bold ? Italic ? "arialbi.ttf" : "arialbd.ttf" : Italic ? "ariali.ttf" : "arial.ttf",
        CaptionFont.Georgia => Bold ? Italic ? "georgiaz.ttf" : "georgiab.ttf" : Italic ? "georgiai.ttf" : "georgia.ttf",
        CaptionFont.Consolas => Bold ? Italic ? "consolaz.ttf" : "consolab.ttf" : Italic ? "consolai.ttf" : "consola.ttf",
        _ => Bold ? Italic ? "segoeuiz.ttf" : "segoeuib.ttf" : Italic ? "segoeuii.ttf" : "segoeui.ttf"
    };
}

internal enum TimelineEditEdge { Move, Start, End }

public sealed record EditElement(Guid Id, ElementKind Kind, string Value, TimeSpan Start, TimeSpan Length,
    double X = 0, double Y = 0, double Size = .25, double Gain = 1)
{
    public TimeSpan SourceOffset { get; init; }
    public int? AudioStreamIndex { get; init; }
    public TimeSpan? AudioSourceDuration { get; init; }
    public bool AudioMuted { get; init; }
    public bool AudioSolo { get; init; }
    public ImmutableArray<ClipEffect> LayerEffects { get; init; } = [];
    public bool BehindVideo { get; init; }
    public SourceMedia? VisualMedia { get; init; }
    public double PlaybackRate { get; init; } = 1;
    public bool InterpolateFrames { get; init; }
    public bool PreservePitch { get; init; } = true;
    public CaptionStyle? TextStyle { get; init; }
    public double ScaleX { get; init; } = 1;
    public double ScaleY { get; init; } = 1;
    public double Rotation { get; init; }
    public bool AspectLocked { get; init; } = true;
    public bool FlipX { get; init; }
    public bool FlipY { get; init; }
    public LayerAppearance Appearance { get; init; } = LayerAppearance.Default;
    public ImmutableArray<MotionKeyframe> Keyframes { get; init; } = [];
    internal TimeSpan MotionOffset { get; init; }
    public TimeSpan End => Start + Length;

    internal EditElement WithTimelineTiming(TimeSpan target, TimelineEditEdge edge, TimeSpan duration)
    {
        if (edge == TimelineEditEdge.Move)
        {
            var length = Length < duration ? Length : duration;
            return this with { Start = Clamp(target, TimeSpan.Zero, duration - length), Length = length };
        }

        var minimum = TimeSpan.FromTicks(Math.Min(Math.Min(Length.Ticks, (duration - Start).Ticks),
            TimeSpan.FromMilliseconds(50).Ticks));
        if (edge == TimelineEditEdge.Start)
        {
            var end = End < duration ? End : duration;
            bool timed = Kind is ElementKind.Audio or ElementKind.Video;
            var available = timed ? SourceOffset / PlaybackRate : TimeSpan.Zero;
            var earliest = timed && available < Start ? Start - available : TimeSpan.Zero;
            var start = Clamp(target, earliest, end - minimum);
            return this with { Start = start, Length = end - start,
                SourceOffset = timed ? SourceOffset + (start - Start) * PlaybackRate : SourceOffset,
                Keyframes = MotionKeyframes.Retime(Keyframes, start - Start) };
        }

        var latest = duration;
        if (Kind is ElementKind.Audio or ElementKind.Video)
        {
            var sourceDuration = AudioSourceDuration ?? VisualMedia?.Duration ?? (SourceOffset + Length * PlaybackRate);
            var sourceEnd = Start + (sourceDuration - SourceOffset) / PlaybackRate;
            if (sourceEnd < latest) latest = sourceEnd;
        }
        return this with { Length = Clamp(target, Start + minimum, latest) - Start };

        static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
            TimeSpan.FromTicks(Math.Clamp(value.Ticks, Math.Min(min.Ticks, max.Ticks), max.Ticks));
    }
}

public sealed record EditCanvas(int Width = 0, int Height = 0, double FrameRate = 0)
{
    public static EditCanvas Source { get; } = new();
    public bool CustomResolution { get; init; }
}

public enum ClipEffectKind
{
    Color, Monochrome, Blur, Mirror, Invert, Pixelate, RgbSplit, Echo, Reverb, Pitch, LowPass,
    Fisheye, Vignette, Sepia, Sharpen
}

public sealed record ClipEffect(ClipEffectKind Kind, double Amount = 1, double Contrast = 1,
    double Saturation = 1, bool Enabled = true)
{
    internal bool IsAudio => Kind is ClipEffectKind.Echo or ClipEffectKind.Reverb or ClipEffectKind.Pitch or ClipEffectKind.LowPass;
}

public sealed record EditSegment(SourceMedia Source, TimeSpan In, TimeSpan Out, ImmutableArray<TrackMix> Tracks)
{
    public VideoAdjustment Effects { get; init; } = VideoAdjustment.Default;
    public ImmutableArray<ClipEffect> VideoEffects { get; init; } = [];
    public bool VideoRemoved { get; init; }
    public double PlaybackRate { get; init; } = 1;
    public bool InterpolateFrames { get; init; }
    public bool PreservePitch { get; init; } = true;
    public LayerAppearance Appearance { get; init; } = LayerAppearance.Default;
    public ImmutableArray<MotionKeyframe> Keyframes { get; init; } = [];
    internal TimeSpan MotionOffset { get; init; }
    internal TimeSpan SourceDuration => Out - In;
    public TimeSpan Duration => PlaybackRate > 0 && double.IsFinite(PlaybackRate) ? SourceDuration / PlaybackRate : TimeSpan.Zero;
    internal TimeSpan SourceAt(TimeSpan timelineOffset) => In + timelineOffset * PlaybackRate;
    public static EditSegment FromSource(SourceMedia source) => new(source, TimeSpan.Zero, source.Duration,
        source.AudioStreams.Select(track => new TrackMix(track.StreamIndex)).ToImmutableArray());
}

public sealed record EditSequence(ImmutableArray<EditSegment> Segments)
{
    public ImmutableArray<EditElement> Elements { get; init; } = [];
    public EditCanvas Canvas { get; init; } = EditCanvas.Source;
    public ExportContainer OutputFormat { get; init; } = ExportContainer.Mp4;
    public TimeSpan? TimelineLength { get; init; }
    internal TimeSpan VideoDuration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
    internal SourceMedia? PrimarySource => Segments.FirstOrDefault()?.Source ?? Elements.FirstOrDefault(item => item.VisualMedia != null)?.VisualMedia;
    internal TimeSpan PreviewPreroll { get; init; }
    internal TimeSpan ContentDuration => TimeSpan.FromTicks(Math.Max(VideoDuration.Ticks,
        Elements.IsEmpty ? 0 : Elements.Max(item => item.End.Ticks)));
    public TimeSpan Duration => TimelineLength ?? ContentDuration;
    internal bool SoloAddedAudio { get; init; }
    internal bool HasSoloedAddedAudio
    {
        get
        {
            if (SoloAddedAudio) return true;
            var duration = Duration;
            return Elements.Any(item => item.Kind == ElementKind.Audio && item.AudioSolo && item.Start < duration);
        }
    }
}

public enum ExportContainer { Mp4, WebM }
public enum VideoEncoder { Auto, Software, Nvenc, Amf, Qsv }

/// <summary>Zero dimensions and frame rate inherit the first clip's format.
/// A positive target size (MiB) takes precedence over bitrate, then quality (0–51, lower is better).</summary>
public sealed record ExportOptions
{
    internal bool IsPreview { get; init; }
    internal bool IsPreviewBuffer { get; init; }
    public ExportContainer Container { get; init; } = ExportContainer.Mp4;
    public VideoEncoder Encoder { get; init; } = VideoEncoder.Auto;
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public int VideoKbps { get; init; }
    public int AudioKbps { get; init; } = 160;
    public int Quality { get; init; } = 23;
    public double TargetSizeMb { get; init; }
}
