using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Reeled.Helpers;

/// <summary>
/// Theme-correct brushes for code-behind. Application.Current.Resources[...] answers for the APPLICATION's
/// theme (the Windows setting), not the theme of the element that will use the brush, so a brush fetched
/// that way is white-on-white in the light theme whenever Windows itself is dark. This looks the key up in
/// the Light or Dark theme dictionary that matches the element, and <see cref="Track"/> re-runs the caller's
/// painting whenever that element's theme changes.
/// </summary>
public static class ThemeBrushes
{
    private static readonly Dictionary<(string Key, bool Light), Brush> Cache = new();

    /// <summary>
    /// Brushes the app doesn't define itself. WinUI's own follow Windows' theme even when taken from the Light
    /// dictionary (dark boxes and a pale pink "red" on white), so these are its values for each theme.
    /// </summary>
    private static readonly Dictionary<string, (uint Light, uint Dark)> WinUi = new()
    {
        ["ControlStrongStrokeColorDefaultBrush"] = (0x72000000, 0x8BFFFFFF),
        ["SolidBackgroundFillColorSecondaryBrush"] = (0xFFEEEEEE, 0xFF1C1C1C),
        ["SolidBackgroundFillColorTertiaryBrush"] = (0xFFF9F9F9, 0xFF282828),
        ["SurfaceStrokeColorFlyoutBrush"] = (0x0F000000, 0x33000000),
        ["SystemFillColorAttentionBackgroundBrush"] = (0x80F6F6F6, 0x08FFFFFF),
        ["SystemFillColorCautionBackgroundBrush"] = (0xFFFFF4CE, 0xFF433519),
        ["SystemFillColorCautionBrush"] = (0xFF9D5D00, 0xFFFCE100),
        ["SystemFillColorCriticalBrush"] = (0xFFC42B1C, 0xFFFF99A4),
        ["SystemFillColorSuccessBrush"] = (0xFF0F7B0F, 0xFF6CCB5F),
        ["TextFillColorDisabledBrush"] = (0x5C000000, 0x5DFFFFFF),
        ["TextOnAccentFillColorPrimaryBrush"] = (0xFFFFFFFF, 0xFF000000),
    };

    /// <summary>The theme an element is actually rendered with.</summary>
    public static ElementTheme ThemeOf(FrameworkElement? element)
    {
        var theme = element?.ActualTheme ?? ElementTheme.Default;
        return theme == ElementTheme.Default ? App.CurrentTheme : theme;
    }

    public static Brush Get(string key, FrameworkElement? owner) => Get(key, ThemeOf(owner));

    public static Brush Get(string key, ElementTheme theme)
    {
        if (theme == ElementTheme.Default) theme = App.CurrentTheme;
        bool light = theme == ElementTheme.Light;
        if (Cache.TryGetValue((key, light), out var cached)) return cached;

        if (WinUi.TryGetValue(key, out var argb))
        {
            uint value = light ? argb.Light : argb.Dark;
            return Cache[(key, light)] = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value));
        }

        var resources = Application.Current?.Resources;
        if (resources != null)
        {
            object? found = Find(resources, key, light ? "Light" : "Dark", 0) ?? Find(resources, key, "Default", 0);
            if (found is Brush brush)
            {
                // Brushes are shared instances (the accent is repainted in place), so they are safe to keep
                Cache[(key, light)] = brush;
                return brush;
            }
            if (resources.TryGetValue(key, out var fallback) && fallback is Brush fb) return fb;
        }
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    /// <summary>Sets a brush property now and keeps it right when the element enters the tree or its theme changes.</summary>
    public static void Bind(FrameworkElement element, DependencyProperty property, string key)
    {
        Track(element, () => element.SetValue(property, Get(key, element)));
    }

    /// <summary>
    /// Runs <paramref name="refresh"/> now, when the element is loaded (its real theme is known only once it
    /// is in the tree) and whenever its theme changes.
    /// </summary>
    public static void Track(FrameworkElement element, Action refresh)
    {
        refresh();
        element.Loaded += (s, e) => refresh();
        element.ActualThemeChanged += (s, e) => refresh();
    }

    /// <summary>One entry of the Light, Dark or Default theme dictionaries of the application, or null.</summary>
    internal static object? FindInTheme(string key, string themeKey)
    {
        var resources = Application.Current?.Resources;
        return resources == null ? null : Find(resources, key, themeKey, 0);
    }

    private static object? Find(ResourceDictionary dict, string key, string themeKey, int depth)
    {
        if (depth > 8) return null;
        try
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themed) && themed is ResourceDictionary td)
            {
                if (td.TryGetValue(key, out var value)) return value;
                var inner = Find(td, key, themeKey, depth + 1);
                if (inner != null) return inner;
            }
        }
        catch { }

        // Later dictionaries win, as in a normal lookup
        try
        {
            for (int i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var found = Find(dict.MergedDictionaries[i], key, themeKey, depth + 1);
                if (found != null) return found;
            }
        }
        catch { }
        return null;
    }
}
