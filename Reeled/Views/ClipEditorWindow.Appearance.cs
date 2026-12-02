using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private static Windows.UI.Color PaintColor(uint rgb) =>
        Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush PaintBrush(LayerPaint paint)
    {
        if (!paint.IsGradient) return new SolidColorBrush(PaintColor(paint.Color));
        var (dx, dy) = paint.Direction();
        double span = (Math.Abs(dx) + Math.Abs(dy)) / 2;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(.5 - dx * span, .5 - dy * span),
            EndPoint = new Point(.5 + dx * span, .5 + dy * span)
        };
        foreach (var stop in paint.Points()) brush.GradientStops.Add(new GradientStop { Color = PaintColor(stop.Color), Offset = stop.Position });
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
                var fields = new StackPanel { Width = 244, Spacing = 8 };
                var sample = new Border { Height = 28, Background = PaintBrush(paint), CornerRadius = new CornerRadius(4) };
                var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                var solid = new RadioButton { Content = L("SolidPaint"), IsChecked = !paint.IsGradient };
                var gradient = new RadioButton { Content = L("Gradient"), IsChecked = paint.IsGradient };
                modes.Children.Add(solid);
                modes.Children.Add(gradient);
                fields.Children.Add(modes);
                fields.Children.Add(sample);
                AddParameter(fields, L("ColorStart"), Chooser(paint.Color, rgb => Save(paint with { Color = rgb })), width: 78);
                var extra = new StackPanel { Spacing = 7, Visibility = paint.IsGradient ? Visibility.Visible : Visibility.Collapsed };
                var points = new StackPanel { Spacing = 4 };
                uint end = paint.EndColor ?? (paint.Color ^ 0xffffff);
                extra.Children.Add(new ScrollViewer { Content = points, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
                AddParameter(extra, L("ColorEnd"), Chooser(end, rgb => { end = rgb; Save(paint with { EndColor = rgb }); }), width: 78);
                Parameter(extra, "GradientAngle", paint.Angle, 0, 360, angle =>
                {
                    Save(paint with { Angle = angle });
                    return angle;
                }, increment: 1);
                var add = new Button { Content = L("AddColorStop"), HorizontalAlignment = HorizontalAlignment.Stretch };
                extra.Children.Add(add);
                add.Click += (_, _) =>
                {
                    if (paint.Stops.Length >= 8) return;
                    var positions = paint.Points().Select(stop => stop.Position).ToArray();
                    var gap = positions.Zip(positions.Skip(1), (left, right) => (left, right)).MaxBy(pair => pair.right - pair.left);
                    Save(paint with { Stops = paint.Stops.Add(new(Math.Round((gap.left + gap.right) / 2, 4), paint.Color)) });
                    RebuildStops();
                };
                RebuildStops();
                fields.Children.Add(extra);
                solid.Checked += (_, _) => SetMode(false);
                gradient.Checked += (_, _) => SetMode(true);
                flyout.Content = fields;

                void SetMode(bool isGradient)
                {
                    extra.Visibility = isGradient ? Visibility.Visible : Visibility.Collapsed;
                    Save(paint with { EndColor = isGradient ? end : null });
                }

                void RebuildStops()
                {
                    points.Children.Clear();
                    add.IsEnabled = paint.Stops.Length < 8;
                    foreach (var stop in paint.Stops.OrderBy(stop => stop.Position))
                    {
                        var current = stop;
                        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                        var range = new Slider { Width = 122, Minimum = 1, Maximum = 99, StepFrequency = 1,
                            Value = stop.Position * 100, IsThumbToolTipEnabled = true };
                        Describe(range, L("ColorStopPosition"));
                        bool dragging = false;
                        range.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => dragging = true), true);
                        range.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
                        {
                            dragging = false;
                            MoveStop(range.Value);
                        }), true);
                        range.ValueChanged += (_, e) => MoveStop(e.NewValue);
                        line.Children.Add(range);
                        line.Children.Add(Chooser(stop.Color, color => Update(current with { Color = color })));
                        line.Children.Add(InspectorButton("Remove", "\uE74D", () =>
                        {
                            Save(paint with { Stops = paint.Stops.Remove(current) });
                            RebuildStops();
                        }));
                        points.Children.Add(line);

                        void MoveStop(double value)
                        {
                            double position = value / 100;
                            if (paint.Stops.Any(other => other != current && Math.Abs(other.Position - position) < .00001))
                            {
                                sample.Background = PaintBrush(paint);
                                if (!dragging) range.Value = current.Position * 100;
                                return;
                            }
                            var next = current with { Position = position };
                            if (dragging) sample.Background = PaintBrush(paint with { Stops = paint.Stops.Replace(current, next) });
                            else Update(next);
                        }

                        void Update(PaintStop stop)
                        {
                            if (stop == current) return;
                            Save(paint with { Stops = paint.Stops.Replace(current, stop) });
                            current = stop;
                        }
                    }
                }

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
