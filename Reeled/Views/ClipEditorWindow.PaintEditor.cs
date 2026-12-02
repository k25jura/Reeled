using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Reeled.Controls;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Windows.System;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private FrameworkElement PaintEditor(LayerPaint initial, Action<LayerPaint> commit)
    {
        const double width = 254, inset = 12, handleWidth = 24;
        const int start = -1, end = -2;
        var paint = initial;
        uint endColor = paint.EndColor ?? (paint.Color ^ 0xffffff);
        var fields = new StackPanel { Width = width, Spacing = 8 };
        var toolbar = new Grid { ColumnSpacing = 4 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition());
        toolbar.ColumnDefinitions.Add(new ColumnDefinition());
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var solid = new Button { Content = L("SolidPaint"), HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        var gradient = new Button { Content = L("Gradient"), HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        var add = new Button { Content = new FontIcon { Glyph = "\uE710", FontSize = 14 }, Width = 32, Padding = new Thickness(0) };
        Describe(add, L("AddColorStop"));
        Grid.SetColumn(gradient, 1);
        Grid.SetColumn(add, 2);
        toolbar.Children.Add(solid);
        toolbar.Children.Add(gradient);
        toolbar.Children.Add(add);
        fields.Children.Add(toolbar);

        var swatch = new Border { CornerRadius = new CornerRadius(4), Height = 28, Width = width - 2 * inset };
        var backdrop = new Grid { Height = 28, Width = swatch.Width, CornerRadius = new CornerRadius(4) };
        for (int i = 0; i < 16; i++) backdrop.ColumnDefinitions.Add(new ColumnDefinition());
        backdrop.RowDefinitions.Add(new RowDefinition());
        backdrop.RowDefinitions.Add(new RowDefinition());
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 16; x++)
        {
            var square = new Border { Background = new SolidColorBrush((x + y) % 2 == 0 ? PaintColor(0x5c5c5c) : PaintColor(0x919191)) };
            Grid.SetRow(square, y);
            Grid.SetColumn(square, x);
            backdrop.Children.Add(square);
        }
        Grid.SetColumnSpan(swatch, 16);
        Grid.SetRowSpan(swatch, 2);
        backdrop.Children.Add(swatch);
        var surface = new Canvas { Height = 48, Width = width };
        Canvas.SetLeft(backdrop, inset);
        surface.Children.Add(backdrop);
        fields.Children.Add(surface);
        var angles = new StackPanel();
        Parameter(angles, "GradientAngle", paint.Angle, 0, 360, angle =>
        {
            Save(paint with { Angle = angle });
            return angle;
        }, increment: 1);
        fields.Children.Add(angles);

        var colorPanel = new StackPanel { Spacing = 9, Visibility = Visibility.Collapsed };
        fields.Children.Add(colorPanel);
        var solidHit = new Button { Width = swatch.Width, Height = swatch.Height, Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        Canvas.SetLeft(solidHit, inset);
        Describe(solidHit, L("EditPaintColor"));
        solidHit.Click += (_, _) => OpenColor(start);
        solid.Click += (_, _) => SetMode(false);
        gradient.Click += (_, _) => SetMode(true);
        add.Click += (_, _) => AddStop();
        RebuildHandles();

        void SetMode(bool useGradient)
        {
            if (paint.IsGradient == useGradient)
            {
                if (!useGradient) OpenColor(start);
                return;
            }
            CloseColor();
            if (paint.EndColor is uint color) endColor = color;
            Save(paint with { EndColor = useGradient ? endColor : null });
            RebuildHandles();
            if (!useGradient) OpenColor(start);
        }

        PaintStop Read(int index) => index switch
        {
            start => new(0, paint.Color, paint.Opacity),
            end => new(1, paint.EndColor ?? endColor, paint.EndOpacity),
            _ => paint.Stops[index]
        };

        LayerPaint Replace(int index, PaintStop stop) => index switch
        {
            start => paint with { Color = stop.Color, Opacity = stop.Opacity },
            end => paint with { EndColor = stop.Color, EndOpacity = stop.Opacity },
            _ => paint with { Stops = paint.Stops.SetItem(index, stop) }
        };

        void Save(LayerPaint next)
        {
            swatch.Background = PaintBrush(next);
            if (next == paint) return;
            paint = next;
            commit(next);
        }

        void AddStop()
        {
            if (!paint.IsGradient || paint.Stops.Length >= 8) return;
            var points = paint.Points().ToArray();
            var gap = points.Zip(points.Skip(1), (left, right) => (left, right)).MaxBy(pair => pair.right.Position - pair.left.Position);
            double position = Math.Round((gap.left.Position + gap.right.Position) / 2, 4);
            var (color, opacity) = LayerPaint.Sample(position, points);
            Save(paint with { Stops = paint.Stops.Add(new(position, color, opacity)) });
            RebuildHandles();
            OpenColor(paint.Stops.Length - 1);
        }

        void RebuildHandles()
        {
            surface.Children.Clear();
            surface.Children.Add(backdrop);
            swatch.Background = PaintBrush(paint);
            solid.Style = (Style)Application.Current.Resources[paint.IsGradient ? "DefaultButtonStyle" : "AccentButtonStyle"];
            gradient.Style = (Style)Application.Current.Resources[paint.IsGradient ? "AccentButtonStyle" : "DefaultButtonStyle"];
            add.Visibility = angles.Visibility = paint.IsGradient ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = paint.Stops.Length < 8;
            surface.Height = paint.IsGradient ? 48 : 29;
            if (!paint.IsGradient) { surface.Children.Add(solidHit); return; }
            AddHandle(start);
            for (int index = 0; index < paint.Stops.Length; index++) AddHandle(index);
            AddHandle(end);
        }

        void AddHandle(int index)
        {
            var original = Read(index);
            var arrow = new Polygon
            {
                Points = new PointCollection { new(0, 15), new(0, 7), new(7, 0), new(14, 7), new(14, 15) },
                Fill = new SolidColorBrush(PaintColor(original.Color)),
                Stroke = Brush("TextFillColorPrimaryBrush"), StrokeThickness = 1.4, IsHitTestVisible = false
            };
            var handle = new Button { Content = arrow, Width = handleWidth, Height = 22, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
            Describe(handle, $"{L("EditColorStop")} · {original.Position:P0}");
            var marker = new Grid { Children = { handle } };
            PlaceHandle(original.Position);
            Canvas.SetTop(marker, 25);
            surface.Children.Add(marker);
            bool dragging = false;
            uint? pointer = null;
            var origin = 0d;
            double position = original.Position;
            handle.Click += (_, _) => OpenColor(index);
            if (index < 0) return;
            var dragTarget = new Border { Width = handleWidth, Height = 22,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            marker.Children.Add(dragTarget);
            CursorHelper.SetElementCursor(dragTarget, Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast));
            dragTarget.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(surface);
                if (!point.Properties.IsLeftButtonPressed || pointer.HasValue || !dragTarget.CapturePointer(e.Pointer)) return;
                original = Read(index);
                dragging = false;
                pointer = e.Pointer.PointerId;
                origin = point.Position.X;
                position = original.Position;
                e.Handled = true;
            };
            dragTarget.PointerMoved += (_, e) =>
            {
                if (pointer != e.Pointer.PointerId || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
                var dx = e.GetCurrentPoint(surface).Position.X - origin;
                if (!dragging && Math.Abs(dx) < 4) return;
                dragging = true;
                position = Candidate(original.Position + dx / (width - 2 * inset));
                PlaceHandle(position);
                swatch.Background = PaintBrush(Replace(index, original with { Position = position }));
                e.Handled = true;
            };
            dragTarget.PointerReleased += (_, e) =>
            {
                if (pointer != e.Pointer.PointerId) return;
                pointer = null;
                dragTarget.ReleasePointerCapture(e.Pointer);
                if (dragging)
                {
                    Save(Replace(index, original with { Position = position }));
                    CloseColor();
                }
                else OpenColor(index);
                e.Handled = true;
            };
            dragTarget.PointerCaptureLost += (_, e) =>
            {
                if (pointer != e.Pointer.PointerId) return;
                pointer = null;
                PlaceHandle(Read(index).Position);
                swatch.Background = PaintBrush(paint);
            };
            handle.KeyDown += (_, e) =>
            {
                if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
                CloseColor();
                var stop = Read(index);
                double next = Candidate(stop.Position + (e.Key == VirtualKey.Left ? -.01 : .01));
                Save(Replace(index, stop with { Position = next }));
                PlaceHandle(next);
                e.Handled = true;
            };

            void PlaceHandle(double value)
            {
                Canvas.SetLeft(marker, inset - handleWidth / 2 + value * (width - 2 * inset));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(handle, $"{L("EditColorStop")} · {value:P0}");
            }
            double Candidate(double value)
            {
                var next = Math.Clamp(Math.Round(value, 3), .001, .999);
                return paint.Stops.Where((_, i) => i != index).Any(stop => Math.Abs(stop.Position - next) < .001)
                    ? Read(index).Position : next;
            }
        }

        void CloseColor()
        {
            colorPanel.Visibility = Visibility.Collapsed;
            colorPanel.Children.Clear();
            swatch.Background = PaintBrush(paint);
        }

        void OpenColor(int index)
        {
            CloseColor();
            var stop = Read(index);
            var picker = new ColorPad(width);
            picker.SetColor(PaintColor(stop.Color));
            var opacity = new Slider { Header = L("ColorOpacity"), Maximum = 100, StepFrequency = 1, Value = stop.Opacity * 100 };
            var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right };
            var apply = new Button { Content = L("Apply"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            var cancel = new Button { Content = loc["Common_Cancel"] };
            commands.Children.Add(cancel);
            commands.Children.Add(apply);
            if (index >= 0)
                commands.Children.Insert(0, InspectorButton("Remove", "\uE74D", () =>
                {
                    Save(paint with { Stops = paint.Stops.RemoveAt(index) });
                    CloseColor();
                    RebuildHandles();
                }));
            colorPanel.Children.Add(picker);
            colorPanel.Children.Add(opacity);
            colorPanel.Children.Add(commands);
            colorPanel.Visibility = Visibility.Visible;
            picker.ColorChanged += _ => Preview();
            opacity.ValueChanged += (_, _) => Preview();
            cancel.Click += (_, _) => CloseColor();
            apply.Click += (_, _) =>
            {
                var current = Draft();
                if (index == end) endColor = current.Color;
                Save(Replace(index, current));
                CloseColor();
                RebuildHandles();
            };

            void Preview() => swatch.Background = PaintBrush(Replace(index, Draft()));
            PaintStop Draft()
            {
                var color = picker.Color;
                return stop with { Color = (uint)(color.R << 16 | color.G << 8 | color.B), Opacity = opacity.Value / 100 };
            }
        }

        return new ScrollViewer { Content = fields, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
