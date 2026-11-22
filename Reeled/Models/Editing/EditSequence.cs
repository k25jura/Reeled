using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public sealed record SourceAudio(int StreamIndex, string Name);

public sealed record SourceMedia(string Path, TimeSpan Duration, int Width, int Height,
    double FrameRate, int VideoStreamIndex, ImmutableArray<SourceAudio> AudioStreams);

/// <summary>Gain is a linear amplitude multiplier. A muted solo track remains silent.</summary>
public sealed record TrackMix(int StreamIndex, double Gain = 1, bool Muted = false, bool Solo = false);

public sealed record EditSegment(SourceMedia Source, TimeSpan In, TimeSpan Out, ImmutableArray<TrackMix> Tracks)
{
    public TimeSpan Duration => Out - In;
    public static EditSegment FromSource(SourceMedia source) => new(source, TimeSpan.Zero, source.Duration,
        source.AudioStreams.Select(track => new TrackMix(track.StreamIndex)).ToImmutableArray());
}

public sealed record EditSequence(ImmutableArray<EditSegment> Segments)
{
    public TimeSpan Duration => TimeSpan.FromTicks(Segments.Sum(segment => segment.Duration.Ticks));
}

public enum ExportContainer { Mp4, WebM }
public enum VideoEncoder { Auto, Software, Nvenc, Amf, Qsv }

/// <summary>Zero dimensions and frame rate inherit the first clip's format.
/// A positive target size (MiB) takes precedence over bitrate, then quality (0–51, lower is better).</summary>
public sealed record ExportOptions
{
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
