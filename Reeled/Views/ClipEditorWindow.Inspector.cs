using System.Globalization;
using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Windows.System;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private readonly Dictionary<string, bool> inspectorExpansion = new();

    private sealed record InspectorGroup(StackPanel Fields, StackPanel Actions);

    private InspectorGroup InspectorSection(StackPanel parent, string title, string glyph, bool expanded = true, string? key = null)
    {
        key ??= title;
        expanded = inspectorExpansion.GetValueOrDefault(key, expanded);
        var header = new Grid { ColumnSpacing = 2, Padding = new Thickness(3) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new FontIcon { FontSize = 9, Glyph = expanded ? "\uE70D" : "\uE76C" };
        var titleRow = new Grid { ColumnSpacing = 5 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Brush("AccentTextFillColorPrimaryBrush") };
        var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(icon, 1);
        Grid.SetColumn(heading, 2);
        titleRow.Children.Add(chevron);
        titleRow.Children.Add(icon);
        titleRow.Children.Add(heading);
        var toggle = new Button { Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = titleRow, Padding = new Thickness(5, 3, 5, 3),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, loc[expanded ? "FolderMenu_Collapse" : "FolderMenu_Expand"]);
        Grid.SetColumn(actions, 1);
        header.Children.Add(toggle);
        header.Children.Add(actions);
        var fields = new StackPanel { Spacing = 5, Padding = new Thickness(8, 5, 8, 8),
            Visibility = expanded ? Visibility.Visible : Visibility.Collapsed, Opacity = expanded ? 1 : 0 };
        ClipAnimatedBody(fields);
        toggle.Click += (_, _) =>
        {
            expanded = !expanded;
            inspectorExpansion[key] = expanded;
            chevron.Glyph = expanded ? "\uE70D" : "\uE76C";
            AutomationProperties.SetHelpText(toggle, loc[expanded ? "FolderMenu_Collapse" : "FolderMenu_Expand"]);
            Motion.Reveal(fields, expanded);
        };
        parent.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6), Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderThickness = new Thickness(1), BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            Child = new StackPanel { Children = { header, fields } }
        });
        return new(fields, actions);
    }

    private static void ClipAnimatedBody(FrameworkElement body)
    {
        var clip = new RectangleGeometry();
        body.Clip = clip;
        body.SizeChanged += (_, e) => clip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    private StackPanel InspectorHeading(StackPanel fields, string title, bool divider = true)
    {
        if (divider)
            fields.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 3, 0, 2),
                Background = Brush("CardStrokeColorDefaultBrush") });
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        Grid.SetColumn(actions, 1);
        row.Children.Add(label);
        row.Children.Add(actions);
        fields.Children.Add(row);
        return actions;
    }

    private void AddParameter(StackPanel fields, string name, FrameworkElement control, double width = 116, bool subValue = false)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        row.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Margin = subValue ? new Thickness(9, 0, 0, 0) : new Thickness(0) });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(control, name);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        fields.Children.Add(row);
    }

    private sealed class InspectorNumber(TextBox input, double initial, double min, double max, Func<double, double?>? apply)
    {
        private double committed = initial;
        private string formatted = input.Text;
        private bool applying;
        private static string Format(double value) => value.ToString("0.#####", CultureInfo.CurrentCulture);
        public double Value => committed;

        public double ShowDragValue(double value, double increment)
        {
            value = Math.Clamp(value, min, max);
            input.Text = Format(increment > 0 ? Math.Clamp(Math.Round(value / increment) * increment, min, max) : value);
            return value;
        }

        public void Set(double value)
        {
            committed = value;
            Reset();
        }

        public void Reset()
        {
            input.ClearValue(Control.BorderBrushProperty);
            input.Text = formatted = Format(committed);
        }

        public bool TryCommit(out double value)
        {
            value = committed;
            if (input.Text == formatted || applying) return true;
            if (!(double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var entered) ||
                double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out entered)) ||
                !double.IsFinite(entered) || entered < min || entered > max)
                return false;
            double? next;
            applying = true;
            try { next = apply == null ? entered : apply(entered); }
            finally { applying = false; }
            if (next is not double applied) return false;
            value = applied;
            Set(applied);
            return true;
        }
    }

    private InspectorNumber Parameter(StackPanel fields, string key, double value, double min, double max,
        Func<double, double?>? apply = null, bool subValue = false)
    {
        var input = new TextBox { Style = (Style)Root.Resources["EditorNumericTextStyle"],
            TextAlignment = TextAlignment.Right, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, MaxLength = 24 };
        AutomationProperties.SetName(input, L(key));
        var field = new InspectorNumber(input, value, min, max, apply);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var reset = InspectorButton("ResetValue", "\uE72B", field.Reset);
        Describe(reset, $"{L("ResetValue")} · {L(key)}");
        actions.Children.Add(reset);
        var group = new Grid { ColumnSpacing = 3 };
        group.ColumnDefinitions.Add(new ColumnDefinition());
        group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(actions, 1);
        var dragSurface = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        var number = new Grid { Children = { input, dragSurface } };
        group.Children.Add(number);
        group.Children.Add(actions);
        AddParameter(fields, L(key), group, subValue: subValue);
        field.Reset();
        input.Tag = (Action)Commit;
        input.TextChanged += (_, _) => input.ClearValue(Control.BorderBrushProperty);
        bool goingToReset = false;
        input.LosingFocus += (_, e) => goingToReset = ReferenceEquals(e.NewFocusedElement, reset);
        input.LostFocus += (_, _) => { if (!goingToReset) Commit(); };
        reset.LostFocus += (_, _) =>
        {
            if (Root.XamlRoot is { } root && !ReferenceEquals(FocusManager.GetFocusedElement(root), input)) Commit();
        };
        input.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Commit(); input.SelectAll(); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { field.Reset(); e.Handled = true; }
        };
        double step = key is "CanvasWidth" or "CanvasHeight" ? 2 : Math.Min(1, (max - min) / 200);
        BindNumericDrag(input, dragSurface, field, step, key is "CanvasWidth" or "CanvasHeight" ? 2 : 0, Commit);
        return field;

        void Commit()
        {
            if (!field.TryCommit(out _)) input.BorderBrush = Brush("SystemFillColorCriticalBrush");
        }
    }

    private Button InspectorButton(string key, string glyph, Action action, bool enabled = true)
    {
        var button = new Button { Style = (Style)Root.Resources["EditorActionButtonStyle"],
            Width = 25, Height = 26, Content = new FontIcon { Glyph = glyph, FontSize = 13 }, IsEnabled = enabled };
        Describe(button, L(key));
        button.Click += (_, _) => action();
        return button;
    }

    private void InspectorToggle(StackPanel actions, string key, string glyph, bool active, Action<bool> apply,
        string? activeGlyph = null, string? activeKey = null)
    {
        var icon = new FontIcon { Glyph = active ? activeGlyph ?? glyph : glyph, FontSize = 13 };
        var button = new ToggleButton { Content = icon, IsChecked = active, Width = 25, Height = 26,
            MinWidth = 0, MinHeight = 0, Padding = new Thickness(0) };
        Describe(button, L(active ? activeKey ?? key : key));
        button.Click += (_, _) =>
        {
            bool on = button.IsChecked == true;
            apply(on);
            icon.Glyph = on ? activeGlyph ?? glyph : glyph;
            Describe(button, L(on ? activeKey ?? key : key));
        };
        actions.Children.Add(button);
    }

    private void BuildPropertiesPanel()
    {
        if (SelectedElement() is { } item) { BuildElementProperties(item); return; }
        if (document.Selected is not { } segment)
        {
            ProjectContent.Children.Add(Label(L("SelectTimelineItem")));
            return;
        }
        int selection = document.Selection;
        EditSegment? Current() => document.Selection == selection && selectedElement == null ? document.Selected : null;
        ProjectContent.Children.Add(Label(Path.GetFileName(segment.Source.Path), 14));
        var timing = InspectorSection(ProjectContent, L("Timing"), "\uE916", expanded: false, key: "video-timing");
        AddParameter(timing.Fields, L("ElementStart"), Label(FormatTimelineSeconds(document.StartOf(selection))));
        if (selectedAudio.HasValue)
            AddParameter(timing.Fields, L("ElementLength"), Label(FormatTimelineSeconds(segment.Duration)));
        else
        {
            var source = segment.Source.Duration.TotalSeconds;
            var duration = Parameter(timing.Fields, "ElementLength", segment.Duration.TotalSeconds, .001, source / segment.PlaybackRate, value =>
            {
                if (Current() is not { } current) return null;
                var length = TimeSpan.FromSeconds(value) * current.PlaybackRate;
                if (current.In + length > current.Source.Duration) return null;
                if (document.Trim(current.In, current.In + length)) RefreshEdit(refreshInspector: false);
                return Current()?.Duration.TotalSeconds;
            });
            InspectorHeading(timing.Fields, L("SourceRange"));
            Parameter(timing.Fields, "SourceIn", segment.In.TotalSeconds, 0, source, value =>
            {
                if (Current() is not { } current || TimeSpan.FromSeconds(value) >= current.Out) return null;
                if (!document.Trim(TimeSpan.FromSeconds(value), current.Out)) return current.In.TotalSeconds;
                duration.Set(Current()!.Duration.TotalSeconds);
                RefreshEdit(refreshInspector: false);
                return Current()!.In.TotalSeconds;
            });
        }
        if (!selectedAudio.HasValue && !segment.VideoRemoved)
        {
            var speed = InspectorSection(ProjectContent, L("PlaybackSpeed"), "\uE916", expanded: false, key: "video-speed");
            Parameter(speed.Fields, "SpeedPercent", segment.PlaybackRate * 100, 25, 400, value =>
            {
                if (Current() is not { } clip) return null;
                document.SetPlayback(value / 100, clip.InterpolateFrames, clip.PreservePitch);
                RefreshEdit();
                return value;
            });
            var interpolate = new CheckBox { Content = L("FrameInterpolation"), IsChecked = segment.InterpolateFrames };
            var preserve = new CheckBox { Content = L("PreservePitch"), IsChecked = segment.PreservePitch };
            speed.Fields.Children.Add(interpolate);
            speed.Fields.Children.Add(preserve);
            interpolate.Click += (_, _) => UpdateSpeed();
            preserve.Click += (_, _) => UpdateSpeed();
            void UpdateSpeed()
            {
                if (Current() is not { } clip) return;
                document.SetPlayback(clip.PlaybackRate, interpolate.IsChecked == true, preserve.IsChecked == true);
                RefreshEdit(refreshInspector: false);
            }
            var motion = InspectorSection(ProjectContent, L("Transform"), "\uE740");
            BuildTransformFields(motion.Fields, segment.Effects, CurrentEffects, SetEffects, 10, 300);

            VideoAdjustment? CurrentEffects() => Current()?.Effects;
            void SetEffects(VideoAdjustment adjustment)
            {
                if (Current() is not { } current || current.Effects == adjustment) return;
                document.SetEffects(adjustment);
                RefreshEdit(refreshInspector: false);
            }
        }

        for (int index = 0; index < segment.Tracks.Length; index++)
        {
            if (segment.Tracks[index].IsDetached || selectedAudio is int selected && index != selected) continue;
            int track = index;
            var mix = segment.Tracks[index];
            var audio = InspectorSection(ProjectContent, TrackName(segment, mix.StreamIndex), "\uE767",
                selectedAudio.HasValue, $"video-audio-{track}");
            BuildAudioFields(audio, mix, update =>
            {
                if (Current() is not { } current || track >= current.Tracks.Length || current.Tracks[track].IsDetached) return false;
                CommitMix(track, update(current.Tracks[track]));
                BuildTrackHeaders();
                return true;
            });
        }
    }

    private static string FormatTimelineSeconds(TimeSpan time) => time.TotalSeconds.ToString("0.#####", CultureInfo.CurrentCulture);

    private void BuildElementProperties(EditElement item)
    {
        EditElement? Current() => SelectedElement() is { } selected && selected.Id == item.Id ? selected : null;
        bool Update(Func<EditElement, EditElement> change)
        {
            if (Current() is not { } current) return false;
            var next = change(current);
            if (next == current) return true;
            document.PutElement(next);
            RefreshEdit(refreshInspector: false);
            return true;
        }

        var title = Label(ElementTitle(item), 14);
        var titleRow = new Grid { ColumnSpacing = 6 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition());
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.VerticalAlignment = VerticalAlignment.Center;
        var remove = InspectorButton("Remove", "\uE74D", () =>
        {
            document.RemoveElement(item.Id);
            selectedElement = null;
            RefreshEdit();
        });
        Grid.SetColumn(remove, 1);
        titleRow.Children.Add(title);
        titleRow.Children.Add(remove);
        ProjectContent.Children.Add(titleRow);
        var timing = InspectorSection(ProjectContent, L("Timing"), "\uE916", key: "element-timing");
        Parameter(timing.Fields, "ElementStart", item.Start.TotalSeconds, 0, document.Duration.TotalSeconds, value =>
            Update(current => current.WithTimelineTiming(TimeSpan.FromSeconds(value), TimelineEditEdge.Move, document.Duration))
                ? Current()?.Start.TotalSeconds : null);
        Parameter(timing.Fields, "ElementLength", item.Length.TotalSeconds, .001, document.Duration.TotalSeconds, value =>
            Current() is { } active && active.Start < document.Duration &&
            Update(current => current.WithTimelineTiming(current.Start + TimeSpan.FromSeconds(value), TimelineEditEdge.End, document.Duration))
                ? Current()?.Length.TotalSeconds : null);

        if (item.Kind == ElementKind.Audio)
        {
            var audio = InspectorSection(ProjectContent, L("Audio"), "\uE189", key: "added-audio");
            BuildAudioFields(audio, MixOf(item), update => Update(current =>
            {
                var next = update(MixOf(current));
                return current with { Gain = next.Gain, AudioMuted = next.Muted, AudioSolo = next.Solo };
            }));
            return;
        }

        if (item.Kind == ElementKind.Text)
        {
            var text = InspectorSection(ProjectContent, L("Text"), "\uE8D2");
            var style = item.TextStyle ?? CaptionStyle.Default;
            var value = new TextBox { Text = item.Value, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 2000 };
            AutomationProperties.SetName(value, L("Text"));
            text.Fields.Children.Add(value);
            value.Tag = (Action)CommitText;
            value.LostFocus += (_, _) => CommitText();
            AddParameter(text.Fields, L("FontFamily"), FontPicker(style.Family,
                family => Style(current => current with { SystemFamily = family })), 148);
            var color = new Reeled.Controls.ColorChooser
            {
                FlyoutPlacement = FlyoutPlacementMode.Left,
                SelectedValue = $"#{style.Rgb:X6}"
            };
            AutomationProperties.SetName(color, L("CaptionColor"));
            AddParameter(text.Fields, L("CaptionColor"), color, 132);
            color.ColorCommitted += (_, e) => Style(current => current with
            {
                CustomRgb = (uint)(e.Color.R << 16 | e.Color.G << 8 | e.Color.B)
            });
            var styles = InspectorHeading(text.Fields, L("FontStyle"));
            InspectorToggle(styles, "Bold", "\uE8DD", style.Bold, on => Style(current => current with { Bold = on }));
            InspectorToggle(styles, "Italic", "\uE8DB", style.Italic, on => Style(current => current with { Italic = on }));
            InspectorToggle(styles, "Uppercase", "\uE8D2", style.Uppercase, on => Style(current => current with { Uppercase = on }));
            Parameter(text.Fields, "LetterSpacing", style.LetterSpacing / 10d, 0, 75, spacing =>
            {
                Style(current => current with { LetterSpacing = (int)Math.Round(spacing * 10) });
                return spacing;
            });
            Parameter(text.Fields, "LineSpacing", style.LineSpacing, 70, 250, spacing =>
            {
                Style(current => current with { LineSpacing = (int)Math.Round(spacing) });
                return Math.Round(spacing);
            });

            void Style(Func<CaptionStyle, CaptionStyle> change) =>
                Update(current => current with { TextStyle = change(current.TextStyle ?? CaptionStyle.Default) });

            void CommitText()
            {
                if (Update(current => current with { Value = value.Text })) title.Text = ElementTitle(Current()!);
            }
        }

        var motion = InspectorSection(ProjectContent, L("Transform"), "\uE740", key: "layer-transform");
        motion.Actions.Children.Add(InspectorButton("BringToFront", "\uE74A", () => MoveVisualLayer(item.Id, true)));
        motion.Actions.Children.Add(InspectorButton("SendToBack", "\uE74B", () => MoveVisualLayer(item.Id, false)));
        BuildTransformFields(motion.Fields, TransformOf(item), () => Current() is { } selected ? TransformOf(selected) : null,
            adjustment => Update(current => current with { X = adjustment.X, Y = adjustment.Y, Size = adjustment.Scale,
                ScaleX = adjustment.ScaleX, ScaleY = adjustment.ScaleY, Rotation = adjustment.Rotation, AspectLocked = adjustment.AspectLocked }),
            1, 100);
        if (item.Kind == ElementKind.Video)
        {
            var speed = InspectorSection(ProjectContent, L("PlaybackSpeed"), "\uE916", expanded: false, key: "overlay-speed");
            Parameter(speed.Fields, "SpeedPercent", item.PlaybackRate * 100, 25, 400, value =>
            {
                Update(current => current with { PlaybackRate = value / 100, Length = current.Length * (current.PlaybackRate / (value / 100)) });
                RefreshProjectPanel();
                return value;
            });
            var interpolate = new CheckBox { Content = L("FrameInterpolation"), IsChecked = item.InterpolateFrames };
            interpolate.Click += (_, _) => Update(current => current with { InterpolateFrames = interpolate.IsChecked == true });
            speed.Fields.Children.Add(interpolate);
        }
    }

    private void MoveVisualLayer(Guid id, bool front)
    {
        document.MoveVisualLayer(id, front);
        RefreshEdit();
        if (SelectedElement() is { } item && item.Id == id) ScrollElementIntoView(item);
    }

    private static TrackMix MixOf(EditElement item) => new(item.AudioStreamIndex ?? 0, item.Gain, item.AudioMuted, item.AudioSolo);

    private void BuildAudioFields(InspectorGroup audio, TrackMix mix, Func<Func<TrackMix, TrackMix>, bool> update)
    {
        InspectorToggle(audio.Actions, "Mute", "\uE767", mix.Muted, on => update(current => current with { Muted = on }),
            "\uE74F", "Unmute");
        InspectorToggle(audio.Actions, "Solo", "\uE7F6", mix.Solo, on => update(current => current with { Solo = on }));
        Parameter(audio.Fields, "Gain", mix.Gain * 100, 0, 200,
            value => update(current => current with { Gain = value / 100 }) ? value : null);
    }

    private static VideoAdjustment TransformOf(EditElement item) => new(X: item.X, Y: item.Y, Scale: item.Size)
        { ScaleX = item.ScaleX, ScaleY = item.ScaleY, Rotation = item.Rotation, AspectLocked = item.AspectLocked };

    private void BuildTransformFields(StackPanel fields, VideoAdjustment start, Func<VideoAdjustment?> current,
        Action<VideoAdjustment> apply, double min, double max)
    {
        InspectorHeading(fields, L("PositionGroup"), divider: false);
        Parameter(fields, "AxisXPercent", start.X * 100, -100, 100, value => Edit(value, fx => fx with { X = value / 100 }), true);
        Parameter(fields, "AxisYPercent", start.Y * 100, -100, 100, value => Edit(value, fx => fx with { Y = value / 100 }), true);
        var scale = InspectorHeading(fields, L("ScaleGroup"));
        InspectorToggle(scale, "LockAspect", "\uE785", start.AspectLocked,
            on => { if (current() is { } fx) apply(fx with { AspectLocked = on }); }, "\uE72E", "UnlockAspect");
        Parameter(fields, "Scale", start.Scale * 100, min, max, value => Edit(value, fx => fx with { Scale = value / 100 }), true);
        InspectorNumber? x = null;
        InspectorNumber? y = null;
        x = Parameter(fields, "AxisXPercent", start.ScaleX * 100, 10, 300, value => EditAxis(value, horizontal: true), true);
        y = Parameter(fields, "AxisYPercent", start.ScaleY * 100, 10, 300, value => EditAxis(value, horizontal: false), true);
        InspectorHeading(fields, L("Orientation"));
        Parameter(fields, "Rotation", start.Rotation, -180, 180, value => Edit(value, fx => fx with { Rotation = value }));

        double? Edit(double value, Func<VideoAdjustment, VideoAdjustment> update)
        {
            if (current() is not { } fx) return null;
            apply(update(fx));
            return value;
        }

        double? EditAxis(double value, bool horizontal)
        {
            if (current() is not { } fx) return null;
            double axis = horizontal ? fx.ScaleX : fx.ScaleY;
            double other = horizontal ? fx.ScaleY : fx.ScaleX;
            double next = value / 100;
            if (fx.AspectLocked)
            {
                double ratio = other / axis;
                next = Math.Clamp(next, Math.Max(.1, .1 / ratio), Math.Min(3, 3 / ratio));
                other = Math.Clamp(next * ratio, .1, 3);
                (horizontal ? y : x)?.Set(other * 100);
            }
            apply(horizontal ? fx with { ScaleX = next, ScaleY = other } : fx with { ScaleX = other, ScaleY = next });
            return next * 100;
        }
    }

    private void BuildEffectsPanel()
    {
        var item = SelectedElement();
        int selection = document.Selection;
        int? track = selectedAudio;
        bool audio = item?.Kind == ElementKind.Audio || track.HasValue;
        if (Current() is not { } stack)
        {
            ProjectContent.Children.Add(Label(L("SelectTimelineItem")));
            return;
        }
        var add = new DropDownButton { Content = L("AddEffect"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var menu = new MenuFlyout();
        foreach (var effect in Enum.GetValues<ClipEffectKind>().Select(DefaultEffect).Where(effect => effect.IsAudio == audio))
            AddChoice(EffectName(effect.Kind), effect);
        add.Flyout = menu;
        ProjectContent.Children.Add(add);
        if (stack.IsEmpty) ProjectContent.Children.Add(Label(L("NoEffects")));
        for (int index = 0; index < stack.Length; index++)
        {
            int position = index;
            var effect = stack[index];
            var group = InspectorSection(ProjectContent, EffectName(effect.Kind), EffectGlyph(effect.Kind), key: EffectKey(index));
            InspectorToggle(group.Actions, "EffectEnabled", "\uE7E8", effect.Enabled, on => Modify(current => current with { Enabled = on }));
            group.Actions.Children.Add(InspectorButton("Earlier", "\uE74A", () => Reorder(-1), index > 0));
            group.Actions.Children.Add(InspectorButton("Later", "\uE74B", () => Reorder(1), index + 1 < stack.Length));
            group.Actions.Children.Add(InspectorButton("Remove", "\uE74D", () =>
            {
                if (Current() is not { } effects || position >= effects.Length) return;
                for (int i = position; i + 1 < effects.Length; i++)
                    inspectorExpansion[EffectKey(i)] = inspectorExpansion.GetValueOrDefault(EffectKey(i + 1), true);
                inspectorExpansion.Remove(EffectKey(effects.Length - 1));
                Save(effects.RemoveAt(position));
                RefreshEdit();
            }));

            if (effect.Kind == ClipEffectKind.Color)
            {
                var presets = new DropDownButton { Content = L("ColorPresets"), HorizontalAlignment = HorizontalAlignment.Stretch };
                var choices = new MenuFlyout();
                AddPreset("Neutral", 0, 1, 1);
                AddPreset("Vivid", .02, 1.16, 1.35);
                AddPreset("MutedColor", .05, .9, .65);
                AddPreset("Punchy", -.03, 1.35, 1.1);
                presets.Flyout = choices;
                group.Fields.Children.Add(presets);
                Parameter(group.Fields, "Brightness", effect.Amount * 100, -100, 100,
                    value => Modify(current => current with { Amount = value / 100 }) ? value : null);
                Parameter(group.Fields, "Contrast", effect.Contrast * 100, 0, 200,
                    value => Modify(current => current with { Contrast = value / 100 }) ? value : null);
                Parameter(group.Fields, "Saturation", effect.Saturation * 100, 0, 200,
                    value => Modify(current => current with { Saturation = value / 100 }) ? value : null);

                void AddPreset(string name, double brightness, double contrast, double saturation)
                {
                    var option = new MenuFlyoutItem { Text = L(name) };
                    option.Click += (_, _) =>
                    {
                        Modify(current => current with { Amount = brightness, Contrast = contrast, Saturation = saturation });
                        RefreshProjectPanel();
                    };
                    choices.Items.Add(option);
                }
            }
            else if (effect.Kind is not (ClipEffectKind.Mirror or ClipEffectKind.Invert))
            {
                var (label, min, max, scale) = effect.Kind switch
                {
                    ClipEffectKind.Blur => ("BlurRadius", 0d, 30d, 1d),
                    ClipEffectKind.Pixelate => ("BlockSize", 2d, 80d, 1d),
                    ClipEffectKind.RgbSplit => ("ChannelOffset", 0d, 24d, 1d),
                    ClipEffectKind.Pitch => ("Semitones", -12d, 12d, 1d),
                    ClipEffectKind.LowPass => ("CutoffFrequency", 100d, 16000d, 1d),
                    _ => ("EffectAmount", 0d, 100d, 100d)
                };
                Parameter(group.Fields, label, effect.Amount * scale, min, max,
                    value => Modify(current => current with { Amount = value / scale }) ? value : null);
            }

            bool Modify(Func<ClipEffect, ClipEffect> change)
            {
                if (Current() is not { } effects || position >= effects.Length) return false;
                var next = change(effects[position]);
                if (next == effects[position]) return true;
                Save(effects.SetItem(position, next));
                RefreshEdit(refreshInspector: false);
                return true;
            }

            void Reorder(int delta)
            {
                if (Current() is not { } effects || position >= effects.Length) return;
                int target = position + delta;
                if (target < 0 || target >= effects.Length) return;
                var open = inspectorExpansion.GetValueOrDefault(EffectKey(position), true);
                inspectorExpansion[EffectKey(position)] = inspectorExpansion.GetValueOrDefault(EffectKey(target), true);
                inspectorExpansion[EffectKey(target)] = open;
                Save(effects.RemoveAt(position).Insert(target, effects[position]));
                RefreshEdit();
            }
        }

        ImmutableArray<ClipEffect>? Current()
        {
            if (item != null) return SelectedElement() is { } active && active.Id == item.Id ? active.LayerEffects : null;
            if (document.Selection != selection || selectedElement.HasValue || selectedAudio != track || document.Selected is not { } clip)
                return null;
            if (track is int index) return clip.Tracks[index].IsDetached ? null : clip.Tracks[index].AudioEffects;
            return clip.VideoRemoved ? null : clip.VideoEffects;
        }

        void Save(ImmutableArray<ClipEffect> effects)
        {
            if (SelectedElement() is { } active)
                document.PutElement(active with { LayerEffects = effects });
            else if (track is int index && document.Selected is { } clip)
                document.Mix(index, clip.Tracks[index] with { AudioEffects = effects });
            else document.SetVideoEffects(effects);
        }

        void AddChoice(string name, ClipEffect effect)
        {
            var choice = new MenuFlyoutItem { Text = name, Icon = new FontIcon { Glyph = EffectGlyph(effect.Kind) } };
            choice.Click += (_, _) =>
            {
                if (Current() is not { } effects) return;
                inspectorExpansion.Remove(EffectKey(effects.Length));
                Save(effects.Add(effect));
                RefreshEdit();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    ProjectScroll.ChangeView(null, ProjectScroll.ScrollableHeight, null, true));
            };
            menu.Items.Add(choice);
        }
    }

    private static string EffectKey(int index) => $"effect-{index}";

    private string EffectName(ClipEffectKind kind) => L(kind switch
    {
        ClipEffectKind.Color => "ColorCorrection",
        ClipEffectKind.Blur => "GaussianBlur",
        ClipEffectKind.Monochrome => "Monochrome",
        _ => "Effect" + kind
    });

    private static string EffectGlyph(ClipEffectKind kind) => kind switch
    {
        ClipEffectKind.Color => "\uE790",
        ClipEffectKind.Blur => "\uE91B",
        _ => "\uE793"
    };

    private static ClipEffect DefaultEffect(ClipEffectKind kind) =>
        new(kind, kind switch
        {
            ClipEffectKind.Color => 0, ClipEffectKind.Blur => 4, ClipEffectKind.Pixelate => 12,
            ClipEffectKind.RgbSplit => 5, ClipEffectKind.Pitch => 5, ClipEffectKind.LowPass => 1200,
            ClipEffectKind.Echo or ClipEffectKind.Reverb => .6, _ => 1
        });
}
