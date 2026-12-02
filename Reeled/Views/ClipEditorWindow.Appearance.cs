using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private static Windows.UI.Color PaintColor(uint rgb) =>
        Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush PaintBrush(LayerPaint paint)
    {
        if (paint.EndColor is not uint stop) return new SolidColorBrush(PaintColor(paint.Color));
        double radians = paint.Angle * Math.PI / 180;
        double dx = Math.Cos(radians), dy = Math.Sin(radians);
        double span = (Math.Abs(dx) + Math.Abs(dy)) / 2;
        return new LinearGradientBrush
        {
            StartPoint = new Point(.5 - dx * span, .5 - dy * span),
            EndPoint = new Point(.5 + dx * span, .5 + dy * span),
            GradientStops =
            {
                new GradientStop { Color = PaintColor(paint.Color), Offset = 0 },
                new GradientStop { Color = PaintColor(stop), Offset = 1 }
            }
        };
    }

    private void BuildAppearance(Func<LayerAppearance?> current, Action<LayerAppearance> update, CaptionStyle? caption = null)
    {
        if (current() is not { } appearance) return;
        var group = InspectorSection(ProjectContent, L("Appearance"), "\uE790", expanded: false, key: "appearance");
        var fallback = new LayerPaint(caption?.Rgb ?? 0xffffff);
        PaintRow(caption == null ? "Tint" : "Fill", caption == null ? appearance.Fill : appearance.HideCaptionFill ? null : appearance.Fill ?? fallback,
            fallback, (value, paint) => value with { Fill = paint, HideCaptionFill = caption != null && paint == null });
        PaintRow("Stroke", appearance.Stroke, new LayerPaint(0), (value, paint) => value with { Stroke = paint });
        Parameter(group.Fields, "StrokeWidth", appearance.StrokeWidth, .5, 48, value =>
            Change(style => style with { StrokeWidth = value }) ? value : null, subValue: true, increment: .5);
        PaintRow("Background", appearance.Background, new LayerPaint(0x242424), (value, paint) => value with { Background = paint });
        PaintRow("Shadow", appearance.Shadow, new LayerPaint(0), (value, paint) => value with { Shadow = paint });
        Parameter(group.Fields, "ShadowDistance", appearance.ShadowDistance, 1, 64, value =>
            Change(style => style with { ShadowDistance = value }) ? value : null, subValue: true, increment: 1);

        void PaintRow(string label, LayerPaint? initial, LayerPaint fallback, Func<LayerAppearance, LayerPaint?, LayerAppearance> setter)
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
            toggle.Click += (_, _) =>
            {
                button.IsEnabled = toggle.IsChecked == true;
                Change(value => setter(value, button.IsEnabled ? paint : null));
            };
            var flyout = new Flyout { Placement = FlyoutPlacementMode.Left };
            button.Flyout = flyout;
            flyout.Opening += (_, _) =>
            {
                if (flyout.Content != null) return;
                var fields = new StackPanel { Width = 215, Spacing = 7 };
                var sample = new Border { Height = 28, Background = PaintBrush(paint), CornerRadius = new CornerRadius(4) };
                fields.Children.Add(sample);
                var ramp = new ToggleSwitch { Header = L("Gradient"), IsOn = paint.EndColor.HasValue };
                fields.Children.Add(ramp);
                AddParameter(fields, L("ColorStart"), Chooser(paint.Color, rgb => Save(paint with { Color = rgb })), width: 78);
                var extra = new StackPanel { Spacing = 6, Visibility = ramp.IsOn ? Visibility.Visible : Visibility.Collapsed };
                uint end = paint.EndColor ?? (paint.Color ^ 0xffffff);
                AddParameter(extra, L("ColorEnd"), Chooser(end, rgb => { end = rgb; Save(paint with { EndColor = rgb }); }), width: 78);
                Parameter(extra, "GradientAngle", paint.Angle, 0, 360, angle =>
                {
                    Save(paint with { Angle = angle });
                    return angle;
                }, increment: 1);
                fields.Children.Add(extra);
                ramp.Toggled += (_, _) =>
                {
                    extra.Visibility = ramp.IsOn ? Visibility.Visible : Visibility.Collapsed;
                    Save(paint with { EndColor = ramp.IsOn ? end : null });
                };
                flyout.Content = fields;

                void Save(LayerPaint next)
                {
                    if (paint == next) return;
                    paint = next;
                    sample.Background = swatch.Background = PaintBrush(next);
                    Change(value => setter(value, next));
                }
            };
        }

        bool Change(Func<LayerAppearance, LayerAppearance> change)
        {
            if (current() is not { } value) return false;
            var next = change(value);
            if (next != value) update(next);
            return true;
        }

        static Reeled.Controls.ColorChooser Chooser(uint rgb, Action<uint> apply)
        {
            var chooser = new Reeled.Controls.ColorChooser { SelectedValue = $"#{rgb:X6}", FlyoutPlacement = FlyoutPlacementMode.Left };
            chooser.ColorCommitted += (_, e) => apply((uint)(e.Color.R << 16 | e.Color.G << 8 | e.Color.B));
            return chooser;
        }
    }
}
