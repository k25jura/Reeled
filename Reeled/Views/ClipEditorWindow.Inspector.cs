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
    private readonly Dictionary<(object Section, string Parameter), NumberHistory> numericHistory = new();

    private sealed record InspectorGroup(StackPanel Fields, StackPanel Actions);

    private InspectorGroup InspectorSection(StackPanel parent, string title, string glyph, bool expanded = true,
        string? key = null, bool collapsible = true)
    {
        key ??= title;
        expanded = collapsible && inspectorExpansion.GetValueOrDefault(key, expanded);
        var header = new Grid { ColumnSpacing = 6, Padding = new Thickness(6, 4, 6, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new FontIcon { FontSize = 9, Glyph = expanded ? "\uE70D" : "\uE76C" };
        var titleRow = new Grid { ColumnSpacing = 6 };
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
            Padding = new Thickness(4, 3, 4, 3), MinHeight = 30,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, loc[expanded ? "FolderMenu_Collapse" : "FolderMenu_Expand"]);
        Grid.SetColumn(actions, 1);
        if (collapsible)
        {
            toggle.Content = titleRow;
            header.Children.Add(toggle);
        }
        else
        {
            chevron.Opacity = 0;
            titleRow.Margin = new Thickness(4, 0, 0, 0);
            titleRow.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(titleRow);
        }
        header.Children.Add(actions);
        var fields = new StackPanel { Spacing = 8, Padding = new Thickness(10, 2, 10, 10),
            Tag = ReferenceEquals(parent, ProjectContent) ? ItemHistoryScope(key) : ("settings", key),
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
        var row = new Grid { ColumnSpacing = 10, MinHeight = 30 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var valueColumn = new ColumnDefinition { Width = new GridLength(width) };
        row.ColumnDefinitions.Add(valueColumn);
        row.SizeChanged += (_, e) =>
        {
            var next = Math.Min(width, e.NewSize.Width * (control is ComboBox or DropDownButton ? .64 : .53));
            if (Math.Abs(valueColumn.Width.Value - next) > .5) valueColumn.Width = new GridLength(next);
        };
        row.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Margin = subValue ? new Thickness(9, 0, 0, 0) : new Thickness(0) });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(control, name);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        fields.Children.Add(row);
    }

    private object ItemHistoryScope(string section) => selectedElement is Guid id ? (section, id) :
        (section, document.Selection, document.Selected?.Source.Path, selectedAudio);

    private sealed class NumberHistory
    {
        public double? Current;
        public double? Previous;
    }

    private sealed class InspectorNumber(TextBox input, double initial, double min, double max, Func<double, double?>? apply,
        NumberHistory history)
    {
        private double committed = initial;
        private string formatted = input.Text;
        private bool applying;
        private static string Format(double value) => value.ToString("0.#####", CultureInfo.CurrentCulture);
        public double Value => committed;

        public double ShowDragValue(double value, double increment)
        {
            value = Math.Clamp(value, min, max);
            input.Text = Format(DragValue(value, increment));
            return value;
        }

        public double DragValue(double value, double increment) =>
            increment > 0 ? Math.Clamp(Math.Round(value / increment, MidpointRounding.AwayFromZero) * increment, min, max) : value;

        public void Set(double value)
        {
            committed = value;
            RevertDraft();
        }

        public void RevertDraft()
        {
            input.ClearValue(Control.BorderBrushProperty);
            input.Text = formatted = Format(committed);
        }

        public void RestorePrevious()
        {
            if (input.Text != formatted) RevertDraft();
            else if (history.Current == committed && history.Previous is double previous)
            {
                input.Text = Format(previous);
                if (!TryCommit(out _)) RevertDraft();
            }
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
            var saved = (history.Current, history.Previous);
            history.Current = entered;
            history.Previous = committed;
            try
            {
                next = apply == null ? entered : apply(entered);
                if (next == null || next == committed) (history.Current, history.Previous) = saved;
                else history.Current = next;
            }
            catch
            {
                (history.Current, history.Previous) = saved;
                throw;
            }
            finally { applying = false; }
            if (next is not double applied) return false;
            value = applied;
            Set(applied);
            return true;
        }
    }

    private InspectorNumber Parameter(StackPanel fields, string key, double value, double min, double max,
        Func<double, double?>? apply = null, bool subValue = false, Action<double>? preview = null,
        Action<bool>? finishPreview = null, string? historyKey = null, double increment = 0)
    {
        var input = new TextBox { Style = (Style)Root.Resources["EditorNumericTextStyle"],
            TextAlignment = TextAlignment.Right, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, MaxLength = 24 };
        AutomationProperties.SetName(input, L(key));
        var history = new NumberHistory();
        if (fields.Tag is { } scope)
        {
            var entry = (scope, historyKey ?? key);
            if (!numericHistory.TryGetValue(entry, out history!)) numericHistory[entry] = history = new();
        }
        var field = new InspectorNumber(input, value, min, max, apply, history);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var reset = InspectorButton("ResetValue", "\uE7A7", field.RestorePrevious);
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
        field.RevertDraft();
        input.Tag = (Action)Commit;
        input.TextChanged += (_, _) => input.ClearValue(Control.BorderBrushProperty);
        bool goingToReset = false;
        input.LosingFocus += (_, e) => goingToReset = ReferenceEquals(e.NewFocusedElement, reset);
        input.LostFocus += (_, _) => { if (!goingToReset) Commit(); };
        reset.LostFocus += (_, _) =>
        {
            if (Root.XamlRoot is { } root && !ReferenceEquals(FocusManager.GetFocusedElement(root), input)) Commit();
        };
        double step = key is "CanvasWidth" or "CanvasHeight" ? 2 : Math.Min(1, (max - min) / 200);
        double keyStep = key is "CanvasWidth" or "CanvasHeight" ? 2 : increment > 0 ? increment : Math.Max(0.5, step);
        input.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Commit(); input.SelectAll(); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { field.RevertDraft(); e.Handled = true; }
            else if (e.Key is VirtualKey.Up or VirtualKey.Down)
            {
                bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                double delta = (e.Key == VirtualKey.Up ? 1 : -1) * keyStep * (shift ? 10 : 1);
                double next = Math.Clamp(field.Value + delta, min, max);
                if (key is "CanvasWidth" or "CanvasHeight") next = Math.Round(next / 2) * 2;
                field.ShowDragValue(next, key is "CanvasWidth" or "CanvasHeight" ? 2 : increment);
                Commit();
                input.SelectAll();
                e.Handled = true;
            }
        };
        BindNumericDrag(input, dragSurface, field, step, key is "CanvasWidth" or "CanvasHeight" ? 2 : increment, Commit,
            preview, finishPreview);
        return field;

        void Commit()
        {
            if (!field.TryCommit(out _)) input.BorderBrush = Brush("SystemFillColorCriticalBrush");
        }
    }

    private Button InspectorButton(string key, string glyph, Action action, bool enabled = true)
    {
        var button = new Button { Style = (Style)Root.Resources["EditorActionButtonStyle"],
            Width = 28, Height = 28, Content = new FontIcon { Glyph = glyph, FontSize = 13 }, IsEnabled = enabled };
        Describe(button, L(key));
        button.Click += (_, _) => action();
        return button;
    }

    private void InspectorToggle(StackPanel actions, string key, string glyph, bool active, Action<bool> apply,
        string? activeGlyph = null, string? activeKey = null)
    {
        var icon = new FontIcon { Glyph = active ? activeGlyph ?? glyph : glyph, FontSize = 13 };
        var button = new ToggleButton { Content = icon, IsChecked = active, Width = 28, Height = 28,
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

    /// <summary>Shown while nothing is selected. A whole sentence, so it wraps instead of being cut off.</summary>
    private TextBlock SelectItemHint()
    {
        var hint = Label(L("SelectTimelineItem"));
        hint.TextWrapping = TextWrapping.Wrap;
        hint.TextTrimming = TextTrimming.None;
        return hint;
    }

    private void BuildPropertiesPanel()
    {
        if (SelectedElement() is { } item) { BuildElementProperties(item); return; }
        if (document.Selected is not { } segment)
        {
            ProjectContent.Children.Add(SelectItemHint());
            return;
        }
        int selection = document.Selection;
        EditSegment? Current() => document.Selection == selection && selectedElement == null ? document.Selected : null;
        PropertiesHeader(selectedAudio is int selectedTrack ? TrackName(segment, segment.Tracks[selectedTrack].StreamIndex) :
            Path.GetFileName(segment.Source.Path));
        if (!selectedAudio.HasValue && !segment.VideoRemoved)
        {
            var speed = InspectorSection(ProjectContent, L("PlaybackSpeed"), "\uE916", expanded: false, key: "video-speed");
            Parameter(speed.Fields, "SpeedPercent", segment.PlaybackRate * 100, 25, 400, value =>
            {
                if (Current() is not { } clip) return null;
                document.SetPlayback(value / 100, clip.InterpolateFrames, clip.PreservePitch);
                RefreshInspectorEdit();
                return value;
            }, preview: value =>
            {
                if (Current() is { } clip && document.At(document.Position) == selection)
                    PreviewInspectorFrame(document.Sequence with { Segments = document.Sequence.Segments.SetItem(selection,
                        clip with { PlaybackRate = value / 100,
                            Keyframes = MotionKeyframes.Retime(clip.Keyframes, TimeSpan.Zero, clip.PlaybackRate / (value / 100)) }) });
            }, finishPreview: FinishInspectorPreview);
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
            var target = new MotionTarget(null, selection);
            BuildAppearance(() => Current()?.Appearance, appearance =>
            {
                if (Current() is not { } current) return;
                document.PutSegment(selection, current with { Appearance = appearance });
                RefreshInspectorEdit();
            }, preview: appearance =>
            {
                if (Current() is { } clip && document.At(document.Position) == selection)
                    PreviewInspectorFrame(document.Sequence with { Segments = document.Sequence.Segments.SetItem(selection, clip with { Appearance = appearance }) });
            });
            var motion = InspectorSection(ProjectContent, L("Transform"), "\uE7C2");
            BuildKeyframeControls(motion, target);
            BuildTransformFields(motion.Fields, AtPlayhead(segment, selection).Effects, CurrentEffects, SetEffects, 10, 300);
            BuildOpacity(motion, target);

            VideoAdjustment? CurrentEffects() => Current() is { } clip ? AtPlayhead(clip, selection).Effects : null;
            void SetEffects(VideoAdjustment adjustment)
            {
                if (Current() is not { } current) return;
                if (current.Effects.AspectLocked != adjustment.AspectLocked)
                {
                    document.SetEffects(current.Effects with { AspectLocked = adjustment.AspectLocked });
                    RefreshInspectorEdit();
                }
                else SavePose(target, ApplyAdjustment(MotionPose.From(AtPlayhead(current, selection)), adjustment));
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

    private TextBlock PropertiesHeader(string name)
    {
        var title = Label(name);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        Button trim = null!;
        trim = InspectorButton("ApplyTrim", "\uE7A8", () => ShowPreciseTrim(trim));
        Describe(trim, ShortcutTip("ApplyTrim", "Ctrl+T"));
        actions.Children.Add(trim);
        actions.Children.Add(InspectorButton("Remove", "\uE74D", () => RemoveClick(this, new RoutedEventArgs())));
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(4, 2, 4, 2), Children = { title, actions } };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(actions, 1);
        ProjectContent.Children.Add(row);
        return title;
    }

    private void BuildElementProperties(EditElement item)
    {
        EditElement? Current() => SelectedElement() is { } selected && selected.Id == item.Id ? selected : null;
        bool Update(Func<EditElement, EditElement> change)
        {
            if (Current() is not { } current) return false;
            var next = change(current);
            if (next == current) return true;
            document.PutElement(next);
            RefreshInspectorEdit();
            return true;
        }

        var title = PropertiesHeader(ElementTitle(item));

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

        var target = new MotionTarget(item.Id);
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
            var (_, canvasHeight, _) = EffectiveFrame(document.Sequence.Canvas, document.Sequence.PrimarySource);
            double pxCanvas = Math.Max(100, canvasHeight);
            double minPx = Math.Max(8, Math.Round(pxCanvas * 0.01));
            double initialPx = Math.Clamp(Math.Round(AtPlayhead(item).Size * pxCanvas), minPx, pxCanvas);
            Parameter(text.Fields, "FontSizePx", initialPx, minPx, pxCanvas, px =>
            {
                if (Current() is not { } current) return null;
                double clamped = Math.Round(px);
                var fx = TransformOf(AtPlayhead(current)) with { Scale = clamped / pxCanvas };
                SavePose(target, ApplyAdjustment(MotionPose.From(AtPlayhead(current)), fx));
                return clamped;
            }, preview: px =>
            {
                if (Current() is not { } current) return;
                var fx = TransformOf(AtPlayhead(current));
                PreviewInspectorTransform(fx, fx with { Scale = px / pxCanvas });
            }, finishPreview: FinishInspectorPreview, increment: 1);
            var styles = InspectorHeading(text.Fields, L("FontStyle"));
            InspectorToggle(styles, "Bold", "\uE8DD", style.Bold, on => Style(current => current with { Bold = on }));
            InspectorToggle(styles, "Italic", "\uE8DB", style.Italic, on => Style(current => current with { Italic = on }));
            InspectorToggle(styles, "Uppercase", "\uE8D2", style.Uppercase, on => Style(current => current with { Uppercase = on }));
            InspectorToggle(styles, "Underline", "\uE8DC", style.Underline, on => Style(current => current with { Underline = on }));
            InspectorToggle(styles, "Strikeout", "\uEDE0", style.Strikeout, on => Style(current => current with { Strikeout = on }));
            var alignment = EditorDropDown(L("Align" + style.Alignment));
            var choices = new MenuFlyout();
            foreach (var align in Enum.GetValues<CaptionAlignment>())
                AddEditorMenuItem(choices, "Align" + align, align switch
                {
                    CaptionAlignment.Left => "\uE8E4", CaptionAlignment.Right => "\uE8E2", _ => "\uE8E3"
                }, () =>
                {
                    ((TextBlock)alignment.Content).Text = L("Align" + align);
                    Style(current => current with { Alignment = align });
                });
            alignment.Flyout = choices;
            AddParameter(text.Fields, L("TextAlignment"), alignment, width: 140);
            Parameter(text.Fields, "Baseline", style.Baseline, -200, 200, value =>
            {
                Style(current => current with { Baseline = (int)Math.Round(value) });
                return Math.Round(value);
            }, increment: 1);
            Parameter(text.Fields, "LetterSpacing", style.LetterSpacing / 10d, -50, 75, spacing =>
            {
                Style(current => current with { LetterSpacing = (int)Math.Round(spacing * 10) });
                return spacing;
            }, preview: spacing => PreviewStyle(current => current with { LetterSpacing = (int)Math.Round(spacing * 10) }),
                finishPreview: FinishInspectorPreview, increment: .5);
            Parameter(text.Fields, "LineSpacing", style.LineSpacing, 70, 250, spacing =>
            {
                Style(current => current with { LineSpacing = (int)Math.Round(spacing) });
                return Math.Round(spacing);
            }, preview: spacing => PreviewStyle(current => current with { LineSpacing = (int)Math.Round(spacing) }),
                finishPreview: FinishInspectorPreview, increment: 1);

            void Style(Func<CaptionStyle, CaptionStyle> change) =>
                Update(current => current with { TextStyle = change(current.TextStyle ?? CaptionStyle.Default) });

            void PreviewStyle(Func<CaptionStyle, CaptionStyle> change)
            {
                if (Current() is { } current)
                    PreviewInspectorCaption(current with { TextStyle = change(current.TextStyle ?? CaptionStyle.Default) });
            }

            void CommitText()
            {
                if (Update(current => current with { Value = value.Text })) title.Text = ElementTitle(Current()!);
            }
        }

        BuildAppearance(() => Current()?.Appearance, appearance => Update(current => current with { Appearance = appearance }),
            item.Kind == ElementKind.Text ? item.TextStyle ?? CaptionStyle.Default : null,
            preview: appearance =>
            {
                if (Current() is { } current && current.Start <= document.Position && document.Position < current.End)
                    PreviewInspectorFrame(document.Sequence with { Elements = document.Sequence.Elements.Replace(current, current with { Appearance = appearance }) });
            });
        var motion = InspectorSection(ProjectContent, L("Transform"), "\uE7C2", key: "layer-transform");
        motion.Actions.Children.Add(InspectorButton("BringToFront", "\uE74A", () => MoveVisualLayer(item.Id, true)));
        motion.Actions.Children.Add(InspectorButton("SendToBack", "\uE74B", () => MoveVisualLayer(item.Id, false)));
        BuildKeyframeControls(motion, target);
        BuildTransformFields(motion.Fields, TransformOf(AtPlayhead(item)), () =>
            Current() is { } selected ? TransformOf(AtPlayhead(selected)) : null, adjustment =>
            {
                if (Current() is not { } current) return;
                if (current.AspectLocked != adjustment.AspectLocked)
                    Update(value => value with { AspectLocked = adjustment.AspectLocked });
                SavePose(target, ApplyAdjustment(MotionPose.From(AtPlayhead(current)), adjustment));
            }, 1, 100, includeUniformScale: item.Kind != ElementKind.Text);
        BuildOpacity(motion, target);
        if (item.Kind == ElementKind.Video)
        {
            var speed = InspectorSection(ProjectContent, L("PlaybackSpeed"), "\uE916", expanded: false, key: "overlay-speed");
            Parameter(speed.Fields, "SpeedPercent", item.PlaybackRate * 100, 25, 400, value =>
            {
                return Update(current => Retimed(current, value)) ? value : null;
            }, preview: value =>
            {
                if (Current() is { } current && current.Start <= document.Position && document.Position < current.End)
                    PreviewInspectorFrame(document.Sequence with { Elements = document.Sequence.Elements.Replace(current, Retimed(current, value)) });
            }, finishPreview: FinishInspectorPreview);
            var interpolate = new CheckBox { Content = L("FrameInterpolation"), IsChecked = item.InterpolateFrames };
            interpolate.Click += (_, _) => Update(current => current with { InterpolateFrames = interpolate.IsChecked == true });
            speed.Fields.Children.Add(interpolate);

            static EditElement Retimed(EditElement current, double percent) => current with
            {
                PlaybackRate = percent / 100, Length = current.Length * (current.PlaybackRate / (percent / 100)),
                Keyframes = MotionKeyframes.Retime(current.Keyframes, TimeSpan.Zero, current.PlaybackRate / (percent / 100))
            };
        }
    }

    private void MoveVisualLayer(Guid id, bool front)
    {
        document.MoveVisualLayer(id, front);
        RefreshEdit();
        if (SelectedElement() is { } item && item.Id == id) ScrollElementIntoView(item);
    }

    private static TrackMix MixOf(EditElement item) => new(item.AudioStreamIndex ?? 0, item.Gain, item.AudioMuted, item.AudioSolo);

    private void BuildOpacity(InspectorGroup group, MotionTarget target)
    {
        if (ReadMotion(target) is not { } state) return;
        var pose = MotionKeyframes.At(state.Keys, document.Position - state.Start, state.Base);
        Parameter(group.Fields, "Opacity", pose.Opacity * 100, 0, 100, value =>
        {
            if (ReadMotion(target) is not { } current) return null;
            SavePose(target, MotionKeyframes.At(current.Keys, document.Position - current.Start, current.Base) with { Opacity = value / 100 });
            return value;
        }, preview: value => PreviewInspectorOpacity(value / 100), finishPreview: FinishInspectorPreview, increment: 1);
    }

    private void BuildAudioFields(InspectorGroup audio, TrackMix mix, Func<Func<TrackMix, TrackMix>, bool> update)
    {
        InspectorToggle(audio.Actions, "Mute", "\uE767", mix.Muted, on => update(current => current with { Muted = on }),
            "\uE74F", "Unmute");
        InspectorToggle(audio.Actions, "Solo", "\uE7F6", mix.Solo, on => update(current => current with { Solo = on }));
        Parameter(audio.Fields, "Gain", mix.Gain * 100, 0, 200,
            value => update(current => current with { Gain = value / 100 }) ? value : null);
    }

    private static VideoAdjustment TransformOf(EditElement item) => new(X: item.X, Y: item.Y, Scale: item.Size)
        { ScaleX = item.ScaleX, ScaleY = item.ScaleY, Rotation = item.Rotation, AspectLocked = item.AspectLocked,
            FlipX = item.FlipX, FlipY = item.FlipY };

    private void BuildTransformFields(StackPanel fields, VideoAdjustment start, Func<VideoAdjustment?> current,
        Action<VideoAdjustment> apply, double min, double max, bool includeUniformScale = true)
    {
        InspectorHeading(fields, L("PositionGroup"), divider: false);
        TransformNumber("AxisXPercent", start.X * 100, -100, 100, (fx, value) => fx with { X = value / 100 }, true);
        TransformNumber("AxisYPercent", start.Y * 100, -100, 100, (fx, value) => fx with { Y = value / 100 }, true);
        var scale = InspectorHeading(fields, L("ScaleGroup"));
        InspectorToggle(scale, "LockAspect", "\uE785", start.AspectLocked,
            on => { if (current() is { } fx) apply(fx with { AspectLocked = on }); }, "\uE72E", "UnlockAspect");
        if (includeUniformScale)
            TransformNumber("Scale", start.Scale * 100, min, max, (fx, value) => fx with { Scale = value / 100 }, true);
        InspectorNumber? x = null;
        InspectorNumber? y = null;
        x = ScaleAxis("AxisXPercent", "scale-x", start.ScaleX * 100, true);
        y = ScaleAxis("AxisYPercent", "scale-y", start.ScaleY * 100, false);
        InspectorHeading(fields, L("Orientation"));
        TransformNumber("Rotation", start.Rotation, -180, 180, (fx, value) => fx with { Rotation = value });

        void TransformNumber(string key, double initial, double minimum, double maximum,
            Func<VideoAdjustment, double, VideoAdjustment> change, bool subValue = false, StackPanel? owner = null)
        {
            Parameter(owner ?? fields, key, initial, minimum, maximum, value =>
            {
                if (current() is not { } fx) return null;
                apply(change(fx, value));
                return value;
            }, subValue, preview: value =>
            {
                if (current() is { } fx) PreviewInspectorTransform(fx, change(fx, value));
            }, finishPreview: FinishInspectorPreview, increment: owner != null ? .5 : 0);
        }

        InspectorNumber ScaleAxis(string key, string historyKey, double initial, bool horizontal) =>
            Parameter(fields, key, initial, VideoAdjustment.MinimumAxisScale * 100, VideoAdjustment.MaximumAxisScale * 100, value =>
            {
                if (current() is not { } fx) return null;
                var next = AdjustScale(fx, value, horizontal);
                if (fx.AspectLocked) (horizontal ? y : x)?.Set((horizontal ? next.ScaleY : next.ScaleX) * 100);
                apply(next);
                return (horizontal ? next.ScaleX : next.ScaleY) * 100;
            }, true, preview: value =>
            {
                if (current() is not { } fx) return;
                var next = AdjustScale(fx, value, horizontal);
                if (fx.AspectLocked) (horizontal ? y : x)?.ShowDragValue((horizontal ? next.ScaleY : next.ScaleX) * 100, 0);
                PreviewInspectorTransform(fx, next);
            }, finishPreview: changed =>
            {
                if (!changed) (horizontal ? y : x)?.RevertDraft();
                FinishInspectorPreview(changed);
            }, historyKey: historyKey, increment: .5);

        static VideoAdjustment AdjustScale(VideoAdjustment fx, double value, bool horizontal)
        {
            double axis = horizontal ? fx.ScaleX : fx.ScaleY;
            double other = horizontal ? fx.ScaleY : fx.ScaleX;
            double next = value / 100;
            if (fx.AspectLocked)
            {
                double ratio = other / axis;
                double min = VideoAdjustment.MinimumAxisScale, max = VideoAdjustment.MaximumAxisScale;
                next = Math.Clamp(next, Math.Max(min, min / ratio), Math.Min(max, max / ratio));
                other = Math.Clamp(next * ratio, min, max);
            }
            return horizontal ? fx with { ScaleX = next, ScaleY = other } : fx with { ScaleX = other, ScaleY = next };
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
            ProjectContent.Children.Add(SelectItemHint());
            return;
        }
        var add = EditorDropDown(L("AddEffect"));
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var effect in Enum.GetValues<ClipEffectKind>().Select(DefaultEffect).Where(effect => effect.IsAudio == audio))
            AddChoice(EffectName(effect.Kind), effect);
        add.Flyout = menu;
        ProjectContent.Children.Add(add);
        if (stack.IsEmpty) ProjectContent.Children.Add(Label(L("NoEffects")));
        for (int index = 0; index < stack.Length; index++)
        {
            int position = index;
            var effect = stack[index];
            var group = InspectorSection(ProjectContent, EffectName(effect.Kind), EffectGlyph(effect.Kind), key: EffectKey(index),
                collapsible: effect.Kind is not (ClipEffectKind.Mirror or ClipEffectKind.Invert));
            InspectorToggle(group.Actions, "EffectEnabled", "\uE7E8", effect.Enabled, on => Modify(current => current with { Enabled = on }));
            if (index > 0) group.Actions.Children.Add(InspectorButton("Earlier", "\uE70E", () => Reorder(-1)));
            if (index + 1 < stack.Length) group.Actions.Children.Add(InspectorButton("Later", "\uE70D", () => Reorder(1)));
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
                var presets = EditorDropDown(L("ColorPresets"));
                var choices = new MenuFlyout();
                AddPreset("Neutral", 0, 1, 1);
                AddPreset("Vivid", .02, 1.16, 1.35);
                AddPreset("MutedColor", .05, .9, .65);
                AddPreset("Punchy", -.03, 1.35, 1.1);
                presets.Flyout = choices;
                group.Fields.Children.Add(presets);
                EffectParameter("Brightness", effect.Amount * 100, -100, 100, (current, value) => current with { Amount = value / 100 });
                EffectParameter("Contrast", effect.Contrast * 100, 0, 200, (current, value) => current with { Contrast = value / 100 });
                EffectParameter("Saturation", effect.Saturation * 100, 0, 200, (current, value) => current with { Saturation = value / 100 });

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
                    ClipEffectKind.Fisheye => ("FisheyeDirection", -100d, 100d, 100d),
                    ClipEffectKind.Pitch => ("Semitones", -12d, 12d, 1d),
                    ClipEffectKind.LowPass => ("CutoffFrequency", 100d, 16000d, 1d),
                    _ => ("EffectAmount", 0d, 100d, 100d)
                };
                EffectParameter(label, effect.Amount * scale, min, max, (current, value) => current with { Amount = value / scale });
                if (effect.Kind is ClipEffectKind.Blur or ClipEffectKind.Fisheye)
                {
                    var expand = new CheckBox { Content = L("ExpandEffectBounds"), IsChecked = effect.ExpandBounds };
                    expand.Click += (_, _) => Modify(current => current with { ExpandBounds = expand.IsChecked == true });
                    group.Fields.Children.Add(expand);
                }
            }

            void EffectParameter(string label, double initial, double min, double max, Func<ClipEffect, double, ClipEffect> change)
            {
                Parameter(group.Fields, label, initial, min, max,
                    value => Modify(current => change(current, value)) ? value : null,
                    preview: audio ? null : value =>
                    {
                        if (Current() is not { } effects || position >= effects.Length || !effects[position].Enabled) return;
                        var draft = effects.SetItem(position, change(effects[position], value));
                        var sequence = document.Sequence;
                        if (SelectedElement() is { } active && active.Start <= document.Position && document.Position < active.End)
                            PreviewInspectorFrame(sequence with { Elements = sequence.Elements.Replace(active, active with { LayerEffects = draft }) });
                        else if (item == null && document.Selected is { } clip && document.At(document.Position) == selection)
                            PreviewInspectorFrame(sequence with { Segments = sequence.Segments.SetItem(selection, clip with { VideoEffects = draft }) });
                    }, finishPreview: audio ? null : FinishInspectorPreview,
                    increment: effect.Kind is ClipEffectKind.Pixelate or ClipEffectKind.RgbSplit or ClipEffectKind.LowPass
                        ? 1 : effect.Kind is ClipEffectKind.Pitch or ClipEffectKind.Blur ? .5 : 0);
            }

            bool Modify(Func<ClipEffect, ClipEffect> change)
            {
                if (Current() is not { } effects || position >= effects.Length) return false;
                var next = change(effects[position]);
                if (next == effects[position]) return true;
                Save(effects.SetItem(position, next));
                RefreshInspectorEdit();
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
            var choice = new MenuFlyoutItem { Text = name };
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
        ClipEffectKind.Monochrome => "\uE7A1",
        ClipEffectKind.Blur => "\uE91B",
        ClipEffectKind.Mirror => "\uE8AB",
        ClipEffectKind.Invert => "\uE895",
        ClipEffectKind.Sepia => "\uE706",
        ClipEffectKind.Sharpen => "\uE734",
        ClipEffectKind.Vignette => "\uE7B3",
        ClipEffectKind.Pixelate => "\uE80A",
        ClipEffectKind.RgbSplit => "\uE81E",
        ClipEffectKind.Fisheye => "\uE722",
        ClipEffectKind.Echo => "\uE767",
        ClipEffectKind.Reverb => "\uE7F6",
        ClipEffectKind.Pitch => "\uE8D6",
        ClipEffectKind.LowPass => "\uE9E9",
        _ => "\uE793"
    };

    private static ClipEffect DefaultEffect(ClipEffectKind kind) =>
        new(kind, kind switch
        {
            ClipEffectKind.Color => 0, ClipEffectKind.Blur => 4, ClipEffectKind.Pixelate => 12,
            ClipEffectKind.RgbSplit => 5, ClipEffectKind.Pitch => 5, ClipEffectKind.LowPass => 1200,
            ClipEffectKind.Fisheye or ClipEffectKind.Vignette or ClipEffectKind.Sepia or ClipEffectKind.Sharpen => .5,
            ClipEffectKind.Echo or ClipEffectKind.Reverb => .6, _ => 1
        });

    private static DropDownButton EditorDropDown(string text) => new()
    {
        Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
        MinWidth = 0, MinHeight = 32, Padding = new Thickness(9, 3, 8, 3), CornerRadius = new CornerRadius(6),
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Center
    };
}
