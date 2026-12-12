using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public enum KeyframeEasing { Linear, EaseIn, EaseOut, EaseInOut, Hold }

public sealed record MotionPose(double X = 0, double Y = 0, double Scale = 1, double ScaleX = 1, double ScaleY = 1,
    double Rotation = 0, double Opacity = 1, bool FlipX = false, bool FlipY = false)
{
    internal static MotionPose From(EditElement item) => new(item.X, item.Y, item.Size, item.ScaleX, item.ScaleY,
        item.Rotation, item.Appearance.Opacity, item.FlipX, item.FlipY);

    internal static MotionPose From(EditSegment segment)
    {
        var fx = segment.Effects;
        return new(fx.X, fx.Y, fx.Scale, fx.ScaleX, fx.ScaleY, fx.Rotation, segment.Appearance.Opacity, fx.FlipX, fx.FlipY);
    }

    internal EditElement Apply(EditElement item) => item with { X = X, Y = Y, Size = Scale, ScaleX = ScaleX, ScaleY = ScaleY,
        Rotation = Rotation, FlipX = FlipX, FlipY = FlipY, Appearance = item.Appearance with { Opacity = Opacity } };

    internal EditSegment Apply(EditSegment segment) => segment with
    {
        Effects = segment.Effects with { X = X, Y = Y, Scale = Scale, ScaleX = ScaleX, ScaleY = ScaleY,
            Rotation = Rotation, FlipX = FlipX, FlipY = FlipY },
        Appearance = segment.Appearance with { Opacity = Opacity }
    };
}

public sealed record MotionKeyframe(TimeSpan Time, MotionPose Value, KeyframeEasing Easing = KeyframeEasing.Linear);

internal static class MotionKeyframes
{
    internal static MotionPose At(ImmutableArray<MotionKeyframe> keys, TimeSpan time, MotionPose fallback)
    {
        if (keys.IsDefaultOrEmpty) return fallback;
        if (time <= keys[0].Time) return keys[0].Value;
        if (time >= keys[^1].Time) return keys[^1].Value;
        int lo = 1, hi = keys.Length - 1;
        while (lo < hi)
        {
            int middle = lo + (hi - lo) / 2;
            if (keys[middle].Time <= time) lo = middle + 1;
            else hi = middle;
        }
        int next = lo;
        var left = keys[next - 1];
        if (left.Value == keys[next].Value || left.Easing == KeyframeEasing.Hold || time == left.Time) return left.Value;
        var right = keys[next];
        double t = (time - left.Time) / (right.Time - left.Time);
        double eased = left.Easing switch
        {
            KeyframeEasing.EaseIn => t * t,
            KeyframeEasing.EaseOut => 1 - (1 - t) * (1 - t),
            KeyframeEasing.EaseInOut => t * t * (3 - 2 * t),
            KeyframeEasing.Hold => 0,
            _ => t
        };
        var a = left.Value;
        var b = right.Value;
        double Between(double x, double y) => x + (y - x) * eased;
        return new(Between(a.X, b.X), Between(a.Y, b.Y), Between(a.Scale, b.Scale), Between(a.ScaleX, b.ScaleX),
            Between(a.ScaleY, b.ScaleY), Between(a.Rotation, b.Rotation), Between(a.Opacity, b.Opacity), a.FlipX, a.FlipY);
    }

    internal static ImmutableArray<MotionKeyframe> Put(ImmutableArray<MotionKeyframe> keys, MotionKeyframe key) =>
        [.. keys.Where(existing => existing.Time != key.Time).Append(key).OrderBy(existing => existing.Time)];

    internal static ImmutableArray<MotionKeyframe> Retime(ImmutableArray<MotionKeyframe> keys, TimeSpan offset, double ratio = 1) =>
        keys.IsEmpty || offset == TimeSpan.Zero && ratio == 1 ? keys :
            [.. keys.Select(key => key with { Time = (key.Time - offset) * ratio }).DistinctBy(key => key.Time)];

    internal static ImmutableArray<MotionKeyframe> ForRange(ImmutableArray<MotionKeyframe> keys, TimeSpan start, TimeSpan end)
    {
        if (keys.Length < 2) return keys;
        int first = 0;
        while (first + 1 < keys.Length && keys[first + 1].Time <= start) first++;
        int last = first;
        while (last + 1 < keys.Length && keys[last].Time < end) last++;
        return keys.Slice(first, last - first + 1);
    }
}
