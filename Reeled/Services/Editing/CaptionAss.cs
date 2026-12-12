using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

internal static class CaptionAss
{
    public const int FontSize = 72;

    public static string Create(string[] lines, CaptionStyle style, LayerAppearance appearance, int width, int height)
    {
        const int fontSize = FontSize;
        string family = style.Family.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ');
        string fill = appearance.HideCaptionFill ? "&HFF00FF00" : "&H0000FF00";
        string outline = "&H000000FF";
        double stroke = appearance.Stroke == null ? 0 : appearance.StrokeWidth * fontSize / 36;
        double shadow = appearance.Shadow == null ? 0 : appearance.ShadowDistance * fontSize / 36;
        int alignment = style.Alignment switch { CaptionAlignment.Left => 4, CaptionAlignment.Right => 6, _ => 5 };
        int x = style.Alignment switch { CaptionAlignment.Left => 160, CaptionAlignment.Right => width - 160, _ => width / 2 };
        var captions = new StringBuilder($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {width}
            PlayResY: {height}
            WrapStyle: 2
            ScaledBorderAndShadow: yes
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Caption,{family},{fontSize},{fill},{fill},{outline},&H00000000,{(style.Bold ? -1 : 0)},{(style.Italic ? -1 : 0)},{(style.Underline ? -1 : 0)},{(style.Strikeout ? -1 : 0)},100,100,{Number(fontSize * style.LetterSpacing / 1000d)},0,1,{Number(stroke)},{Number(shadow)},{alignment},0,0,0,1
            Style: Background,{family},{fontSize},&HFF000000,&HFF000000,&H00FF0000,&H00000000,{(style.Bold ? -1 : 0)},{(style.Italic ? -1 : 0)},0,0,100,100,{Number(fontSize * style.LetterSpacing / 1000d)},0,3,{Number(Math.Max(2, fontSize * .2))},0,{alignment},0,0,0,1
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            """);
        captions.AppendLine();
        string tracking = $"\\fsp{Number(fontSize * style.LetterSpacing / 1000d)}";
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            var line = lines[i].Replace("\\", "\\\u200B", StringComparison.Ordinal)
                .Replace("{", "\\{", StringComparison.Ordinal).Replace("}", "\\}", StringComparison.Ordinal);
            var y = height / 2d + (i - (lines.Length - 1) / 2d) * fontSize * style.LineSpacing / 100;
            if (appearance.Background != null)
                captions.AppendLine($"Dialogue: 0,0:00:00.00,0:00:02.00,Background,,0,0,0,,{{\\pos({x},{Number(y)}){tracking}}}{line}");
            captions.AppendLine($"Dialogue: 1,0:00:00.00,0:00:02.00,Caption,,0,0,0,,{{\\pos({x},{Number(y)}){tracking}}}{line}");
        }
        return captions.ToString();
    }
}
