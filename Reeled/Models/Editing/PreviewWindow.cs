using Reeled.Services.Editing;

namespace Reeled.Models.Editing;

internal static class PreviewWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinimumTail = TimeSpan.FromMilliseconds(100);

    public static TimeSpan StartAt(TimeSpan duration, TimeSpan position)
    {
        long tick = Math.Clamp(position.Ticks, 0, Math.Max(0, duration.Ticks - 1));
        var start = TimeSpan.FromTicks(tick / Length.Ticks * Length.Ticks);
        return start > TimeSpan.Zero && duration - start < MinimumTail ? start - Length : start;
    }

    public static TimeSpan EndAt(TimeSpan duration, TimeSpan start) =>
        duration - (start + Length) < MinimumTail ? duration : start + Length;

    public static (TimeSpan Start, EditSequence Sequence) At(EditSequence source, TimeSpan position)
    {
        var start = StartAt(source.Duration, position);
        var end = EndAt(source.Duration, start);
        var readFrom = NeedsPreroll(source, start) ? TimeSpan.FromTicks(Math.Max(0, start.Ticks - TimeSpan.FromMilliseconds(500).Ticks)) : start;
        return (start, Slice(source, start, end, readFrom));
    }

    internal static EditSequence Slice(EditSequence source, TimeSpan start, TimeSpan end, TimeSpan readFrom)
    {
        var offset = TimeSpan.Zero;
        var parts = new List<EditSegment>();
        foreach (var segment in source.Segments)
        {
            var segmentEnd = offset + segment.Duration;
            if (segmentEnd > readFrom && offset < end)
            {
                var first = offset < readFrom ? readFrom - offset : TimeSpan.Zero;
                var last = segmentEnd > end ? end - offset : segment.Duration;
                parts.Add(segment with { In = segment.SourceAt(first),
                    Out = last == segment.Duration ? segment.Out : segment.SourceAt(last),
                    Keyframes = MotionKeyframes.ForRange(segment.Keyframes, first, last), MotionOffset = first });
            }
            if (segmentEnd >= end) break;
            offset = segmentEnd;
        }
        var elements = source.Elements.Where(item => item.End > readFrom && item.Start < end).Select(item =>
        {
            var first = item.Start < readFrom ? readFrom : item.Start;
            var last = item.End > end ? end : item.End;
            return item with { Start = first - readFrom, Length = last - first,
                Keyframes = MotionKeyframes.ForRange(item.Keyframes, first - item.Start, last - item.Start), MotionOffset = first - item.Start,
                SourceOffset = item.Kind is ElementKind.Audio or ElementKind.Video
                    ? item.SourceOffset + (first - item.Start) * item.PlaybackRate : item.SourceOffset };
        });
        var profile = source.Canvas;
        var (width, height, fps) = EditRenderer.FrameSize(source.PrimarySource,
            profile.Width, profile.Height, profile.FrameRate);
        return source with { Segments = [.. parts], Elements = [.. elements], Canvas = new(width, height, fps),
            TimelineLength = end - readFrom, PreviewPreroll = start - readFrom,
            SoloAddedAudio = source.HasSoloedAddedAudio };
    }

    private static bool NeedsPreroll(EditSequence source, TimeSpan start)
    {
        if (start == TimeSpan.Zero) return false;
        if (source.Elements.Any(item => item.Start < start && item.End > start &&
            (item.InterpolateFrames || (item.Kind == ElementKind.Audio && (item.PlaybackRate != 1 || item.LayerEffects.Any(effect => effect.Enabled)))))) return true;
        var offset = TimeSpan.Zero;
        foreach (var segment in source.Segments)
        {
            var end = offset + segment.Duration;
            if (start < end)
                return start > offset && (segment.PlaybackRate != 1 || segment.InterpolateFrames ||
                    segment.Tracks.Any(track => !track.IsDetached && !track.Muted && track.AudioEffects.Any(effect => effect.Enabled)));
            offset = end;
        }
        return false;
    }
}
