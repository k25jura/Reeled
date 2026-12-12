using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Reeled.Helpers;

/// <summary>
/// The app's accent colour: the Windows accent, one of the presets, or any colour the user picks.
///
/// WinUI resolves accent brushes (AccentFillColorDefaultBrush and the control brushes that alias it)
/// once, from the SystemAccentColor shades. To recolour live, the base accent brushes of the Light and
/// Dark theme dictionaries (see AccentBrushKeys) are remembered on first use and then repainted in
/// place, so buttons, toggles, sliders and selection indicators, which alias them, all change at once
/// without reloading pages. Dictionaries are never enumerated: that resolves alias entries against the
/// wrong theme (see AccentBrushKeys).
/// </summary>
public static class Accent
{
    public const string SystemMode = "System";

    /// <summary>Hand-picked presets that read well on both the dark and the light theme.</summary>
    public static readonly (string Hex, string NameKey)[] Presets =
    {
        ("#F7820F", "Accent_Orange"),
        ("#FFB900", "Accent_Amber"),
        ("#E74856", "Accent_Red"),
        ("#E3008C", "Accent_Pink"),
        ("#8E62D9", "Accent_Violet"),
        ("#0078D4", "Accent_Blue"),
        ("#00A8C6", "Accent_Teal"),
        ("#13A10E", "Accent_Green"),
        ("#7A7574", "Accent_Graphite"),
    };

    private static readonly string[] ShadeKeys =
    {
        "SystemAccentColor",
        "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
        "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
    };

    private static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();
    private static List<(SolidColorBrush Brush, int Shade)>? _accentBrushes;
    private static List<(GradientStop Stop, int Shade)>? _accentStops;
    private static Color[]? _applied;

    public static event EventHandler? Changed;

    /// <summary>The colour currently in use (base shade).</summary>
    public static Color Current => _applied?[0] ?? SystemShades()[0];

    /// <summary>Applies the accent stored in settings. Safe to call before any UI exists.</summary>
    public static void ApplyFromSettings()
    {
        string? setting = null;
        try { setting = App.GetService<Services.ILocalStorageService>().CurrentSettings.AccentColor; } catch { }
        Apply(setting);
    }

    /// <summary>"System" (or null) follows Windows; otherwise a #RRGGBB colour.</summary>
    public static void Apply(string? setting)
    {
        Color[] shades = TryParse(setting, out var color) ? ShadesFor(color) : SystemShades();
        Apply(shades);
    }

    /// <summary>Applies a colour directly, without a hex round trip (live preview while dragging a picker).</summary>
    public static void Apply(Color color) => Apply(ShadesFor(color));

