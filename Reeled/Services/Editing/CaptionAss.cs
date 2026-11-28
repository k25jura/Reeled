using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

internal static class CaptionAss
{
    public static bool Required(CaptionStyle style) => style.SystemFamily != null || style.LetterSpacing != 0 || style.LineSpacing != 110;

    public static string Create(EditElement item, int width, int height)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        int fontSize = Math.Max(2, (int)Math.Round(height * item.Size));
        string family = style.Family.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ');
        uint rgb = style.Rgb;
        uint bgr = (rgb & 0xff) << 16 | rgb & 0xff00 | (rgb >> 16) & 0xff;
        string outline = rgb == 0 ? "&H00FFFFFF" : "&H00000000";
        var captions = new StringBuilder($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {width}
            PlayResY: {height}
            WrapStyle: 2
            ScaledBorderAndShadow: yes
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
            Style: Caption,{family},{fontSize},&H{bgr:X8},&H{bgr:X8},{outline},&H00000000,{(style.Bold ? -1 : 0)},{(style.Italic ? -1 : 0)},0,0,100,100,{Number(fontSize * style.LetterSpacing / 1000d)},0,1,{Math.Max(1, height / 540)},0,5,0,0,0,1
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
            var y = height / 2d + (i - (lines.Length - 1) / 2d) * fontSize * style.LineSpacing / 100;
            captions.AppendLine($"Dialogue: 0,0:00:00.00,0:00:02.00,Caption,,0,0,0,,{{\\pos({width / 2},{Number(y)})}}{line}");
        }
        return captions.ToString();
    }
}
