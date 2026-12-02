using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    private static string Channel(LayerPaint paint, int shift)
    {
        int first = (int)(paint.Color >> shift & 255);
        if (paint.EndColor is not uint stop) return Number(first);
        int change = (int)(stop >> shift & 255) - first;
        double radians = paint.Angle * Math.PI / 180;
        double x = Math.Round(Math.Cos(radians), 5), y = Math.Round(Math.Sin(radians), 5);
        return $"{first}+({change})*clip(0.5+((X/max(1,W-1)-0.5)*({Number(x)})+(Y/max(1,H-1)-0.5)*({Number(y)}))/{Number(Math.Abs(x) + Math.Abs(y))},0,1)";
    }

    private static string PaintPixels(Func<string, int, string> channel, string alpha = "alpha(X,Y)") =>
        $",format=gbrap,geq=r='{channel("r", 16)}':g='{channel("g", 8)}':b='{channel("b", 0)}':a='{alpha}'";

    private static string PaintCanvas(LayerPaint paint, int width, int height, string fps, string duration)
    {
        string color = $"color=c=0x{paint.Color:X6}:s={width}x{height}";
        return paint.EndColor.HasValue ? $"{color}:r=1:d=1{PaintPixels((_, shift) => Channel(paint, shift), "255")}," +
            $"tpad=stop_mode=clone:stop=-1,fps={fps},trim=duration={duration}" : $"{color}:r={fps}:d={duration}";
    }

    private static string CaptionAppearance(LayerAppearance appearance, CaptionStyle style)
    {
        if (!CaptionAss.UsesPaint(appearance)) return "";
        var fill = appearance.Fill ?? new LayerPaint(style.Rgb);
        var outline = appearance.Stroke ?? new LayerPaint(0);
        var background = appearance.Background ?? new LayerPaint(0);
        var shadow = appearance.Shadow ?? new LayerPaint(0);
        // ASS renders each part of the glyph into a channel so its paint can use the same gradient as media layers.
        return PaintPixels((_, shift) =>
        {
            const string sum = "(r(X,Y)+g(X,Y)+b(X,Y))";
            return $"if(gt({sum},0),(({Channel(outline, shift)})*r(X,Y)+({Channel(fill, shift)})*g(X,Y)+({Channel(background, shift)})*b(X,Y))/max(1,{sum}),{Channel(shadow, shift)})";
        });
    }

    private static string MediaAppearance(LayerAppearance appearance, int canvasHeight)
    {
        var filters = new System.Text.StringBuilder();
        if (appearance.Fill is { } fill)
            filters.Append(PaintPixels((channel, shift) => $"{channel}(X,Y)*0.55+({Channel(fill, shift)})*0.45"));
        if (appearance.Background is { } background)
            filters.Append(PaintPixels((channel, shift) =>
                $"({channel}(X,Y)*alpha(X,Y)+({Channel(background, shift)})*(255-alpha(X,Y)))/255", "255"));
        if (appearance.Stroke is { } stroke)
        {
            int width = Math.Max(1, (int)Math.Round(appearance.StrokeWidth * canvasHeight / 540));
            filters.Append($",format=rgba,pad=iw+{width * 2}:ih+{width * 2}:{width}:{width}:black@1");
            filters.Append(PaintPixels((channel, shift) =>
                $"if(lt(X,{width})+gte(X,W-{width})+lt(Y,{width})+gte(Y,H-{width}),{Channel(stroke, shift)},{channel}(X,Y))"));
        }
        if (appearance.Shadow is { } shadow)
        {
            int offset = Math.Max(1, (int)Math.Round(appearance.ShadowDistance * canvasHeight / 540));
            string edge = $"gte(X,{offset})*gte(Y,{offset})*(gte(X,W-{offset})+gte(Y,H-{offset}))";
            filters.Append($",format=rgba,pad=iw+{offset}:ih+{offset}:0:0:black@0");
            filters.Append(PaintPixels((channel, shift) => $"if({edge},{Channel(shadow, shift)},{channel}(X,Y))",
                $"if({edge},180,alpha(X,Y))"));
        }
        return filters.ToString();
    }

    private static double PaintAllowance(LayerAppearance appearance, int canvasHeight) =>
        (appearance.Stroke == null ? 0 : 2 * Math.Max(1, Math.Round(appearance.StrokeWidth * canvasHeight / 540))) +
        (appearance.Shadow == null ? 0 : Math.Max(1, Math.Round(appearance.ShadowDistance * canvasHeight / 540)));
}