    private static void Apply(Color[] shades)
    {
        var resources = Application.Current?.Resources;
        if (resources == null) return;

        // Nothing to repaint when the shades are the ones already in use
        if (_applied != null)
        {
            bool same = true;
            for (int i = 0; i < shades.Length && same; i++) same = _applied[i] == shades[i];
            if (same) return;
        }

        // Capture the app-owned accent brushes once (Default, Dark, and Light in Themes/AccentResources.xaml)
        if (_accentBrushes == null) CaptureAccentBrushes(resources);

        for (int i = 0; i < ShadeKeys.Length; i++)
        {
            resources[ShadeKeys[i]] = shades[i];
        }

        if (_accentBrushes != null)
        {
            foreach (var (brush, shade) in _accentBrushes)
            {
                try
                {
                    var c = shades[shade];
                    brush.Color = Color.FromArgb(brush.Color.A, c.R, c.G, c.B);
                }
                catch { }
            }
        }

        if (_accentStops != null)
        {
            foreach (var (stop, shade) in _accentStops)
            {
                try
                {
                    var c = shades[shade];
                    stop.Color = Color.FromArgb(stop.Color.A, c.R, c.G, c.B);
                }
                catch { }
            }
        }

        _applied = shades;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Re-applies when Windows' accent changes and the app follows it.</summary>
    public static void OnSystemColorsChanged()
    {
        string? setting = null;
        try { setting = App.GetService<Services.ILocalStorageService>().CurrentSettings.AccentColor; } catch { }
        if (!TryParse(setting, out _)) Apply(SystemShades());
    }

    public static Color SystemColor => SystemShades()[0];

    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex) || hex == SystemMode) return false;
        string h = hex.Trim().TrimStart('#');
        if (h.Length != 6) return false;
        try
        {
            color = Color.FromArgb(255,
                Convert.ToByte(h.Substring(0, 2), 16),
                Convert.ToByte(h.Substring(2, 2), 16),
                Convert.ToByte(h.Substring(4, 2), 16));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Color[] SystemShades()
    {
        try
        {
            return new[]
            {
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight1),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight2),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight3),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark1),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark2),
                UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark3),
            };
        }
        catch
        {
            return ShadesFor(Color.FromArgb(255, 0, 120, 212));
        }
    }

    /// <summary>
    /// Light and dark shades in the spirit of the Windows palette: lighter shades move towards white
    /// (used on dark backgrounds with dark text on top), darker ones towards black (light theme, white
    /// text on top). Lightness is clamped so text on accent stays readable whatever colour is picked.
    /// </summary>
    public static Color[] ShadesFor(Color c)
    {
        RgbToHsl(c, out double h, out double s, out double l);
        Color Shade(double lightness, double satBoost = 0) =>
            HslToRgb(h, Math.Clamp(s + satBoost, 0, 1), Math.Clamp(lightness, 0, 1));

        return new[]
        {
            c,
            Shade(Math.Max(l + (1 - l) * 0.14, 0.46)),
            Shade(Math.Max(l + (1 - l) * 0.44, 0.62), 0.04),
            Shade(Math.Max(l + (1 - l) * 0.64, 0.76), 0.04),
            Shade(Math.Min(l * 0.86, 0.42)),
            Shade(Math.Min(l * 0.68, 0.33)),
            Shade(Math.Min(l * 0.48, 0.24)),
        };
    }

    // Shade indices into ShadesFor / SystemShades:
    // 0 = Base, 1 = Light1, 2 = Light2, 3 = Light3, 4 = Dark1, 5 = Dark2, 6 = Dark3
    private static readonly (string Key, int DarkShade, int LightShade)[] AccentBrushMap =
    {
        ("AccentFillColorDefaultBrush", 2, 4),
        ("AccentFillColorSecondaryBrush", 2, 4),
        ("AccentFillColorTertiaryBrush", 2, 4),
        ("AccentFillColorSelectedTextBackgroundBrush", 0, 0),
        ("AccentTextFillColorPrimaryBrush", 3, 5),
        ("AccentTextFillColorSecondaryBrush", 3, 6),
        ("AccentTextFillColorTertiaryBrush", 2, 4),
        ("AccentAAFillColorDefaultBrush", 2, 4),
        ("AccentAAFillColorSecondaryBrush", 2, 4),
        ("AccentAAFillColorTertiaryBrush", 2, 4),
        ("SystemFillColorAttentionBrush", 2, 4),
        ("SystemControlHighlightAccentBrush", 0, 0),
        ("SystemControlForegroundAccentBrush", 2, 4),
        ("SystemControlBackgroundAccentBrush", 0, 0),
        ("SystemControlHyperlinkTextBrush", 3, 5),
        ("SystemControlHighlightListAccentLowBrush", 0, 0),
        ("SystemControlHighlightListAccentMediumBrush", 0, 0),
        ("SystemControlHighlightListAccentHighBrush", 0, 0),
        ("ContentDialogBorderThemeBrush", 0, 0),
    };

    private static void CaptureAccentBrushes(ResourceDictionary root)
    {
        var brushes = new List<(SolidColorBrush, int)>();
        var stops = new List<(GradientStop, int)>();
        var seenBrushes = new HashSet<SolidColorBrush>();

        var accentDict = FindAccentDictionary(root);
        if (accentDict != null)
        {
            foreach (var (themeKey, isLight) in new[] { ("Default", false), ("Dark", false), ("Light", true) })
            {
                if (!accentDict.ThemeDictionaries.TryGetValue(themeKey, out var themedObj) || themedObj is not ResourceDictionary td)
                    continue;

                foreach (var (key, darkShade, lightShade) in AccentBrushMap)
                {
                    if (td.TryGetValue(key, out var val) && val is SolidColorBrush brush && seenBrushes.Add(brush))
                    {
                        brushes.Add((brush, isLight ? lightShade : darkShade));
                    }
                }

                if (td.TryGetValue("TextControlElevationBorderFocusedBrush", out var gradObj) &&
                    gradObj is LinearGradientBrush grad && grad.GradientStops.Count > 0)
                {
                    stops.Add((grad.GradientStops[0], isLight ? 4 : 2));
                }
            }
        }

        _accentBrushes = brushes;
        _accentStops = stops;
    }

    private static ResourceDictionary? FindAccentDictionary(ResourceDictionary dict)
    {
        // Recurse into merged dictionaries FIRST: ResourceDictionary.ContainsKey searches merged
        // dictionaries too, so checking self first would always match Application.Current.Resources
        // (which has no ThemeDictionaries of its own).
        for (int i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            var found = FindAccentDictionary(dict.MergedDictionaries[i]);
            if (found != null) return found;
        }
        if (dict.ThemeDictionaries.Count > 0 && dict.ContainsKey("ReeledAccentResourcesMarker"))
        {
            return dict;
        }
        return null;
    }

    /// <summary>Relative luminance (0..1), for picking readable text on a swatch.</summary>
    public static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2;
        if (max == min)
        {
            h = s = 0;
            return;
        }
        double d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        h /= 6;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        double r, g, b;
        if (s == 0)
        {
            r = g = b = l;
        }
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3);
            g = Hue(p, q, h);
            b = Hue(p, q, h - 1.0 / 3);
        }
        return Color.FromArgb(255, (byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    private static double Hue(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }
}
