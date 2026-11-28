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
        var offset = TimeSpan.Zero;
        var parts = new List<EditSegment>();
        foreach (var segment in source.Segments)
        {
            var segmentEnd = offset + segment.Duration;
            if (segmentEnd > start && offset < end)
            {
                var first = offset < start ? start - offset : TimeSpan.Zero;
                var last = segmentEnd > end ? end - offset : segment.Duration;
                parts.Add(segment with { In = segment.In + first, Out = segment.In + last });
            }
            if (segmentEnd >= end) break;
            offset = segmentEnd;
        }
        var elements = source.Elements.Where(item => item.End > start && item.Start < end).Select(item =>
        {
            var first = item.Start < start ? start : item.Start;
            var last = item.End > end ? end : item.End;
            return item with { Start = first - start, Length = last - first, SourceOffset = item.SourceOffset + first - item.Start };
        });
        var profile = source.Canvas;
        var firstSource = source.Segments[0].Source;
        var canvas = new EditCanvas(profile.Width > 0 ? profile.Width : Math.Max(2, (int)Math.Round(
                (profile.Height > 0 ? profile.Height * (double)firstSource.Width / firstSource.Height : firstSource.Width) / 2) * 2),
            profile.Height > 0 ? profile.Height : firstSource.Height,
            profile.FrameRate > 0 ? profile.FrameRate : firstSource.FrameRate);
        return (start, source with { Segments = [.. parts], Elements = [.. elements], Canvas = canvas,
            SoloAddedAudio = source.HasSoloedAddedAudio });
    }
}
