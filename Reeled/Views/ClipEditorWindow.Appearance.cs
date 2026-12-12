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

    private void BuildAppearance(Func<LayerAppearance?> current, Action<LayerAppearance> update,
        CaptionStyle? caption = null, Action<LayerAppearance>? preview = null)
    {
        if (current() is not { } appearance) return;
        var group = InspectorSection(ProjectContent, L("Appearance"), "\uE790", expanded: false, key: "appearance");
        var fallback = new LayerPaint(caption?.Rgb ?? 0xffffff);
        PaintRow(caption == null ? "Tint" : "Fill", caption == null ? appearance.Fill : appearance.HideCaptionFill ? null : appearance.Fill ?? fallback,
            fallback, (value, paint) => value with { Fill = paint, HideCaptionFill = caption != null && paint == null });
        PaintRow("Stroke", appearance.Stroke, new LayerPaint(0), (value, paint) => value with { Stroke = paint }, details =>
            Parameter(details, "StrokeWidth", appearance.StrokeWidth, .5, 48, value =>
                Change(style => style with { StrokeWidth = value }) ? value : null, subValue: true,
                preview: value => PreviewAppearance(style => style with { StrokeWidth = value }),
                finishPreview: FinishInspectorPreview, increment: .5));
        PaintRow("Background", appearance.Background, new LayerPaint(0x242424), (value, paint) => value with { Background = paint });
        PaintRow("Shadow", appearance.Shadow, new LayerPaint(0), (value, paint) => value with { Shadow = paint }, details =>
        {
            Parameter(details, "ShadowDistance", appearance.ShadowDistance, 0, 64, value =>
                Change(style => style with { ShadowDistance = value }) ? value : null, subValue: true,
                preview: value => PreviewAppearance(style => style with { ShadowDistance = value }),
                finishPreview: FinishInspectorPreview, increment: 1);
            Parameter(details, "ShadowBlur", appearance.ShadowBlur, 0, 32, value =>
                Change(style => style with { ShadowBlur = value }) ? value : null, subValue: true,
                preview: value => PreviewAppearance(style => style with { ShadowBlur = value }),
                finishPreview: FinishInspectorPreview, increment: .5);
            Parameter(details, "ShadowOpacity", Math.Round(appearance.ShadowOpacity * 100), 0, 100, value =>
                Change(style => style with { ShadowOpacity = value / 100 }) ? value : null, subValue: true,
                preview: value => PreviewAppearance(style => style with { ShadowOpacity = value / 100 }),
                finishPreview: FinishInspectorPreview, increment: 1);
        });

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

            // Keep the toggle row and animated details inside a zero-spacing host so collapsing
            // details never snaps the parent StackPanel's Spacing gap at the end of the animation.
            var host = new StackPanel { Spacing = 0, Tag = group.Fields.Tag };
            AddParameter(host, L(label), row);
            StackPanel? details = null;
            if (addDetails != null)
            {
                details = new StackPanel
                {
                    Spacing = 6,
                    Tag = group.Fields.Tag,
                    Padding = new Thickness(0, 8, 0, 0),
                    Visibility = initial != null ? Visibility.Visible : Visibility.Collapsed,
                    Opacity = initial != null ? 1 : 0
                };
                ClipAnimatedBody(details);
                addDetails(details);
                host.Children.Add(details);
            }
            group.Fields.Children.Add(host);

            toggle.Click += (_, _) =>
            {
                button.IsEnabled = toggle.IsChecked == true;
                Change(value => setter(value, button.IsEnabled ? paint : null));
                if (details != null) Motion.Reveal(details, button.IsEnabled);
            };
            var flyout = new Flyout { Placement = FlyoutPlacementMode.Left };
            button.Flyout = flyout;
            LayerPaint? pendingPreview = null;
            flyout.Opening += (_, _) =>
            {
                if (flyout.Content != null) return;
                flyout.Content = PaintEditor(paint,
                    previewPaint: next =>
                    {
                        pendingPreview = next;
                        swatch.Background = PaintBrush(next);
                        PreviewAppearance(value => setter(value, next));
                    },
                    commit: next =>
                    {
                        pendingPreview = null;
                        if (paint == next)
                        {
                            FinishInspectorPreview(changed: false);
                            return;
                        }
                        paint = next;
                        swatch.Background = PaintBrush(next);
                        Change(value => setter(value, next));
                    });
            };
            flyout.Closed += (_, _) =>
            {
                if (pendingPreview is { } pending)
                {
                    pendingPreview = null;
                    if (pending != paint)
                    {
                        paint = pending;
                        swatch.Background = PaintBrush(pending);
                        Change(value => setter(value, pending));
                    }
                    else FinishInspectorPreview(changed: false);
                }
            };
        }

        void PreviewAppearance(Func<LayerAppearance, LayerAppearance> change)
        {
            if (preview == null || current() is not { } value) return;
            preview(change(value));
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
