using System.Collections.Immutable;

namespace Reeled.Models.Editing;

public sealed record LayerPaint(uint Color, uint? EndColor = null, double Angle = 0)
{
    public ImmutableArray<PaintStop> Stops { get; init; } = [];
    public double Opacity { get; init; } = 1;
    public double EndOpacity { get; init; } = 1;
    internal bool IsGradient => EndColor.HasValue;

    internal IEnumerable<PaintStop> Points()
    {
        yield return new(0, Color, Opacity);
        if (EndColor is not uint end) yield break;
        foreach (var stop in Stops.OrderBy(stop => stop.Position)) yield return stop;
        yield return new(1, end, EndOpacity);
    }

    internal (double X, double Y) Direction()
    {
        var radians = Angle * Math.PI / 180;
        return (Math.Cos(radians), Math.Sin(radians));
    }

    internal static (uint Color, double Opacity) Sample(double position, PaintStop[] points)
    {
        if (points.Length == 1) return (points[0].Color, points[0].Opacity);
        int next = 1;
        while (next < points.Length - 1 && position > points[next].Position) next++;
        var left = points[next - 1];
        var right = points[next];
        var part = (position - left.Position) / (right.Position - left.Position);
        uint Channel(int shift)
        {
            double a = left.Color >> shift & 255, b = right.Color >> shift & 255;
            return (uint)Math.Round(a + (b - a) * part) << shift;
        }
        return (Channel(16) | Channel(8) | Channel(0), left.Opacity + (right.Opacity - left.Opacity) * part);
    }
}

public sealed record PaintStop(double Position, uint Color, double Opacity = 1);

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
    public double ShadowBlur { get; init; } = 0;
    public double ShadowOpacity { get; init; } = 0.7;
    public double Opacity { get; init; } = 1;
    public bool HideCaptionFill { get; init; }
}
