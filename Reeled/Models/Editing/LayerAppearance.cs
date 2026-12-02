namespace Reeled.Models.Editing;

public sealed record LayerPaint(uint Color, uint? EndColor = null, double Angle = 0);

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
