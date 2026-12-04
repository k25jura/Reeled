using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Models.Editing;
using Windows.Foundation;
using Windows.UI;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private double scale = 1, fitScale = 1, lastRenderedOffset, lastViewportWidth;
    private bool hasTimelineScale;
    private bool fitTimeline = true;
    private double? pendingTimelineOffset;
    private readonly DispatcherTimer timelineDrawTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private CancellationTokenSource? drawing;
    private readonly record struct ThumbnailKey(string Path, int Stream, long Time);
    private sealed record TimelineWaveform(float[] Peaks, TimeSpan Duration);
    private readonly Dictionary<ThumbnailKey, BitmapImage> thumbnails = new();
    private readonly Dictionary<ThumbnailKey, Task<BitmapImage>> loadingThumbnails = new();
    private readonly Dictionary<string, BitmapImage> overlayThumbnails = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, int? Stream), TimelineWaveform> waveforms = new();
    private readonly Dictionary<(string Path, int? Stream), Task<TimelineWaveform>> loadingWaveforms = new();
    private readonly List<Rectangle> rulerGuides = new();
    private readonly SemaphoreSlim decoding = new(Math.Clamp(Environment.ProcessorCount / 2, 3, 5));
    private readonly SemaphoreSlim thumbnailDecoding = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    private readonly SemaphoreSlim waveformDecoding = new(1);
    private const double TimelineOverscan = 120;
    private const double RulerHeight = 32, MomentsHeight = 18, FilmHeight = 48, AudioHeight = 32;
    private const double RulerBottom = RulerHeight + MomentsHeight;
    private bool snapTimeline = true;
    private EditSequence? snapSequence;
    private double[] snapPoints = [];
    private int[] audioLaneIndices = [];
    private readonly Dictionary<Guid, double> elementLanes = new();
    private EditElement[] foregroundLanes = [], backgroundLanes = [], addedAudioLanes = [];
    private uint? timelineItemPointer;
    private int AudioLaneCount => audioLaneIndices.Length;
    private double FilmTop => RulerBottom + foregroundLanes.Length * AudioHeight;
    private double SourceAudioTop => FilmTop + FilmHeight + backgroundLanes.Length * AudioHeight;
    private double TimelineContentHeight => SourceAudioTop + (AudioLaneCount + addedAudioLanes.Length) * AudioHeight;

    private sealed class TrackAppearance(string glyph, byte red, byte green, byte blue)
    {
        public Brush Stroke { get; } = new SolidColorBrush(Color.FromArgb(255, red, green, blue));
        public Brush Clip { get; } = new SolidColorBrush(Color.FromArgb(52, red, green, blue));
        public Brush Lane { get; } = new SolidColorBrush(Color.FromArgb(20, red, green, blue));
        public FontIcon Icon() => new() { Glyph = glyph, Foreground = Stroke, FontSize = 13, IsHitTestVisible = false };
    }

    private readonly TrackAppearance videoTrack = new("\uE714", 77, 143, 222);
    private readonly TrackAppearance sourceAudioTrack = new("\uE767", 36, 153, 164);
    private readonly TrackAppearance addedAudioTrack = new("\uE189", 70, 163, 104);
    private readonly TrackAppearance imageTrack = new("\uEB9F", 200, 120, 71);
    private readonly TrackAppearance textTrack = new("\uE8D2", 164, 111, 215);

    private TrackAppearance AppearanceFor(EditElement item) => item.Kind switch
    {
        ElementKind.Audio => addedAudioTrack,
        ElementKind.Image => imageTrack,
        ElementKind.Video => videoTrack,
        _ => textTrack
    };

    private Brush Brush(string key) => ThemeBrushes.Get(key, Root);
    private TextBlock Label(string text, double size = 14) => new()
    {
        Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static void Describe(FrameworkElement element, string text)
    {
        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    private Button ActionButton(string name, Action action)
    {
        var button = new Button { Content = name };
        button.Click += (_, _) => action();
        return button;
    }

    private void BuildTrackHeaders()
    {
        TrackHeaders.Children.Clear();
        if (document.Duration <= TimeSpan.Zero) return;
        TrackHeaders.Children.Add(new Border { Height = RulerBottom });
        foreach (var item in foregroundLanes) AddElementLabel(item);
        AddTrackLabel(L("VideoTrack"), FilmHeight, videoTrack);
        foreach (var item in backgroundLanes) AddElementLabel(item);
        var segment = document.Selected;
        foreach (int index in audioLaneIndices)
        {
            if (segment != null && HasAudioTrack(segment, index)) BuildAudioControls(segment, index);
            else if (document.Sequence.Segments.FirstOrDefault(part => HasAudioTrack(part, index)) is { } withTrack)
            {
                AddTrackLabel(TrackName(withTrack, withTrack.Tracks[index].StreamIndex), AudioHeight, sourceAudioTrack);
            }
        }
        foreach (var item in addedAudioLanes) AddElementLabel(item);

        void AddElementLabel(EditElement item)
        {
            var appearance = AppearanceFor(item);
            string trackTitle = L(item.Kind == ElementKind.Audio ? "AddedAudioTrack" : ElementLabel(item.Kind));
            string itemTitle = ElementTitle(item);
            var row = new Grid { Height = AudioHeight, ColumnSpacing = 2, Padding = new Thickness(8, 0, 3, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var caption = TrackCaption(trackTitle, appearance);
            Describe(caption, $"{trackTitle} · {itemTitle}");
            row.Children.Add(caption);

            if (item.Kind == ElementKind.Audio)
            {
                var mute = new ToggleButton
                {
                    Content = new FontIcon { Glyph = "\uE74F", FontSize = 12 },
                    IsChecked = item.AudioMuted,
                    Padding = new Thickness(4)
                };
                var solo = new ToggleButton
                {
                    Content = new FontIcon { Glyph = "\uE7F6", FontSize = 12 },
                    IsChecked = item.AudioSolo,
                    Padding = new Thickness(4)
                };
                Describe(mute, $"{itemTitle} · {L(item.AudioMuted ? "Unmute" : "Mute")}");
                Describe(solo, $"{itemTitle} · {L("Solo")}");
                mute.Click += (_, _) =>
                {
                    if (document.Sequence.Elements.FirstOrDefault(x => x.Id == item.Id) is not { } cur) return;
                    document.PutElement(cur with { AudioMuted = mute.IsChecked == true });
                    RefreshEdit();
                };
                solo.Click += (_, _) =>
                {
                    if (document.Sequence.Elements.FirstOrDefault(x => x.Id == item.Id) is not { } cur) return;
                    document.PutElement(cur with { AudioSolo = solo.IsChecked == true });
                    RefreshEdit();
                };
                Grid.SetColumn(mute, 1);
                Grid.SetColumn(solo, 2);
                row.Children.Add(mute);
                row.Children.Add(solo);
            }
            else
            {
                bool canUp = LayerDrop(item, 0).Delta < 0;
                bool canDown = LayerDrop(item, TimelineContentHeight).Delta > 0;
                var up = new Button
                {
                    Content = new FontIcon { Glyph = "\uE70E", FontSize = 10 },
                    Width = 22, Height = 22, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                    IsEnabled = canUp,
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
                };
                var down = new Button
                {
                    Content = new FontIcon { Glyph = "\uE70D", FontSize = 10 },
                    Width = 22, Height = 22, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                    IsEnabled = canDown,
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
                };
                Describe(up, $"{L("LayerUp")} · {itemTitle}");
                Describe(down, $"{L("LayerDown")} · {itemTitle}");
                up.Click += (_, _) => MoveTimelineLayer(item, -1);
                down.Click += (_, _) => MoveTimelineLayer(item, 1);
                Grid.SetColumn(up, 1);
                Grid.SetColumn(down, 2);
                row.Children.Add(up);
                row.Children.Add(down);
            }

            TrackHeaders.Children.Add(new Border
            {
                Height = AudioHeight,
                Child = row,
                Background = appearance.Lane,
                BorderBrush = Brush("DividerStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1)
            });
        }

        void AddTrackLabel(string text, double height, TrackAppearance appearance)
        {
            var label = TrackCaption(text, appearance);
            label.Margin = new Thickness(8, 0, 6, 0);
            TrackHeaders.Children.Add(new Border { Height = height, Child = label, Background = appearance.Lane,
                BorderBrush = Brush("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 0, 0, 1) });
        }
    }

    private static bool HasAudioTrack(EditSegment segment, int index) => index < segment.Tracks.Length && !segment.Tracks[index].IsDetached;

    private void RefreshTimelineLanes()
    {
        audioLaneIndices = document.Sequence.Segments.SelectMany(segment => Enumerable.Range(0, segment.Tracks.Length)
            .Where(index => HasAudioTrack(segment, index))).Distinct().Order().ToArray();
        elementLanes.Clear();
        var elements = document.Sequence.Elements;
        foregroundLanes = [.. elements.Where(item => item.Kind != ElementKind.Audio && !item.BehindVideo).Reverse()];
        backgroundLanes = [.. elements.Where(item => item.Kind != ElementKind.Audio && item.BehindVideo).Reverse()];
        addedAudioLanes = [.. elements.Where(item => item.Kind == ElementKind.Audio)];
        AddLanes(foregroundLanes, RulerBottom);
        AddLanes(backgroundLanes, FilmTop + FilmHeight);
        AddLanes(addedAudioLanes, SourceAudioTop + AudioLaneCount * AudioHeight);

        void AddLanes(EditElement[] lanes, double top)
        {
            for (int i = 0; i < lanes.Length; i++) elementLanes[lanes[i].Id] = top + i * AudioHeight;
        }
    }

    private Border EffectsMark() => new()
    {
        Width = 23, Height = 17, Background = Brush("SolidBackgroundFillColorBaseBrush"),
        BorderBrush = Brush("ControlStrongStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        Child = new TextBlock { Text = "fx", FontFamily = new FontFamily("Segoe UI"), FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Brush("TextFillColorPrimaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
    };

    private double ElementLaneTop(EditElement item) => elementLanes.TryGetValue(item.Id, out var top) ? top : FilmTop;

    private Grid TrackCaption(string name, TrackAppearance appearance)
    {
        var caption = new Grid { ColumnSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        caption.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        caption.ColumnDefinitions.Add(new ColumnDefinition());
        caption.Children.Add(appearance.Icon());
        var label = Label(name, 11);
        Grid.SetColumn(label, 1);
        caption.Children.Add(label);
        return caption;
    }

    private void AddTrimFields(EditSegment s, StackPanel panel)
    {
        int selection = document.Selection;
        var max = s.Source.Duration.TotalSeconds;
        Parameter(panel, "SourceIn", s.In.TotalSeconds, 0, max, value => Trim(value, isStart: true));
        Parameter(panel, "SourceOut", s.Out.TotalSeconds, 0, max, value => Trim(value, isStart: false));

        double? Trim(double value, bool isStart)
        {
            if (selection != document.Selection || document.Selected is not { } active || active.Source != s.Source) return null;
            var time = TimeSpan.FromSeconds(value);
            var start = isStart ? time : active.In;
            var end = isStart ? active.Out : time;
            if (end <= start) return null;
            if (document.Trim(start, end)) RefreshEdit(refreshInspector: false);
            return (isStart ? start : end).TotalSeconds;
        }
    }

    private void BuildAudioControls(EditSegment segment, int index)
    {
        var mix = segment.Tracks[index];
        string name = TrackName(segment, mix.StreamIndex);
        var row = new Grid { Height = AudioHeight, ColumnSpacing = 3, Padding = new Thickness(8, 0, 3, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = TrackCaption(name, sourceAudioTrack);
        Describe(label, name);
        row.Children.Add(label);
        var mute = new ToggleButton { Content = new FontIcon { Glyph = "\uE74F", FontSize = 12 }, IsChecked = mix.Muted, Padding = new Thickness(4) };
        var solo = new ToggleButton { Content = new FontIcon { Glyph = "\uE7F6", FontSize = 12 }, IsChecked = mix.Solo, Padding = new Thickness(4) };
        Describe(mute, name + " · " + L("Mute"));
        Describe(solo, name + " · " + L("Solo"));
        mute.Click += (_, _) =>
        {
            CommitMix(index, document.Selected!.Tracks[index] with { Muted = mute.IsChecked == true });
            RefreshProjectPanel();
        };
        solo.Click += (_, _) =>
        {
            CommitMix(index, document.Selected!.Tracks[index] with { Solo = solo.IsChecked == true });
            RefreshProjectPanel();
        };
        Grid.SetColumn(mute, 1);
        Grid.SetColumn(solo, 2);
        row.Children.Add(mute);
        row.Children.Add(solo);
        var gain = TrackVolumeButton(index, name);
        Grid.SetColumn(gain, 3);
        row.Children.Add(gain);
        TrackHeaders.Children.Add(new Border
        {
            Height = AudioHeight,
            Child = row,
            Background = sourceAudioTrack.Lane,
            BorderBrush = Brush("DividerStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1)
        });
    }

    private Button TrackVolumeButton(int index, string name)
    {
        var icon = new FontIcon { Glyph = "\uE767", FontSize = 13 };
        var button = new Button { Content = icon, Padding = new Thickness(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        string title = name + " · " + L("Gain");
        Describe(button, title);
        var slider = new Slider { Minimum = 0, Maximum = 200, StepFrequency = 1 };
        AutomationProperties.SetName(slider, title);
        var content = new StackPanel { MinWidth = 224, Spacing = 8 };
        content.Children.Add(Label(name));
        content.Children.Add(slider);
        bool updating = false;
        int editingSegment = -1;
        InspectorNumber? number = null;
        number = Parameter(content, "Gain", 100, 0, 200, value => SetVolume(value) ? value : null);
        var flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.Top };
        button.Flyout = flyout;
        var initialMix = document.Selected?.Tracks[index];
        void ShowValue(double value)
        {
            updating = true;
            slider.Value = value;
            number?.Set(value);
            updating = false;
        }
        flyout.Opening += (_, _) =>
        {
            editingSegment = document.Selection;
            if (document.Selected is { } segment && index < segment.Tracks.Length)
            {
                initialMix = segment.Tracks[index];
                ShowValue(initialMix.Gain * 100);
            }
        };
        flyout.Closed += (_, _) =>
        {
            if (editingSegment == document.Selection && document.Selected is { } current &&
                index < current.Tracks.Length && initialMix != current.Tracks[index]) RefreshProjectPanel();
        };
        bool SetVolume(double value)
        {
            if (updating || !double.IsFinite(value) || editingSegment != document.Selection ||
                document.Selected is not { } current || index >= current.Tracks.Length) return false;
            ShowValue(value);
            CommitMix(index, current.Tracks[index] with { Gain = value / 100 });
            return true;
        }
        // Keep the slider responsive during a drag and commit a single edit on release.
        bool dragging = false;
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => dragging = true), true);
        slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            dragging = false;
            SetVolume(slider.Value);
        }), true);
        slider.ValueChanged += (_, e) =>
        {
            if (dragging) ShowValue(e.NewValue);
            else SetVolume(e.NewValue);
        };
        return button;
    }

    private void CommitMix(int index, TrackMix mix)
    {
        if (document.Selected?.Tracks[index] == mix) return;
        document.Mix(index, mix);
        var tracks = document.Selected!.Tracks;
        bool hasSolo = tracks.Any(track => track.Solo);
        foreach (var visual in Lanes.Children.OfType<Polyline>())
        {
            if (visual.Tag is ValueTuple<int, int> lane && lane.Item1 == document.Selection)
            {
                var track = tracks[lane.Item2];
                visual.Opacity = track.Muted || (hasSolo && !track.Solo) ? .35 : .85;
            }
        }
        // Keep the visual caches and keyboard focus while adjusting a track.
        RefreshControls();
        audioEngine.SetSequence(document.Sequence);
        UpdateTransport();
    }

    private string TrackName(EditSegment s, int streamIndex)
    {
        for (int i = 0; i < s.Source.AudioStreams.Length; i++)
        {
            if (s.Source.AudioStreams[i].StreamIndex != streamIndex) continue;
            string name = s.Source.AudioStreams[i].Name;
            return string.IsNullOrWhiteSpace(name) ? string.Format(L("AudioTrack"), i + 1) : name;
        }
        return string.Format(L("AudioTrack"), streamIndex + 1);
    }

    private IEnumerable<ClipBookmark> Bookmarks(string path) =>
        sources.TryGetValue(path, out var clip) ? clip.Bookmarks : [];

    private void ZoomInClick(object sender, RoutedEventArgs e) => ZoomAtPlayhead(scale + fitScale);
    private void ZoomOutClick(object sender, RoutedEventArgs e) => ZoomAtPlayhead(scale - fitScale);
    private void FitClick(object sender, RoutedEventArgs e)
    {
        SetTimelineScale(TimelineViewportWidth / Math.Max(.001, document.Duration.TotalSeconds));
        fitTimeline = true;
        ScrollTimelineTo(0);
    }
    private void ZoomAtPlayhead(double value)
    {
        SetTimelineScale(value);
        ScrollTimelineTo(document.Position.TotalSeconds * scale - TimelineViewportWidth * .45);
    }

    private void ScrollTimelineTo(double offset)
    {
        pendingTimelineOffset = offset;
        ApplyTimelineScroll();
    }

    private void ApplyTimelineScroll()
    {
        if (pendingTimelineOffset is not double offset || previewFullscreen) return;
        var maximum = Math.Max(0, Lanes.Width - TimelineViewportWidth);
        if (Math.Abs(maximum - TimelineScroll.ScrollableWidth) > 1) return;
        pendingTimelineOffset = null;
        TimelineScroll.ChangeView(Math.Clamp(offset, 0, maximum), null, null, true);
    }

    private void SetTimelineScale(double value)
    {
        fitTimeline = false;
        scale = Math.Clamp(value, fitScale / 8, fitScale * 128);
        UpdateTimelineExtent();
        UpdateTimelinePlayhead();
        ScheduleTimelineDraw();
    }

    private double TimelineViewportWidth => TimelineScroll.ViewportWidth > 0
        ? TimelineScroll.ViewportWidth : Math.Max(1, TimelineScroll.ActualWidth);

    private void UpdateTimelineExtent()
    {
        double width = Math.Max(TimelineViewportWidth, document.Duration.TotalSeconds * scale);
        LaneGrid.Width = Lanes.Width = width;
        LaneGrid.Height = Lanes.Height = Playhead.Height = Math.Max(TimelineContentHeight, TimelineScroll.ViewportHeight);
        TrackHeaders.MinHeight = Lanes.Height + Math.Max(0, TrackHeaderScroll.ActualHeight - TimelineScroll.ViewportHeight);
        foreach (var guide in rulerGuides) guide.Height = Playhead.Height - RulerHeight;
    }

    private void ScheduleTimelineDraw()
    {
        if (!timelineDrawTimer.IsEnabled) timelineDrawTimer.Start();
    }

    private void TimelineSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!ready || previewFullscreen) return;
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > .5) ScheduleTimelineDraw();
        else if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > .5) UpdateTimelineExtent();
    }

    private void LaneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (document.Duration <= TimeSpan.Zero) return;
        Play.Focus(FocusState.Pointer);
        var p = e.GetPosition(Lanes);
        SelectLane(p.X, p.Y);
    }

    private void SelectLane(double x, double y)
    {
        var rawTime = TimelineTime(x, false);
        int index = document.At(rawTime);
        int lane = (int)Math.Floor((y - SourceAudioTop) / AudioHeight);
        bool within = x >= 0 && x < document.Duration.TotalSeconds * scale;
        bool video = within && index >= 0 && !document.Sequence.Segments[index].VideoRemoved && y >= FilmTop && y < FilmTop + FilmHeight;
        int? audio = within && index >= 0 && lane >= 0 && lane < audioLaneIndices.Length &&
            HasAudioTrack(document.Sequence.Segments[index], audioLaneIndices[lane]) ? audioLaneIndices[lane] : null;
        if (video || audio.HasValue)
        {
            if (selectedElement == null && document.Selection == index && selectedAudio == audio &&
                transformSegment == (video ? index : null)) return;
            ClearLivePreview(preservePicture: true);
            selectedElement = null;
            selectedAudio = audio;
            document.Select(index);
            transformSegment = video ? index : null;
            RefreshTimelineSelection();
        }
        else ClearTimelineSelection();
    }

    private void ClearTimelineSelection()
    {
        if (document.Selection < 0 && selectedElement == null) return;
        ClearLivePreview(preservePicture: true);
        document.Select(-1);
        selectedElement = null;
        selectedAudio = null;
        transformSegment = null;
        RefreshTimelineSelection();
    }

    private void RefreshTimelineSelection()
    {
        RefreshControls();
        BuildTrackHeaders();
        RefreshProjectPanel();
        ScheduleTimelineDraw();
        UpdateViewportTransform();
    }

    private static bool AltHeld() => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private double RulerInterval => TickInterval(86 / scale);

    private TimeSpan TimelineTime(double x, bool useSnap)
    {
        double duration = document.Duration.TotalSeconds;
        double raw = Math.Clamp(x / scale, 0, duration);
        if (!useSnap || !snapTimeline) return TimeSpan.FromSeconds(raw);
        if (!ReferenceEquals(snapSequence, document.Sequence))
        {
            snapSequence = document.Sequence;
            double end = 0;
            var cuts = new List<double> { 0 };
            foreach (var clip in snapSequence.Segments) { end += clip.Duration.TotalSeconds; cuts.Add(end); }
            snapPoints = cuts.Concat(snapSequence.Elements.SelectMany(item => new[] { item.Start.TotalSeconds, item.End.TotalSeconds }))
                .Concat(document.Moments(Bookmarks).SelectMany(moment => new[] { moment.Start.TotalSeconds, moment.End.TotalSeconds }))
                .Distinct().Order().ToArray();
        }
        double tick = Math.Round(raw / RulerInterval) * RulerInterval;
        double best = raw;
        double distance = 7 / scale;
        Test(tick);
        int index = Array.BinarySearch(snapPoints, raw);
        if (index < 0) index = ~index;
        if (index > 0) Test(snapPoints[index - 1]);
        if (index < snapPoints.Length) Test(snapPoints[index]);
        return TimeSpan.FromSeconds(best);

        void Test(double time)
        {
            var difference = Math.Abs(time - raw);
            if (time > duration || difference > distance) return;
            distance = difference;
            best = time;
        }
    }

    private async void ToggleTimelineSnap(object sender, RoutedEventArgs e)
    {
        try
        {
            snapTimeline = Snap.IsChecked == true;
            var storage = LayoutStorage;
            storage.CurrentSettings.EditorTimelineSnap = snapTimeline;
            await storage.SaveSettingsAsync(storage.CurrentSettings);
        }
        catch (Exception ex) { Log.Error("Editor ToggleTimelineSnap", ex); }
    }

    private void Place(FrameworkElement item, double x, double y)
    {
        Canvas.SetLeft(item, x); Canvas.SetTop(item, y);
        Lanes.Children.Add(item);
    }

    private void DrawTimeline()
    {
        if (!ready || closed || previewFullscreen || timelineItemPointer.HasValue) return;
        drawing?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        drawing = request;
        Lanes.Children.Clear();
        rulerGuides.Clear();
        var sequence = document.Sequence;
        var viewport = TimelineViewportWidth;
        lastViewportWidth = viewport;
        double duration = document.Duration.TotalSeconds;
        fitScale = viewport / Math.Max(.001, duration);
        if ((!hasTimelineScale || fitTimeline) && duration > 0)
        {
            scale = fitScale;
            hasTimelineScale = fitTimeline = true;
        }
        UpdateTimelineExtent();
        UpdateTimelinePlayhead();
        var width = Lanes.Width;
        ZoomOut.IsEnabled = scale > fitScale / 8 && duration > 0;
        Fit.IsEnabled = duration > 0;
        ZoomIn.IsEnabled = scale < fitScale * 128 && duration > 0;
        if (duration <= 0)
        {
            drawing = null; request.Dispose(); return;
        }
        var maxOffset = Math.Max(0, width - viewport);
        lastRenderedOffset = Math.Clamp(pendingTimelineOffset ?? TimelineScroll.HorizontalOffset, 0, maxOffset);
        if (TimelineScroll.HorizontalOffset > maxOffset + .5)
            ScrollTimelineTo(maxOffset);
        double left = Math.Max(0, lastRenderedOffset - TimelineOverscan);
        double right = Math.Min(duration * scale, lastRenderedOffset + viewport + TimelineOverscan);
        var jobs = new List<Func<Task>>();
        DrawRuler(left, right);
        DrawTrackLane(left, right, FilmTop, FilmHeight, videoTrack);
        for (int lane = 0; lane < AudioLaneCount; lane++)
            DrawTrackLane(left, right, SourceAudioTop + lane * AudioHeight, AudioHeight, sourceAudioTrack);

        foreach (var moment in document.Moments(Bookmarks))
        {
            double x = moment.Start.TotalSeconds * scale;
            double end = moment.End.TotalSeconds * scale;
            if (end + 8 < left || x > right) continue;
            var mark = new Border
            {
                Background = BookmarkBrush(moment.Bookmark), CornerRadius = new CornerRadius(2),
                Width = Math.Max(5, Math.Min(end, right) - Math.Max(x, left)), Height = 9
            };
            ToolTipService.SetToolTip(mark, moment.Bookmark.DisplayLabel + " · " + TimeLabel(moment.Start));
            mark.Tapped += (_, e) => e.Handled = true;
            if (moment.End > moment.Start)
            {
                var menu = new MenuFlyout();
                var useRange = new MenuFlyoutItem { Text = L("UseRange") };
                useRange.Click += (_, _) =>
                {
                    int index = document.At(moment.Start);
                    document.Select(index);
                    selectedAudio = null;
                    var part = document.Sequence.Segments[index];
                    var origin = document.StartOf(index);
                    if (document.Trim(part.SourceAt(moment.Start - origin), part.SourceAt(moment.End - origin))) RefreshEdit();
                };
                menu.Items.Add(useRange);
                mark.ContextFlyout = menu;
                mark.RightTapped += (_, e) => { menu.ShowAt(mark); e.Handled = true; };
            }
            Place(mark, Math.Max(x, left), RulerHeight + 5);
        }

        double segmentStart = 0;
        for (int i = 0; i < sequence.Segments.Length; i++)
        {
            var s = sequence.Segments[i];
            double segmentWidth = s.Duration.TotalSeconds * scale;
            if (segmentStart + segmentWidth >= left && segmentStart < right)
                DrawSegment(i, s, segmentStart, segmentWidth, left, right, jobs, request.Token);
            segmentStart += segmentWidth;
        }
        DrawElementLanes(sequence, left, right, jobs, request.Token);
        _ = RunVisualJobs(jobs, request);
    }

    private void DrawRuler(double left, double right)
    {
        Place(new Border { Width = right - left, Height = RulerHeight, Background = Brush("SolidBackgroundFillColorSecondaryBrush"),
            BorderBrush = Brush("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 0, 0, 1), IsHitTestVisible = false }, left, 0);
        double interval = RulerInterval;
        var divider = Brush("DividerStrokeColorDefaultBrush");
        var tickBrush = Brush("TextFillColorTertiaryBrush");
        double first = Math.Floor(left / (scale * interval)) * interval;
        for (double second = first; second * scale <= right + .01; second += interval)
        {
            double x = second * scale;
            var time = TimeSpan.FromSeconds(second);
            string format = time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss";
            var label = Label(time.ToString(interval < 1 ? format + @"\.ff" : format), 11);
            label.Foreground = Brush("TextFillColorSecondaryBrush");
            label.IsHitTestVisible = false;
            Place(label, x + 4, 2);
            var guide = new Rectangle { Width = 1, Height = Playhead.Height - RulerHeight, Fill = divider, Opacity = .55,
                IsHitTestVisible = false };
            rulerGuides.Add(guide);
            Place(guide, x, RulerHeight);
            for (int i = 0; i < 5; i++)
            {
                double tickX = x + i * interval * scale / 5;
                if (tickX > right) break;
                double height = i == 0 ? 11 : 5;
                Place(new Rectangle { Width = 1, Height = height, Fill = tickBrush, IsHitTestVisible = false }, tickX, RulerHeight - height);
            }
        }
    }

    private void DrawElementLanes(EditSequence sequence, double left, double right, List<Func<Task>> jobs, CancellationToken ct)
    {
        foreach (var item in sequence.Elements)
        {
            var appearance = AppearanceFor(item);
            double y = ElementLaneTop(item);
            DrawTrackLane(left, right, y, AudioHeight, appearance);
            double start = Math.Max(left, item.Start.TotalSeconds * scale);
            double end = Math.Min(right, item.End.TotalSeconds * scale);
            if (end <= start) continue;
            string name = ElementTitle(item);
            bool selected = selectedElement == item.Id;
            var tile = new Border
            {
                Width = end - start, Height = AudioHeight - 2, Background = appearance.Clip,
                BorderBrush = selected ? Brush("AccentFillColorDefaultBrush") : appearance.Stroke,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 4, 0),
                Child = end - start >= 52 ? TrackCaption(name, appearance) : Label(name, 11)
            };
            if (item.Kind is ElementKind.Image or ElementKind.Video && end - start >= 60)
            {
                var picture = new Image { Width = 26, Height = 23, Stretch = Stretch.UniformToFill,
                    VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
                if (item.VisualMedia is { } media)
                {
                    var key = new ThumbnailKey(media.Path, media.VideoStreamIndex, item.SourceOffset.Ticks);
                    if (thumbnails.TryGetValue(key, out var bitmap)) picture.Source = bitmap;
                    else jobs.Add(() => LoadThumbnail(picture, media, item.SourceOffset, ct));
                }
                else if (viewportImages.TryGetValue(item.Value, out var loaded) && loaded.PixelWidth > 0)
                    picture.Source = loaded;
                else
                {
                    if (!overlayThumbnails.TryGetValue(item.Value, out var bitmap))
                    {
                        if (overlayThumbnails.Count >= 96) overlayThumbnails.Remove(overlayThumbnails.Keys.First());
                        overlayThumbnails[item.Value] = bitmap = new BitmapImage { DecodePixelWidth = 64 };
                        _ = LoadViewportImageAsync(item.Value, bitmap, refreshViewport: false);
                    }
                    picture.Source = bitmap;
                }
                var caption = Label(name, 11);
                caption.VerticalAlignment = VerticalAlignment.Center;
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                var row = new Grid { ColumnSpacing = 4, Children = { picture, caption } };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(caption, 1);
                tile.Child = row;
            }
            if (item.Kind == ElementKind.Audio && end - start >= 12)
            {
                var waveform = new Polyline { Stroke = appearance.Stroke, StrokeThickness = 1, IsHitTestVisible = false,
                    Opacity = item.AudioMuted || (sequence.HasSoloedAddedAudio && !item.AudioSolo) ? .15 : .38 };
                double secondsPerPixel = item.PlaybackRate / scale;
                double firstSecond = item.SourceOffset.TotalSeconds + (start - item.Start.TotalSeconds * scale) * secondsPerPixel;
                if (waveforms.TryGetValue((item.Value, item.AudioStreamIndex), out var cached))
                    SetWavePoints(waveform, cached, firstSecond, secondsPerPixel, end - start);
                else
                    jobs.Add(async () =>
                    {
                        var duration = await AudioDurationAsync(item).WaitAsync(ct);
                        if (duration is { Ticks: > 0 })
                            await LoadWave(waveform, item.Value, item.AudioStreamIndex, duration.Value,
                                firstSecond, secondsPerPixel, end - start, ct);
                    });
                var caption = (UIElement)tile.Child;
                tile.Child = null;
                tile.Child = new Grid { Children = { waveform, caption } };
            }
            if (end - start >= 28 && item.LayerEffects.Any(effect => effect.Enabled))
            {
                var caption = (FrameworkElement)tile.Child;
                caption.Margin = new Thickness(0, 0, 26, 0);
                tile.Child = null;
                tile.Child = new Grid { Children = { caption, EffectsMark() } };
            }
            Describe(tile, name);
            BindTimelineItem(tile, () => item, y, selected,
                () => SelectElement(item, scrollTrack: false, seekToElement: false),
                edited => { document.PutElement(edited); FinishTimelineItemEdit(edited, false); }, allowLayerMove: true);
            tile.RightTapped += (_, e) =>
            {
                SelectElement(item, showPanel: false, scrollTrack: false, seekToElement: false);
                ShowTimelineContextMenu(e.GetPosition(TimelineScroll));
                e.Handled = true;
            };
            Place(tile, start, y);
            if (selected) DrawItemTrimGrips(item.Start.TotalSeconds * scale, item.End.TotalSeconds * scale, left, right, y);
            if (item.Kind != ElementKind.Audio) DrawKeyframes(new MotionTarget(item.Id), y, AudioHeight, left, right);
        }
    }

    private void DrawTrackLane(double left, double right, double top, double height, TrackAppearance appearance) =>
        Place(new Border { Width = Math.Max(0, right - left), Height = height, Background = appearance.Lane,
            BorderBrush = Brush("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
            IsHitTestVisible = false }, left, top);

    private void DrawItemTrimGrips(double start, double end, double left, double right, double y)
    {
        double width = Math.Min(4, (end - start) / 3);
        var accent = Brush("AccentFillColorDefaultBrush");
        if (start >= left) AddGrip(start);
        if (end <= right) AddGrip(end - width);

        void AddGrip(double x) => Place(new Border { Width = width, Height = AudioHeight - 6,
            Background = accent, CornerRadius = new CornerRadius(2), IsHitTestVisible = false }, x, y + 2);
    }

    private void BindTimelineItem(Border tile, Func<EditElement> getItem, double y, bool canTrim, Action select, Action<EditElement> commit,
        bool allowLayerMove = false)
    {
        EditElement? original = null;
        EditSequence? sequence = null;
        Point origin = default;
        double gestureScale = 0;
        TimelineEditEdge edge = TimelineEditEdge.Move;
        bool moved = false;
        bool changingLayer = false;

        tile.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(Lanes);
            if (!point.Properties.IsLeftButtonPressed || timelineItemPointer.HasValue || !tile.CapturePointer(e.Pointer)) return;
            original = getItem();
            sequence = document.Sequence;
            origin = point.Position;
            gestureScale = scale;
            moved = changingLayer = false;
            timelineItemPointer = e.Pointer.PointerId;
            double grip = Math.Min(8, original.Length.TotalSeconds * scale / 3);
            edge = !canTrim ? TimelineEditEdge.Move : origin.X <= original.Start.TotalSeconds * scale + grip ? TimelineEditEdge.Start :
                origin.X >= original.End.TotalSeconds * scale - grip ? TimelineEditEdge.End : TimelineEditEdge.Move;
            if (edge == TimelineEditEdge.End && original.Kind == ElementKind.Audio) _ = AudioDurationAsync(original);
            e.Handled = true;
        };
        tile.PointerMoved += (_, e) =>
        {
            if (timelineItemPointer != e.Pointer.PointerId || original == null) return;
            var point = e.GetCurrentPoint(Lanes).Position;
            double dx = point.X - origin.X, dy = point.Y - origin.Y;
            TrackMovement(dx, dy);
            if (moved)
            {
                if (changingLayer)
                {
                    var (_, targetTop) = LayerDrop(original, y + AudioHeight / 2 + dy);
                    ShowDragPreview(original.Start.TotalSeconds * gestureScale, original.Length.TotalSeconds * gestureScale, targetTop, AudioHeight - 2);
                }
                else
                {
                    var proposed = WithKnownAudioDuration(original).WithTimelineTiming(EditTarget(original, dx, !AltHeld()), edge, document.Duration);
                    ShowDragPreview(proposed.Start.TotalSeconds * gestureScale, proposed.Length.TotalSeconds * gestureScale, y, AudioHeight - 2);
                }
            }
            e.Handled = true;
        };
        tile.PointerReleased += async (_, e) =>
        {
            try
            {
                if (timelineItemPointer != e.Pointer.PointerId || original is not { } item) return;
                var point = e.GetCurrentPoint(Lanes).Position;
                double dx = point.X - origin.X, dy = point.Y - origin.Y;
                TrackMovement(dx, dy);
                bool dragged = moved;
                int layerDelta = changingLayer ? LayerDrop(item, y + AudioHeight / 2 + dy).Delta : 0;
                var expected = sequence;
                var target = EditTarget(item, dx, !AltHeld());
                var changedEdge = edge;
                var audioDuration = dragged && changedEdge == TimelineEditEdge.End && item.Kind == ElementKind.Audio
                    ? AudioDurationAsync(item) : null;
                Stop();
                tile.ReleasePointerCapture(e.Pointer);
                e.Handled = true;
                Play.Focus(FocusState.Pointer);
                if (!dragged) { select(); return; }
                if (changingLayer)
                {
                    if (ReferenceEquals(expected, document.Sequence)) MoveTimelineLayer(item, layerDelta);
                    return;
                }
                // A legacy project may need to probe the original audio before an end trim can extend it.
                if (audioDuration != null) await audioDuration;
                if (closed || timelineItemPointer.HasValue || !ReferenceEquals(expected, document.Sequence)) return;
                var proposed = WithKnownAudioDuration(item).WithTimelineTiming(target, changedEdge, document.Duration);
                if (proposed.Start != item.Start || proposed.Length != item.Length || proposed.SourceOffset != item.SourceOffset)
                    commit(proposed);
            }
            catch (Exception ex) { Log.Error("Editor timeline item release", ex); }
        };
        tile.PointerCaptureLost += (_, e) => { if (timelineItemPointer == e.Pointer.PointerId && original != null) Stop(); };
        tile.PointerCanceled += (_, e) =>
        {
            if (timelineItemPointer != e.Pointer.PointerId || original == null) return;
            Stop();
            tile.ReleasePointerCapture(e.Pointer);
        };
        tile.Tapped += (_, e) => e.Handled = true;

        void TrackMovement(double dx, double dy)
        {
            if (moved) return;
            if (allowLayerMove && edge == TimelineEditEdge.Move && Math.Abs(dy) >= 7 && Math.Abs(dy) > Math.Abs(dx))
                moved = changingLayer = true;
            else if (Math.Abs(dx) >= 4 && (!allowLayerMove || edge != TimelineEditEdge.Move || Math.Abs(dx) >= Math.Abs(dy)))
                moved = true;
        }

        TimeSpan EditTarget(EditElement item, double dx, bool snap)
        {
            var anchor = edge == TimelineEditEdge.End ? item.End : item.Start;
            var target = anchor + TimeSpan.FromSeconds(dx / gestureScale);
            return snap ? TimelineTime(target.TotalSeconds * gestureScale, true) : target;
        }

        EditElement WithKnownAudioDuration(EditElement item)
        {
            if (item.Kind == ElementKind.Audio && item.AudioSourceDuration == null &&
                audioDurations.TryGetValue(item.Value, out var duration) && duration.IsCompletedSuccessfully)
                item = item with { AudioSourceDuration = duration.Result };
            return item;
        }

        void Stop()
        {
            timelineItemPointer = null;
            original = null;
            DragPreview.Visibility = Visibility.Collapsed;
            if (!closed) ScheduleTimelineDraw();
        }
    }

    private (int Delta, double Top) LayerDrop(EditElement item, double y)
    {
        if (item.Kind == ElementKind.Audio)
        {
            var top = SourceAudioTop + AudioLaneCount * AudioHeight;
            int current = Array.FindIndex(addedAudioLanes, layer => layer.Id == item.Id);
            int target = Math.Clamp((int)Math.Floor((y - top) / AudioHeight), 0, addedAudioLanes.Length - 1);
            return (target - current, top + target * AudioHeight);
        }

        int front = Array.FindIndex(foregroundLanes, layer => layer.Id == item.Id);
        int currentSlot = front >= 0 ? front : foregroundLanes.Length + 1 + Array.FindIndex(backgroundLanes, layer => layer.Id == item.Id);
        int targetSlot = y < FilmTop ? Math.Max(0, (int)Math.Floor((y - RulerBottom) / AudioHeight)) :
            y < FilmTop + FilmHeight ? foregroundLanes.Length :
            Math.Min(foregroundLanes.Length + backgroundLanes.Length,
                foregroundLanes.Length + 1 + (int)Math.Floor((y - FilmTop - FilmHeight) / AudioHeight));
        double targetTop = targetSlot <= foregroundLanes.Length ? RulerBottom + targetSlot * AudioHeight :
            FilmTop + FilmHeight + (targetSlot - foregroundLanes.Length - 1) * AudioHeight;
        return (targetSlot - currentSlot, targetTop);
    }

    private void MoveTimelineLayer(EditElement item, int delta)
    {
        if (!document.MoveElementLayer(item.Id, delta)) return;
        selectedElement = item.Id;
        selectedAudio = null;
        transformSegment = null;
        document.Select(-1);
        if (item.Kind == ElementKind.Audio) RefreshView();
        else RefreshEdit();
        ScrollElementIntoView(item);
    }

    private void FinishTimelineItemEdit(EditElement item, bool detached)
    {
        selectedElement = item.Id;
        selectedAudio = null;
        transformSegment = null;
        document.Select(-1);
        RefreshEdit();
        if (detached) ScrollElementIntoView(item);
    }

    private Brush BookmarkBrush(ClipBookmark bookmark)
    {
        var hex = bookmark.ColorHex?.TrimStart('#');
        if (hex?.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
            return new SolidColorBrush(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        return Brush("AccentFillColorDefaultBrush");
    }

    private static double TickInterval(double seconds)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(seconds)));
        foreach (int step in new[] { 1, 2, 5 }) if (step * power >= seconds) return step * power;
        return power * 10;
    }

    private void DrawSegment(int index, EditSegment segment, double x, double width, double left, double right,
        List<Func<Task>> jobs, CancellationToken ct)
    {
        double visibleLeft = Math.Max(left, x), visibleRight = Math.Min(right, x + width);
        double visibleWidth = Math.Max(1, visibleRight - visibleLeft);
        bool selected = selectedElement == null && index == document.Selection;
        bool selectedVideo = selected && (selectedAudio is null || linkedSelection);
        var borderBrush = selectedVideo ? Brush("AccentFillColorDefaultBrush") : videoTrack.Stroke;
        if (!segment.VideoRemoved)
        {
            var film = new Border
            {
                Width = visibleWidth, Height = FilmHeight - 2, BorderBrush = borderBrush,
                BorderThickness = new Thickness(selectedVideo ? 2 : 1), Background = videoTrack.Clip,
                CornerRadius = new CornerRadius(3), IsHitTestVisible = false
            };
            Place(film, visibleLeft, FilmTop);
            const double tile = 86;
            double sampleInterval = Math.Pow(2, Math.Clamp(Math.Floor(Math.Log2(tile / scale)), -2, 12));
            for (double local = Math.Floor((visibleLeft - x) / tile) * tile; local < visibleRight - x; local += tile)
            {
                double start = Math.Max(visibleLeft, x + local);
                double end = Math.Min(visibleRight, x + local + tile);
                if (end - start < 4) continue;
                var image = new Image { Width = end - start - 2, Height = FilmHeight - 8, Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
                Place(image, start + 1, FilmTop + 3);
                double localTime = Math.Clamp((local + tile * .5) / scale, 0, segment.Duration.TotalSeconds * .999);
                double sourceTime = segment.In.TotalSeconds + localTime * segment.PlaybackRate;
                var t = SampleAt(sampleInterval);
                var key = new ThumbnailKey(segment.Source.Path, segment.Source.VideoStreamIndex, t.Ticks);
                if (thumbnails.TryGetValue(key, out var cached)) image.Source = cached;
                else
                {
                    // Reuse an already decoded sample from a nearby zoom level until this tile loads.
                    if (thumbnails.TryGetValue(key with { Time = SampleAt(sampleInterval / 2).Ticks }, out var nearby) ||
                        thumbnails.TryGetValue(key with { Time = SampleAt(sampleInterval * 2).Ticks }, out nearby))
                        image.Source = nearby;
                    jobs.Add(() => LoadThumbnail(image, segment.Source, t, ct));
                }

                TimeSpan SampleAt(double interval) => TimeSpan.FromSeconds(Math.Max(segment.In.TotalSeconds,
                    Math.Floor(sourceTime / interval) * interval));
            }

            if (visibleWidth > 52)
            {
                var title = new Border
                {
                    Background = Brush("LayerFillColorDefaultBrush"), Padding = new Thickness(4,0,4,0),
                    MaxWidth = visibleWidth - 12, Child = TrackCaption(System.IO.Path.GetFileName(segment.Source.Path), videoTrack),
                    IsHitTestVisible = false
                };
                Place(title, visibleLeft + 6, FilmTop + FilmHeight - 20);
            }
            var dragSurface = new Border { Width = visibleWidth, Height = FilmHeight - 2,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), CanDrag = true };
            dragSurface.DragStarting += (_, e) =>
            {
                draggedSegment = index;
                e.Data.SetText("Reeled segment");
                e.AllowedOperations = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            };
            dragSurface.DropCompleted += (_, _) =>
            {
                draggedSegment = -1;
                DragPreview.Visibility = Visibility.Collapsed;
            };
            Place(dragSurface, visibleLeft, FilmTop);
            if (segment.VideoEffects.Any(effect => effect.Enabled) && visibleWidth >= 28)
                Place(EffectsMark(), visibleLeft + visibleWidth - 26, FilmTop + 4);
            if (selected && (selectedAudio is null || linkedSelection) && width >= 24)
            {
                if (x >= left) TrimHandle(segment, true, x);
                if (x + width <= right) TrimHandle(segment, false, x + width - 8);
            }
            DrawKeyframes(new MotionTarget(null, index), FilmTop, FilmHeight, left, right);
        }

        for (int lane = 0; lane < audioLaneIndices.Length; lane++)
        {
            int i = audioLaneIndices[lane];
            if (!HasAudioTrack(segment, i)) continue;
            var mix = segment.Tracks[i];
            double y = SourceAudioTop + lane * AudioHeight;
            var waveform = new Polyline
            {
                Tag = (index, i),
                IsHitTestVisible = false, Stroke = sourceAudioTrack.Stroke, StrokeThickness = 1,
                Opacity = mix.Muted || (segment.Tracks.Any(t => t.Solo) && !mix.Solo) ? .35 : .85
            };
            var audioBorder = selected && (selectedAudio == i || linkedSelection)
                ? Brush("AccentFillColorDefaultBrush") : sourceAudioTrack.Stroke;
            Place(new Border { Width = visibleWidth, Height = AudioHeight - 1, BorderBrush = audioBorder,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Background = sourceAudioTrack.Clip,
                IsHitTestVisible = false }, visibleLeft, y);
            Place(waveform, visibleLeft, y);
            if (mix.AudioEffects.Any(effect => effect.Enabled) && visibleWidth >= 28)
                Place(EffectsMark(), visibleLeft + visibleWidth - 26, y + 5);
            double sourceStart = segment.In.TotalSeconds + (visibleLeft - x) / scale * segment.PlaybackRate;
            double secondsPerPixel = segment.PlaybackRate / scale;
            if (waveforms.TryGetValue((segment.Source.Path, mix.StreamIndex), out var cached))
                SetWavePoints(waveform, cached, sourceStart, secondsPerPixel, visibleWidth);
            else
                jobs.Add(() => LoadWave(waveform, segment.Source.Path, mix.StreamIndex, segment.Source.Duration,
                    sourceStart, secondsPerPixel, visibleWidth, ct));
            if (visibleWidth > 72)
            {
                var name = TrackCaption(TrackName(segment, mix.StreamIndex), sourceAudioTrack);
                Place(new Border { Child = name, Padding = new Thickness(3, 0, 3, 0), Background = Brush("LayerFillColorDefaultBrush"),
                    MaxWidth = visibleWidth - 6, IsHitTestVisible = false }, visibleLeft + 3, y + 1);
            }
            if (!linkedSelection)
            {
                bool selectedTrack = selected && selectedAudio == i;
                var audioSurface = new Border { Width = visibleWidth, Height = AudioHeight - 1,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                BindTimelineItem(audioSurface, () => document.EmbeddedAudio(index, i), y, selectedTrack,
                    () => SelectLane(visibleLeft + visibleWidth / 2, y + AudioHeight / 2), edited =>
                    {
                        if (document.DetachAudio(index, i, edited)) FinishTimelineItemEdit(edited, true);
                    });
                Place(audioSurface, visibleLeft, y);
                if (selectedTrack) DrawItemTrimGrips(x, x + width, left, right, y);
            }
        }
    }

    private void TrimHandle(EditSegment s, bool start, double x)
    {
        double delta = 0;
        double originalScale = scale;
        var handle = new Thumb { Width = 8, Height = FilmHeight - 6, Background = Brush("AccentFillColorDefaultBrush"), IsTabStop = false };
        Describe(handle, start ? L("SourceIn") : L("SourceOut"));
        (TimeSpan In, TimeSpan Out) proposed = (s.In, s.Out);
        double originalX = document.StartOf(document.Selection).TotalSeconds * originalScale;
        handle.DragDelta += (_, e) =>
        {
            delta += e.HorizontalChange;
            var frame = Math.Min(s.SourceDuration.TotalSeconds, 1 / Math.Max(1, s.Source.FrameRate));
            var seconds = delta / originalScale * s.PlaybackRate;
            var input = start ? TimeSpan.FromSeconds(Math.Clamp(s.In.TotalSeconds + seconds, 0, Math.Max(0, s.Out.TotalSeconds - frame))) : s.In;
            var output = start ? s.Out : TimeSpan.FromSeconds(Math.Clamp(s.Out.TotalSeconds + seconds, Math.Min(s.Source.Duration.TotalSeconds, s.In.TotalSeconds + frame), s.Source.Duration.TotalSeconds));
            proposed = (input, output);
            ShowDragPreview(start ? Math.Max(0, originalX + (input - s.In).TotalSeconds * originalScale / s.PlaybackRate) : originalX,
                (output - input).TotalSeconds * originalScale / s.PlaybackRate, AudioLaneCount);
            Status.Text = TimeLabel(input) + " – " + TimeLabel(output);
        };
        handle.DragCompleted += (_, e) =>
        {
            DragPreview.Visibility = Visibility.Collapsed;
            if (!e.Canceled && document.Trim(proposed.In, proposed.Out)) RefreshEdit();
            else Status.Text = "";
        };
        Place(handle, x, FilmTop + 2);
    }

    private void ShowReorderPreview(double x)
    {
        var part = document.Sequence.Segments[draggedSegment];
        var target = document.At(TimeSpan.FromSeconds(Math.Clamp(x / scale, 0, document.Sequence.Duration.TotalSeconds)));
        double start = document.StartOf(target).TotalSeconds;
        if (target > draggedSegment) start += document.Sequence.Segments[target].Duration.TotalSeconds - part.Duration.TotalSeconds;
        ShowDragPreview(start * scale, part.Duration.TotalSeconds * scale, AudioLaneCount);
    }

    private void ShowDragPreview(double x, double width, int tracks)
        => ShowDragPreview(x, width, FilmTop, FilmHeight + (backgroundLanes.Length == 0 ? tracks * AudioHeight : 0));

    private void ShowDragPreview(double x, double width, double y, double height)
    {
        Canvas.SetLeft(DragPreview, x);
        Canvas.SetTop(DragPreview, y);
        DragPreview.Width = Math.Max(2, width);
        DragPreview.Height = height;
        DragPreview.Visibility = Visibility.Visible;
    }

    private async Task RunVisualJobs(List<Func<Task>> jobs, CancellationTokenSource request)
    {
        try
        {
            if (jobs.Count == 0) return;
            // Present the ruler and hit targets before launching work for the current viewport.
            await Task.Delay(50, request.Token);
            await Task.WhenAll(jobs.Select(async job =>
            {
                await decoding.WaitAsync(request.Token);
                try { await job(); }
                finally { decoding.Release(); }
            }));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!closed && !request.IsCancellationRequested) Status.Text = L("TimelineFailed") + " " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(drawing, request)) drawing = null;
            request.Dispose();
        }
    }

    private async Task LoadThumbnail(Image image, SourceMedia source, TimeSpan time, CancellationToken ct)
    {
        var key = new ThumbnailKey(source.Path, source.VideoStreamIndex, time.Ticks);
        if (!thumbnails.TryGetValue(key, out var bitmap))
        {
            if (!loadingThumbnails.TryGetValue(key, out var fetch))
                loadingThumbnails[key] = fetch = DecodeThumbnail(source, time, key, lifetime.Token);
            bitmap = await fetch.WaitAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        image.Source = bitmap;
    }

    private async Task<BitmapImage> DecodeThumbnail(SourceMedia source, TimeSpan time, ThumbnailKey key, CancellationToken ct)
    {
        try
        {
            await thumbnailDecoding.WaitAsync(ct);
            try
            {
                var bytes = await Task.Run(() => renderer.ThumbnailAsync(source, time, ct), ct);
                ct.ThrowIfCancellationRequested();
                var bitmap = await DecodeAsync(bytes);
                ct.ThrowIfCancellationRequested();
                if (thumbnails.Count >= 384) thumbnails.Remove(thumbnails.Keys.First());
                return thumbnails[key] = bitmap;
            }
            finally { thumbnailDecoding.Release(); }
        }
        finally { loadingThumbnails.Remove(key); }
    }

    private async Task LoadWave(Polyline line, string path, int? stream, TimeSpan duration, double sourceStart,
        double secondsPerPixel, double visibleWidth, CancellationToken ct)
    {
        var key = (path, stream);
        if (!waveforms.TryGetValue(key, out var waveform))
        {
            if (!loadingWaveforms.TryGetValue(key, out var fetch))
                loadingWaveforms[key] = fetch = DecodeWaveform(key, duration, lifetime.Token);
            waveform = await fetch.WaitAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        SetWavePoints(line, waveform, sourceStart, secondsPerPixel, visibleWidth);
    }

    private static void SetWavePoints(Polyline line, TimelineWaveform waveform, double sourceStart,
        double secondsPerPixel, double visibleWidth)
    {
        var values = waveform.Peaks;
        if (values.Length == 0) return;
        var points = new PointCollection();
        const double center = AudioHeight / 2;
        double binsPerPixel = secondsPerPixel / waveform.Duration.TotalSeconds * values.Length;
        double offset = sourceStart / waveform.Duration.TotalSeconds * values.Length;
        for (int x = 1; x < visibleWidth - 1; x += 3)
        {
            double firstBin = offset + (x - 1) * binsPerPixel;
            int first = Math.Clamp((int)firstBin, 0, values.Length - 1);
            int end = Math.Clamp((int)(firstBin + 3 * binsPerPixel), first + 1, values.Length);
            float peak = 0;
            for (int i = first; i < end; i++) peak = Math.Max(peak, values[i]);
            double amp = Math.Max(.5, Math.Clamp(peak, 0f, 1f) * (center - 2));
            points.Add(new Point(x, center - amp));
            points.Add(new Point(x, center + amp));
        }
        line.Points = points;
    }

    private async Task<TimelineWaveform> DecodeWaveform((string Path, int? Stream) key, TimeSpan duration, CancellationToken ct)
    {
        try
        {
            await waveformDecoding.WaitAsync(ct);
            float[] values;
            try
            {
                int bins = (int)Math.Clamp(duration.TotalSeconds * 200, 2048, 65536);
                values = await Task.Run(() => renderer.WaveformAsync(key.Path, key.Stream, TimeSpan.Zero, duration, bins, ct), ct);
            }
            finally { waveformDecoding.Release(); }
            ct.ThrowIfCancellationRequested();
            if (waveforms.Count >= 128) waveforms.Remove(waveforms.Keys.First());
            return waveforms[key] = new TimelineWaveform(values, duration);
        }
        finally { loadingWaveforms.Remove(key); }
    }
}
