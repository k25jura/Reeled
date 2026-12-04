using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Reeled.Models.Editing;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record MotionTarget(Guid? Layer, int Segment = -1);
    private Action? updateKeyframeButtons;

    private (TimeSpan Start, TimeSpan Length, ImmutableArray<MotionKeyframe> Keys, MotionPose Base)? ReadMotion(MotionTarget target)
    {
        if (target.Layer is Guid id)
        {
            var item = document.Sequence.Elements.FirstOrDefault(item => item.Id == id && item.Kind != ElementKind.Audio);
            return item == null ? null : (item.Start, item.Length, item.Keyframes, MotionPose.From(item));
        }
        if (target.Segment < 0 || target.Segment >= document.Sequence.Segments.Length ||
            document.Sequence.Segments[target.Segment] is not { VideoRemoved: false } segment) return null;
        return (document.StartOf(target.Segment), segment.Duration, segment.Keyframes, MotionPose.From(segment));
    }

    private MotionTarget? SelectedMotionTarget() => SelectedElement() is { } item ?
        item.Kind == ElementKind.Audio ? null : new MotionTarget(item.Id) :
        selectedAudio == null && document.Selected is { VideoRemoved: false } ? new MotionTarget(null, document.Selection) : null;

    private EditElement AtPlayhead(EditElement item) => item.Keyframes.IsEmpty ? item :
        MotionKeyframes.At(item.Keyframes, document.Position - item.Start, MotionPose.From(item)).Apply(item);

    private EditSegment AtPlayhead(EditSegment segment, int index) => segment.Keyframes.IsEmpty ? segment :
        MotionKeyframes.At(segment.Keyframes, document.Position - document.StartOf(index), MotionPose.From(segment)).Apply(segment);

    private TimeSpan KeyTime(TimeSpan absolute, TimeSpan start, TimeSpan length)
    {
        var fps = EffectiveFrame(document.Sequence.Canvas, document.Sequence.PrimarySource).FrameRate;
        double frame = Math.Round((absolute - start).TotalSeconds * fps);
        var last = TimeSpan.FromTicks(Math.Max(0, length.Ticks - TimeSpan.FromSeconds(1 / fps).Ticks));
        return TimeSpan.FromTicks(Math.Clamp(TimeSpan.FromSeconds(frame / fps).Ticks, 0, last.Ticks));
    }

    private void StoreMotion(MotionTarget target, ImmutableArray<MotionKeyframe> keys, MotionPose? pose = null)
    {
        if (target.Layer is Guid id)
        {
            if (document.Sequence.Elements.FirstOrDefault(item => item.Id == id) is not { } item) return;
            document.PutElement((pose?.Apply(item) ?? item) with { Keyframes = keys });
        }
        else
        {
            var segment = document.Sequence.Segments[target.Segment];
            document.PutSegment(target.Segment, (pose?.Apply(segment) ?? segment) with { Keyframes = keys });
        }
    }

    private void SavePose(MotionTarget target, MotionPose pose, bool refresh = true)
    {
        if (ReadMotion(target) is not { } motion) return;
        var time = KeyTime(document.Position, motion.Start, motion.Length);
        var current = MotionKeyframes.At(motion.Keys, document.Position - motion.Start, motion.Base);
        if (pose == current) return;
        if (motion.Keys.IsEmpty) StoreMotion(target, motion.Keys, pose);
        else
        {
            var key = motion.Keys.FirstOrDefault(key => key.Time == time);
            if (key == null && motion.Keys.Length >= 256) return;
            StoreMotion(target, MotionKeyframes.Put(motion.Keys, new(time, pose, key?.Easing ?? KeyframeEasing.Linear)));
        }
        updateKeyframeButtons?.Invoke();
        if (refresh) RefreshInspectorEdit();
    }

    private static MotionPose ApplyAdjustment(MotionPose pose, VideoAdjustment fx) => pose with
    {
        X = fx.X, Y = fx.Y, Scale = fx.Scale, ScaleX = fx.ScaleX, ScaleY = fx.ScaleY, Rotation = fx.Rotation,
        FlipX = fx.FlipX, FlipY = fx.FlipY
    };

    private void BuildKeyframeControls(InspectorGroup group, MotionTarget target)
    {
        if (ReadMotion(target) is not { } motion) return;
        var row = InspectorHeading(group.Fields, L("Keyframes"), divider: false);
        bool enabled = !motion.Keys.IsEmpty;
        var timer = InspectorButton(enabled ? "DisableKeyframes" : "EnableKeyframes", "\uE916", () =>
        {
            if (ReadMotion(target) is not { } current) return;
            if (current.Keys.IsEmpty) ToggleKeyframe(target);
            else
            {
                var pose = MotionKeyframes.At(current.Keys, document.Position - current.Start, current.Base);
                StoreMotion(target, [], pose);
                RefreshEdit();
            }
        });
        if (enabled) timer.Foreground = Brush("AccentTextFillColorPrimaryBrush");
        row.Children.Add(timer);
        row.Children.Add(InspectorButton("PreviousKeyframe", "\uE76B", () => Jump(-1), enabled));
        var diamond = InspectorButton("ToggleKeyframe", "\uE735", () => ToggleKeyframe(target));
        var marker = new Polygon
        {
            Points = new PointCollection { new(6, 0), new(12, 6), new(6, 12), new(0, 6) },
            Width = 12, Height = 12,
            StrokeThickness = 1.4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        diamond.Content = marker;
        row.Children.Add(diamond);
        row.Children.Add(InspectorButton("NextKeyframe", "\uE76C", () => Jump(1), enabled));
        updateKeyframeButtons = () =>
        {
            if (ReadMotion(target) is not { } state) return;
            bool active = state.Keys.Any(key => key.Time == KeyTime(document.Position, state.Start, state.Length));
            var accentBrush = Brush("AccentFillColorDefaultBrush");
            var inkBrush = Brush("TextFillColorPrimaryBrush");
            marker.Fill = active ? accentBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            marker.Stroke = active ? accentBrush : inkBrush;
        };
        updateKeyframeButtons();

        void Jump(int direction)
        {
            if (ReadMotion(target) is not { } state) return;
            var time = document.Position - state.Start;
            var visible = state.Keys.Where(key => key.Time >= TimeSpan.Zero && key.Time < state.Length);
            var key = direction < 0 ? visible.LastOrDefault(key => key.Time < time) : visible.FirstOrDefault(key => key.Time > time);
            if (key == null) return;
            PausePlayback();
            SeekTo(state.Start + key.Time);
        }
    }

    private void ToggleKeyframe(MotionTarget target, bool addOnly = false)
    {
        if (ReadMotion(target) is not { } state) return;
        var time = KeyTime(document.Position, state.Start, state.Length);
        var value = MotionKeyframes.At(state.Keys, time, state.Base);
        var current = state.Keys.FirstOrDefault(key => key.Time == time);
        if (current != null && addOnly) return;
        if (current == null && state.Keys.Length >= 256) return;
        var keys = current == null ? MotionKeyframes.Put(state.Keys, new(time, value)) : state.Keys.Remove(current);
        StoreMotion(target, keys, keys.IsEmpty ? value : null);
        RefreshEdit();
        if (current == null && (document.Position < state.Start || document.Position >= state.Start + state.Length))
            SeekTo(state.Start + time);
    }

    private void RefreshMotionInspector()
    {
        if (!projectPanelOpen || activeProjectTab != 0 || SelectedMotionTarget() is not { } target ||
            ReadMotion(target) is not { } state || state.Keys.IsEmpty) return;
        shownProjectPanel = null;
        RefreshProjectPanel();
    }

    private void DrawKeyframes(MotionTarget target, double top, double height, double left, double right)
    {
        if (ReadMotion(target) is not { } state || state.Keys.IsEmpty) return;
        foreach (var key in state.Keys)
        {
            if (key.Time < TimeSpan.Zero || key.Time >= state.Length || state.Start + key.Time >= document.Duration) continue;
            var x = (state.Start + key.Time).TotalSeconds * scale;
            if (x + 7 < left || x - 7 > right) continue;
            var mark = new Border
            {
                Width = 19, Height = 18, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = new Polygon { Points = new PointCollection { new(7, 0), new(14, 7), new(7, 14), new(0, 7) },
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Fill = Brush("AccentFillColorDefaultBrush"), Stroke = new SolidColorBrush(Microsoft.UI.Colors.Black),
                    StrokeThickness = 1.5, IsHitTestVisible = false },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(mark, L("Keyframe"));
            Describe(mark, $"{L("Keyframe")} · {TimeLabel(state.Start + key.Time)} · {L("Easing" + key.Easing)}");
            Place(mark, Math.Max(left, x - 9.5), top + height - 17.5);
            BindKeyframe(mark, target, key);
        }
    }

    private void BindKeyframe(Border mark, MotionTarget target, MotionKeyframe key)
    {
        uint? pointer = null;
        double startX = 0, left = 0;
        TimeSpan pending = key.Time;
        EditSequence? before = null;
        mark.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(Lanes);
            if (!point.Properties.IsLeftButtonPressed || timelineItemPointer.HasValue || !mark.CapturePointer(e.Pointer)) return;
            timelineItemPointer = pointer = e.Pointer.PointerId;
            before = document.Sequence;
            startX = point.Position.X;
            left = Canvas.GetLeft(mark);
            pending = key.Time;
            e.Handled = true;
        };
        mark.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId || ReadMotion(target) is not { } state) return;
            double dx = e.GetCurrentPoint(Lanes).Position.X - startX;
            pending = Math.Abs(dx) < 3 ? key.Time : KeyTime(state.Start + key.Time + TimeSpan.FromSeconds(dx / scale), state.Start,
                TimeSpan.FromTicks(Math.Min(state.Length.Ticks, Math.Max(0, (document.Duration - state.Start).Ticks))));
            Canvas.SetLeft(mark, left + (pending - key.Time).TotalSeconds * scale);
            e.Handled = true;
        };
        mark.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            pointer = timelineItemPointer = null;
            mark.ReleasePointerCapture(e.Pointer);
            if (before == document.Sequence && ReadMotion(target) is { } state)
            {
                if (pending != key.Time)
                {
                    if (!state.Keys.Any(other => other.Time == pending))
                        StoreMotion(target, MotionKeyframes.Put(state.Keys.Remove(key), key with { Time = pending }));
                    else pending = key.Time;
                    RefreshEdit();
                }
                SelectKeyframe(target, state.Start + pending);
            }
            ScheduleTimelineDraw();
            e.Handled = true;
        };
        mark.PointerCaptureLost += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            pointer = timelineItemPointer = null;
            Canvas.SetLeft(mark, left);
            ScheduleTimelineDraw();
        };
        mark.Tapped += (_, e) => e.Handled = true;
        mark.RightTapped += (_, e) =>
        {
            if (ReadMotion(target) is not { } state) return;
            var menu = new MenuFlyout();
            foreach (var easing in Enum.GetValues<KeyframeEasing>())
            {
                var choice = new RadioMenuFlyoutItem { GroupName = "KeyframeEasing", Text = L("Easing" + easing), IsChecked = easing == key.Easing };
                choice.Click += (_, _) => Save(key with { Easing = easing });
                menu.Items.Add(choice);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            AddEditorMenuItem(menu, "DeleteKeyframe", "\uE74D", () => Save(null));
            menu.ShowAt(TimelineScroll, new FlyoutShowOptions { Position = e.GetPosition(TimelineScroll) });
            e.Handled = true;

            void Save(MotionKeyframe? updated)
            {
                if (ReadMotion(target) is not { } current || !current.Keys.Contains(key)) return;
                var keys = current.Keys.Remove(key);
                if (updated != null) keys = MotionKeyframes.Put(keys, updated);
                StoreMotion(target, keys, keys.IsEmpty ? key.Value : null);
                RefreshEdit();
            }
        };
    }

    private void SelectKeyframe(MotionTarget target, TimeSpan absolute)
    {
        PausePlayback();
        if (target.Layer is Guid id && document.Sequence.Elements.FirstOrDefault(item => item.Id == id) is { } element)
            SelectElement(element, showPanel: false, scrollTrack: false, seekToElement: false);
        else
        {
            document.Select(target.Segment);
            selectedElement = null;
            selectedAudio = null;
            transformSegment = target.Segment;
            SelectProjectTab(0);
            RefreshTimelineSelection();
        }
        SeekTo(absolute);
    }
}
