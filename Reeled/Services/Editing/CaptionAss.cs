using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

internal static class CaptionAss
{
    public static bool UsesPaint(LayerAppearance appearance) =>
        appearance.Fill != null || appearance.Stroke != null || appearance.Background != null || appearance.Shadow != null ||
        appearance.HideCaptionFill;

    public static bool Required(CaptionStyle style, LayerAppearance? appearance = null) =>
        style.SystemFamily != null || style.LetterSpacing != 0 || style.LineSpacing != 110 || style.Underline || style.Strikeout ||
        style.Alignment != CaptionAlignment.Center || style.Baseline != 0 || appearance != null && UsesPaint(appearance);

    public static string Create(EditElement item, int width, int height)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        int fontSize = Math.Max(2, (int)Math.Round(height * item.Size));
        string family = style.Family.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ');
        uint rgb = style.Rgb;
        uint bgr = (rgb & 0xff) << 16 | rgb & 0xff00 | (rgb >> 16) & 0xff;
        string outline = rgb == 0 ? "&H00FFFFFF" : "&H00000000";
        var appearance = item.Appearance;
        bool paint = UsesPaint(appearance);
        string fill = paint ? (appearance.HideCaptionFill ? "&HFF00FF00" : "&H0000FF00") : $"&H{bgr:X8}";
        double stroke = paint ? appearance.Stroke == null ? 0 : appearance.StrokeWidth * height / 540 : Math.Max(1, height / 540);
        double shadow = paint && appearance.Shadow != null ? appearance.ShadowDistance * height / 540 : 0;
        if (paint) outline = "&H000000FF";
        int alignment = style.Alignment switch { CaptionAlignment.Left => 4, CaptionAlignment.Right => 6, _ => 5 };
        int x = style.Alignment switch { CaptionAlignment.Left => width / 4, CaptionAlignment.Right => width * 3 / 4, _ => width / 2 };
        var captions = new StringBuilder($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {width}
            PlayResY: {height}
            WrapStyle: 2
            ScaledBorderAndShadow: yes
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Caption,{family},{fontSize},{fill},{fill},{outline},&H50000000,{(style.Bold ? -1 : 0)},{(style.Italic ? -1 : 0)},{(style.Underline ? -1 : 0)},{(style.Strikeout ? -1 : 0)},100,100,{Number(fontSize * style.LetterSpacing / 1000d)},0,1,{Number(stroke)},{Number(shadow)},{alignment},0,0,0,1
            Style: Background,{family},{fontSize},&HFF000000,&HFF000000,&H00FF0000,&H00000000,{(style.Bold ? -1 : 0)},{(style.Italic ? -1 : 0)},0,0,100,100,{Number(fontSize * style.LetterSpacing / 1000d)},0,3,{Number(Math.Max(2, fontSize * .2))},0,{alignment},0,0,0,1
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            """);
        captions.AppendLine();
        var lines = style.FormatText(item.Value).ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            var line = lines[i].Replace("\\", "\\\u200B", StringComparison.Ordinal)
                .Replace("{", "\\{", StringComparison.Ordinal).Replace("}", "\\}", StringComparison.Ordinal);
            var y = height / 2d + (i - (lines.Length - 1) / 2d) * fontSize * style.LineSpacing / 100 - fontSize * style.Baseline / 100d;
            if (appearance.Background != null)
                captions.AppendLine($"Dialogue: 0,0:00:00.00,0:00:02.00,Background,,0,0,0,,{{\\pos({x},{Number(y)})}}{line}");
            captions.AppendLine($"Dialogue: 1,0:00:00.00,0:00:02.00,Caption,,0,0,0,,{{\\pos({x},{Number(y)})}}{line}");
        }
        return captions.ToString();
    }
}
