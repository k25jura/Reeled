using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Reeled.Helpers;

/// <summary>
/// Attached behavior applied globally via App.xaml styles to MenuFlyoutPresenter, FlyoutPresenter,
/// and ComboBox so default Windows dropdown popups never flash a stale resize cursor when opened
/// over resize handles or numeric drag fields.
/// </summary>
public static class DropdownCursorFix
{
    public static readonly DependencyProperty FixCursorProperty =
        DependencyProperty.RegisterAttached("FixCursor", typeof(bool), typeof(DropdownCursorFix),
            new PropertyMetadata(false, OnFixCursorChanged));

    public static bool GetFixCursor(DependencyObject obj) => (bool)obj.GetValue(FixCursorProperty);
    public static void SetFixCursor(DependencyObject obj, bool value) => obj.SetValue(FixCursorProperty, value);

    private static void OnFixCursorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;

        if (d is ComboBox combo)
        {
            CursorHelper.SetElementCursor(combo, InputSystemCursor.Create(InputSystemCursorShape.Arrow));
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

    private static void OnPresenterLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        CursorHelper.ShowArrowNow();
        fe.DispatcherQueue?.TryEnqueue(CursorHelper.ShowArrowNow);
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
