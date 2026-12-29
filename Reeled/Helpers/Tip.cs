using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Reeled.Helpers;

/// <summary>
/// Tooltips that also name the control for screen readers. WinUI doesn't do that by itself, so an icon
/// button with only a tooltip is announced as just "button". Use this instead of ToolTipService.
/// </summary>
internal static class Tip
{
    /// <summary>The name this helper gave a control, to tell it from one that was set on purpose.</summary>
    private static readonly DependencyProperty GivenNameProperty =
        DependencyProperty.RegisterAttached("GivenName", typeof(string), typeof(Tip), new PropertyMetadata(string.Empty));

    public static void Set(DependencyObject element, object? tip)
    {
        ToolTipService.SetToolTip(element, tip);
        // A visible label beats the tooltip; so does a name someone chose
        if (tip is not string text || element is not Control || AutomationProperties.GetLabeledBy(element) != null) return;
        string current = AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(current) && current != (string)element.GetValue(GivenNameProperty)) return;
        AutomationProperties.SetName(element, text);
        element.SetValue(GivenNameProperty, text);
    }
}
