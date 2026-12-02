using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private static Windows.UI.Color PaintColor(uint rgb, double opacity = 1) =>
        Windows.UI.Color.FromArgb((byte)Math.Round(opacity * 255), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush PaintBrush(LayerPaint paint)
    {
        if (!paint.IsGradient) return new SolidColorBrush(PaintColor(paint.Color, paint.Opacity));
        var (dx, dy) = paint.Direction();
        double span = (Math.Abs(dx) + Math.Abs(dy)) / 2;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(.5 - dx * span, .5 - dy * span),
            EndPoint = new Point(.5 + dx * span, .5 + dy * span)
        };
        foreach (var stop in paint.Points())
            brush.GradientStops.Add(new GradientStop { Color = PaintColor(stop.Color, stop.Opacity), Offset = stop.Position });
        return brush;
    }

    private void BuildAppearance(Func<LayerAppearance?> current, Action<LayerAppearance> update, CaptionStyle? caption = null)
    {
        if (current() is not { } appearance) return;
        var group = InspectorSection(ProjectContent, L("Appearance"), "\uE790", expanded: false, key: "appearance");
        var fallback = new LayerPaint(caption?.Rgb ?? 0xffffff);
        PaintRow(caption == null ? "Tint" : "Fill", caption == null ? appearance.Fill : appearance.HideCaptionFill ? null : appearance.Fill ?? fallback,
            fallback, (value, paint) => value with { Fill = paint, HideCaptionFill = caption != null && paint == null });
        PaintRow("Stroke", appearance.Stroke, new LayerPaint(0), (value, paint) => value with { Stroke = paint }, details =>
            Parameter(details, "StrokeWidth", appearance.StrokeWidth, .5, 48, value =>
                Change(style => style with { StrokeWidth = value }) ? value : null, subValue: true, increment: .5));
        PaintRow("Background", appearance.Background, new LayerPaint(0x242424), (value, paint) => value with { Background = paint });
        PaintRow("Shadow", appearance.Shadow, new LayerPaint(0), (value, paint) => value with { Shadow = paint }, details =>
            Parameter(details, "ShadowDistance", appearance.ShadowDistance, 1, 64, value =>
                Change(style => style with { ShadowDistance = value }) ? value : null, subValue: true, increment: 1));

        void PaintRow(string label, LayerPaint? initial, LayerPaint fallback, Func<LayerAppearance, LayerPaint?, LayerAppearance> setter,
            Action<StackPanel>? addDetails = null)
        {
            var paint = initial ?? fallback;
            var swatch = new Border { Width = 25, Height = 14, CornerRadius = new CornerRadius(3), Background = PaintBrush(paint) };
            var button = new DropDownButton { Content = swatch, MinWidth = 0, Padding = new Thickness(7, 4, 7, 4),
                IsEnabled = initial != null };
            Describe(button, L(label));
            var toggle = new CheckBox { IsChecked = initial != null, MinWidth = 0, Padding = new Thickness(0) };
            Describe(toggle, L(label));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { toggle, button } };
            AddParameter(group.Fields, L(label), row);
            StackPanel? details = null;
            if (addDetails != null)
            {
                details = new StackPanel { Tag = group.Fields.Tag, Visibility = initial != null ? Visibility.Visible : Visibility.Collapsed,
                    Opacity = initial != null ? 1 : 0 };
                ClipAnimatedBody(details);
                addDetails(details);
                group.Fields.Children.Add(details);
            }
            toggle.Click += (_, _) =>
            {
                button.IsEnabled = toggle.IsChecked == true;
                Change(value => setter(value, button.IsEnabled ? paint : null));
                if (details != null) Motion.Reveal(details, button.IsEnabled);
            };
            var flyout = new Flyout { Placement = FlyoutPlacementMode.Left };
            button.Flyout = flyout;
            flyout.Opening += (_, _) =>
            {
                if (flyout.Content != null) return;
                flyout.Content = PaintEditor(paint, next =>
                {
                    if (paint == next) return;
                    paint = next;
                    swatch.Background = PaintBrush(next);
                    Change(value => setter(value, next));
                });
            };
        }

        bool Change(Func<LayerAppearance, LayerAppearance> change)
        {
            if (current() is not { } value) return false;
            var next = change(value);
            if (next != value) update(next);
            return true;
        }
    }
}
