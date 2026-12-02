using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public sealed record LayerPaint(uint Color, uint? EndColor = null, double Angle = 0)
{
    public ImmutableArray<PaintStop> Stops { get; init; } = [];
    internal bool IsGradient => EndColor.HasValue;

    internal IEnumerable<PaintStop> Points()
    {
        yield return new(0, Color);
        if (EndColor is not uint end) yield break;
        foreach (var stop in Stops.OrderBy(stop => stop.Position)) yield return stop;
        yield return new(1, end);
    }

    internal (double X, double Y) Direction()
    {
        var radians = Angle * Math.PI / 180;
        return (Math.Cos(radians), Math.Sin(radians));
    }
}

public sealed record PaintStop(double Position, uint Color);

public enum CaptionAlignment { Left, Center, Right }

public sealed record LayerAppearance
{
    public static LayerAppearance Default { get; } = new();
    public LayerPaint? Fill { get; init; }
    public LayerPaint? Stroke { get; init; }
    public LayerPaint? Background { get; init; }
    public LayerPaint? Shadow { get; init; }
    public double StrokeWidth { get; init; } = 2;
    public double ShadowDistance { get; init; } = 4;
    public double Opacity { get; init; } = 1;
    public bool HideCaptionFill { get; init; }
}
