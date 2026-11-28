using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public sealed record SourceAudio(int StreamIndex, string Name);

public sealed record SourceMedia(string Path, TimeSpan Duration, int Width, int Height,
    double FrameRate, int VideoStreamIndex, ImmutableArray<SourceAudio> AudioStreams);

/// <summary>Gain is a linear amplitude multiplier. A muted solo track remains silent.</summary>
public sealed record TrackMix(int StreamIndex, double Gain = 1, bool Muted = false, bool Solo = false)
{
    public bool IsDetached { get; init; }
}

public sealed record VideoAdjustment(double Brightness = 0, double Contrast = 1, double Saturation = 1,
    double X = 0, double Y = 0, double Scale = 1)
{
    public static VideoAdjustment Default { get; } = new();
    public double ScaleX { get; init; } = 1;
    public double ScaleY { get; init; } = 1;
    public double Rotation { get; init; }
    public bool AspectLocked { get; init; } = true;
}

public enum ElementKind { Audio, Image, Text }
public enum CaptionFont { SegoeUI, Arial, Georgia, Consolas }
public enum CaptionColor { White, Yellow, Cyan, Black }

public sealed record CaptionStyle(CaptionFont Font = CaptionFont.SegoeUI, bool Bold = false, bool Italic = false,
    CaptionColor Color = CaptionColor.White)
{
    public static CaptionStyle Default { get; } = new();
    internal string Family => Font switch
    {
        CaptionFont.Arial => "Arial",
        CaptionFont.Georgia => "Georgia",
        CaptionFont.Consolas => "Consolas",
        _ => "Segoe UI"
    };

    internal uint Rgb => Color switch
    {
        CaptionColor.Yellow => 0xFDE047,
        CaptionColor.Cyan => 0x67E8F9,
        CaptionColor.Black => 0x000000,
        _ => 0xFFFFFF
    };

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
    public CaptionStyle? TextStyle { get; init; }
    public double ScaleX { get; init; } = 1;
    public double ScaleY { get; init; } = 1;
    public double Rotation { get; init; }
    public bool AspectLocked { get; init; } = true;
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
            var earliest = Kind == ElementKind.Audio && SourceOffset < Start ? Start - SourceOffset : TimeSpan.Zero;
            var start = Clamp(target, earliest, end - minimum);
            return this with { Start = start, Length = end - start,
                SourceOffset = Kind == ElementKind.Audio ? SourceOffset + start - Start : SourceOffset };
        }

        var latest = duration;
        if (Kind == ElementKind.Audio)
        {
            var sourceEnd = Start + (AudioSourceDuration ?? (SourceOffset + Length)) - SourceOffset;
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

public enum ClipEffectKind { Color, Monochrome, Blur }

public sealed record ClipEffect(ClipEffectKind Kind, double Amount = 1, double Contrast = 1,
    double Saturation = 1, bool Enabled = true);

public sealed record EditSegment(SourceMedia Source, TimeSpan In, TimeSpan Out, ImmutableArray<TrackMix> Tracks)
{
    public VideoAdjustment Effects { get; init; } = VideoAdjustment.Default;
    public ImmutableArray<ClipEffect> VideoEffects { get; init; } = [];
    public TimeSpan Duration => Out - In;
    public static EditSegment FromSource(SourceMedia source) => new(source, TimeSpan.Zero, source.Duration,
        source.AudioStreams.Select(track => new TrackMix(track.StreamIndex)).ToImmutableArray());
}

public sealed record EditSequence(ImmutableArray<EditSegment> Segments)
{
    public ImmutableArray<EditElement> Elements { get; init; } = [];
    public EditCanvas Canvas { get; init; } = EditCanvas.Source;
    public ExportContainer OutputFormat { get; init; } = ExportContainer.Mp4;
    public TimeSpan Duration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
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
