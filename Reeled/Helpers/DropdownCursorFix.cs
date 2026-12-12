using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Reeled.Helpers;

/// <summary>
/// Attached behavior applied globally via App.xaml styles to MenuFlyoutPresenter, FlyoutPresenter,
/// and ComboBox:
/// - Resets stale resize/drag cursors to the arrow when a popup opens
/// - Keeps ComboBox hover tooltips synced with selected text (so cropped items stay readable)
/// - Applies uniform styling to RadioMenuFlyoutItem entries
/// </summary>
public static class DropdownCursorFix
{
    public static readonly DependencyProperty FixCursorProperty =
        DependencyProperty.RegisterAttached("FixCursor", typeof(bool), typeof(DropdownCursorFix),
            new PropertyMetadata(false, OnFixCursorChanged));

    // Per-presenter backdrop override ("Glass" gives each root + submenu presenter its own DesktopAcrylicBackdrop;
    // "Solid" clears SystemBackdrop so the presenter renders its opaque background cleanly).
    public static readonly DependencyProperty BackdropModeProperty =
        DependencyProperty.RegisterAttached("BackdropMode", typeof(string), typeof(DropdownCursorFix),
            new PropertyMetadata(null));

    public static string? GetBackdropMode(DependencyObject obj) => (string?)obj.GetValue(BackdropModeProperty);
    public static void SetBackdropMode(DependencyObject obj, string? value) => obj.SetValue(BackdropModeProperty, value);

    // Tracks whether DropdownCursorFix owns a ComboBox's tooltip so caller-provided tooltips aren't clobbered
    private static readonly ConditionalWeakTable<ComboBox, object> ManagedTooltips = new();
    private static readonly object ManagedMarker = new();

    public static bool GetFixCursor(DependencyObject obj) => (bool)obj.GetValue(FixCursorProperty);
    public static void SetFixCursor(DependencyObject obj, bool value) => obj.SetValue(FixCursorProperty, value);

    private static void OnFixCursorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;

        if (d is ComboBox combo)
        {
            CursorHelper.SetElementCursor(combo, InputSystemCursor.Create(InputSystemCursorShape.Arrow));
            combo.Loaded += OnComboLoaded;
            combo.SelectionChanged += OnComboSelectionChanged;
            combo.DropDownOpened += OnComboDropDownOpened;
            combo.DropDownClosed += OnComboDropDownClosed;
        }
        else if (d is FrameworkElement presenter)
        {
            CursorHelper.SetElementCursor(presenter, InputSystemCursor.Create(InputSystemCursorShape.Arrow));
            presenter.Loaded += OnPresenterLoaded;
            presenter.PointerEntered += OnPresenterPointerEntered;
        }
    }

    private static void OnComboLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo) SyncComboTooltip(combo);
    }

    private static void OnComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo) SyncComboTooltip(combo);
    }

    private static void SyncComboTooltip(ComboBox combo)
    {
        bool owned = ManagedTooltips.TryGetValue(combo, out _);
        if (!owned && ToolTipService.GetToolTip(combo) != null) return;

        string? text = combo.SelectedItem switch
        {
            string s => s,
            ContentControl cc => cc.Content?.ToString(),
            null => null,
            var other => other.ToString()
        };

        ManagedTooltips.AddOrUpdate(combo, ManagedMarker);
        ToolTipService.SetToolTip(combo, string.IsNullOrWhiteSpace(text) ? null : text);
    }

    private static void OnPresenterLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        CursorHelper.ShowArrowNow();
        fe.DispatcherQueue?.TryEnqueue(CursorHelper.ShowArrowNow);
        if (fe is MenuFlyoutPresenter menuPresenter)
        {
            ApplyMenuBackdropMode(menuPresenter);
            StyleRadioMenuItems(menuPresenter);
        }
    }

    private static void ApplyMenuBackdropMode(MenuFlyoutPresenter presenter)
    {
        var mode = GetBackdropMode(presenter);
        if (string.Equals(mode, "Glass", System.StringComparison.Ordinal))
        {
            presenter.SystemBackdrop ??= new DesktopAcrylicBackdrop();
        }
        else if (string.Equals(mode, "Solid", System.StringComparison.Ordinal))
        {
            presenter.SystemBackdrop = null;
        }
    }

    private static void StyleRadioMenuItems(MenuFlyoutPresenter presenter)
    {
        var appFont = Application.Current?.Resources.TryGetValue("AppFontFamily", out var f) == true ? f as FontFamily : null;
        foreach (var item in presenter.Items)
        {
            if (item is RadioMenuFlyoutItem radio)
            {
                if (appFont != null) radio.FontFamily = appFont;
                radio.FontSize = 13;
                radio.Padding = new Thickness(11, 8, 11, 9);
                radio.CornerRadius = new CornerRadius(4);
            }
        }
    }

    private static void OnPresenterPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CursorHelper.ShowArrowNow();
    }

    private static void OnComboDropDownOpened(object? sender, object e)
    {
        CursorHelper.ShowArrowNow();
        if (sender is not ComboBox combo) return;
        ApplyArrowToOpenPopups(combo);
        combo.DispatcherQueue?.TryEnqueue(() =>
        {
            ApplyArrowToOpenPopups(combo);
            CursorHelper.ShowArrowNow();
        });
    }

    private static void OnComboDropDownClosed(object? sender, object e)
    {
        CursorHelper.ShowArrowNow();
    }

    private static void ApplyArrowToOpenPopups(FrameworkElement anchor)
    {
        if (anchor.XamlRoot is not { } root) return;
        try
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (popup.Child != null)
                    CursorHelper.SetElementCursor(popup.Child, InputSystemCursor.Create(InputSystemCursorShape.Arrow));
            }
        }
        catch { }
    }
}
