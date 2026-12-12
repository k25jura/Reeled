using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    private static string Channel(LayerPaint paint, int shift) =>
        PaintExpression(paint, stop => stop.Color >> shift & 255);

    private static string PaintAlpha(LayerPaint paint) => PaintExpression(paint, stop => stop.Opacity);

    private static string PaintExpression(LayerPaint paint, Func<PaintStop, double> value)
    {
        var points = paint.Points().ToArray();
        if (points.All(stop => value(stop) == value(points[0]))) return Number(value(points[0]));
        var (dx, dy) = paint.Direction();
        double x = Math.Round(dx, 5), y = Math.Round(dy, 5);
        var t = $"clip(0.5+((X/max(1,W-1)-0.5)*({Number(x)})+(Y/max(1,H-1)-0.5)*({Number(y)}))/{Number(Math.Abs(x) + Math.Abs(y))},0,1)";
        var result = Number(value(points[^1]));
        for (int i = points.Length - 2; i >= 0; i--)
        {
            double a = value(points[i]), b = value(points[i + 1]);
            result = $"if(lt({t},{Number(points[i + 1].Position)}),{Number(a)}+({Number(b - a)})*({t}-{Number(points[i].Position)})/{Number(points[i + 1].Position - points[i].Position)},{result})";
        }
        return result;
    }

    private static string PaintPixels(Func<string, int, string> channel, string alpha = "alpha(X,Y)") =>
        $",format=gbrap,geq=r='{channel("r", 16)}':g='{channel("g", 8)}':b='{channel("b", 0)}':a='{alpha}'";

    private static string PaintCanvas(LayerPaint paint, int width, int height, string fps, string duration)
    {
        string color = $"color=c=0x{paint.Color:X6}@{Number(paint.Opacity)}:s={width}x{height}";
        return paint.IsGradient ? $"{color}:r=1:d=1,format=rgba{PaintPixels((_, shift) => Channel(paint, shift), $"255*({PaintAlpha(paint)})")}," +
            $"tpad=stop_mode=clone:stop=-1,fps={fps},trim=duration={duration}" : $"{color}:r={fps}:d={duration},format=rgba";
    }

    private static string MediaAppearance(LayerAppearance appearance, int canvasHeight, string tag)
    {
        var filters = new System.Text.StringBuilder();
        if (appearance.Fill is { } fill)
        {
            if (!fill.IsGradient)
            {
                double op = 0.45 * fill.Opacity;
                if (op > 0)
                {
                    double keep = 1 - op;
                    double r = (fill.Color >> 16 & 255) * op;
                    double g = (fill.Color >> 8 & 255) * op;
                    double b = (fill.Color & 255) * op;
                    filters.Append($",format=rgba,lutrgb=r='val*{Number(keep)}+{Number(r)}':g='val*{Number(keep)}+{Number(g)}':b='val*{Number(keep)}+{Number(b)}'");
                }
            }
            else
            {
                var opacity = $"(0.45*({PaintAlpha(fill)}))";
                filters.Append(PaintPixels((channel, shift) => $"{channel}(X,Y)*(1-{opacity})+({Channel(fill, shift)})*{opacity}"));
            }
        }
        if (appearance.Background is { } background)
        {
            var weight = $"((255-alpha(X,Y))*({PaintAlpha(background)}))";
            var alpha = $"(alpha(X,Y)+{weight})";
            filters.Append(PaintPixels((channel, shift) =>
                $"({channel}(X,Y)*alpha(X,Y)+({Channel(background, shift)})*{weight})/max(1,{alpha})", alpha));
        }
        if (appearance.Stroke is { } stroke)
        {
            int width = Math.Max(1, (int)Math.Round(appearance.StrokeWidth * canvasHeight / 540));
            if (!stroke.IsGradient)
            {
                filters.Append($",format=rgba,pad=iw+{width * 2}:ih+{width * 2}:{width}:{width}:0x{stroke.Color:X6}@{Number(stroke.Opacity)}");
            }
            else
            {
                filters.Append($",format=rgba,pad=iw+{width * 2}:ih+{width * 2}:{width}:{width}:black@1");
                string edge = $"lt(X,{width})+gte(X,W-{width})+lt(Y,{width})+gte(Y,H-{width})";
                filters.Append(PaintPixels((channel, shift) => $"if({edge},{Channel(stroke, shift)},{channel}(X,Y))",
                    $"if({edge},255*({PaintAlpha(stroke)}),alpha(X,Y))"));
            }
        }
        if (appearance.Shadow is { } shadow)
        {
            double strength = Math.Clamp(appearance.ShadowOpacity, 0, 1);
            int offset = Math.Max(0, (int)Math.Round(appearance.ShadowDistance * canvasHeight / 540.0));
            double blur = Math.Max(0, appearance.ShadowBlur * canvasHeight / 540.0);
            if (strength > 0.001)
            {
                if (blur >= 0.25)
                {
                    int margin = (int)Math.Ceiling(blur * 2.5);
                    int pad = offset + margin * 2;
                    string colorize = !shadow.IsGradient
                        ? $"lutrgb=r={shadow.Color >> 16 & 255}:g={shadow.Color >> 8 & 255}:b={shadow.Color & 255},colorchannelmixer=aa={Number(shadow.Opacity * strength)}"
                        : $"format=gbrap,geq=r='{Channel(shadow, 16)}':g='{Channel(shadow, 8)}':b='{Channel(shadow, 0)}':a='alpha(X,Y)*({PaintAlpha(shadow)})*{Number(strength)}'";
                    filters.Append($",format=rgba,split=2[{tag}_fg][{tag}_sh];" +
                        $"[{tag}_sh]{colorize},pad=iw+{pad}:ih+{pad}:{margin + offset}:{margin + offset}:black@0,gblur=sigma={Number(blur)}[{tag}_shb];" +
                        $"[{tag}_shb][{tag}_fg]overlay={margin}:{margin}:format=auto");
                }
                else if (offset > 0)
                {
                    if (!shadow.IsGradient)
                    {
                        string color = $"0x{shadow.Color:X6}@{Number(shadow.Opacity * strength)}";
                        filters.Append($",format=rgba,pad=iw+{offset}:ih+{offset}:0:0:black@0" +
                            $",drawbox=x=iw-{offset}:y={offset}:w={offset}:h=ih-{offset}:color={color}:t=fill:replace=1" +
                            $",drawbox=x={offset}:y=ih-{offset}:w=iw-{offset * 2}:h={offset}:color={color}:t=fill:replace=1");
                    }
                    else
                    {
                        string edge = $"gte(X,{offset})*gte(Y,{offset})*(gte(X,W-{offset})+gte(Y,H-{offset}))";
                        filters.Append($",format=rgba,pad=iw+{offset}:ih+{offset}:0:0:black@0");
                        filters.Append(PaintPixels((channel, shift) => $"if({edge},{Channel(shadow, shift)},{channel}(X,Y))",
                            $"if({edge},{Number(255 * strength)}*({PaintAlpha(shadow)}),alpha(X,Y))"));
                    }
                }
            }
        }
        return filters.ToString();
    }

    private static double PaintAllowance(LayerAppearance appearance, int canvasHeight) =>
        (appearance.Stroke == null ? 0 : 2 * Math.Max(1, Math.Round(appearance.StrokeWidth * canvasHeight / 540))) +
        (appearance.Shadow == null ? 0 : Math.Max(0, Math.Round(appearance.ShadowDistance * canvasHeight / 540.0)) +
            (appearance.ShadowBlur >= 0.25 ? 2 * Math.Ceiling(appearance.ShadowBlur * canvasHeight / 540.0 * 2.5) : 0));
}
