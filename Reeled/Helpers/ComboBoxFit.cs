using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Reeled.Helpers;

/// <summary>
/// Gives non-stretched ComboBoxes a consistent, bounded width so opening a dropdown never causes
/// surrounding text to reflow, while capping width so long localized strings crop cleanly with
/// CharacterEllipsis (matching the Clip Editor's dropdown pattern).
/// </summary>
internal static class ComboBoxFit
{
    // Beside the text: 10 px left padding, the 38 px chevron column and 1 px borders
    private const double Chrome = 52;
    public const double DefaultMaxWidth = 220;

    public static void Apply(ComboBox box, double minWidth, double maxWidth = DefaultMaxWidth)
    {
        // Stretched dropdowns fill their grid column and crop naturally via CharacterEllipsis
        if (box.HorizontalAlignment == HorizontalAlignment.Stretch)
        {
            box.MinWidth = 0;
            return;
        }

        var probe = new TextBlock { FontSize = box.FontSize, FontFamily = box.FontFamily, FontWeight = box.FontWeight };
        double widest = 0;
        foreach (var item in box.Items)
        {
            string? text = item is ContentControl control ? control.Content?.ToString() : item?.ToString();
            if (string.IsNullOrEmpty(text)) continue;
            probe.Text = text;
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, probe.DesiredSize.Width);
        }
        double target = Math.Ceiling(widest + Chrome);
        box.Width = Math.Clamp(target, minWidth, Math.Max(minWidth, maxWidth));
    }
}
