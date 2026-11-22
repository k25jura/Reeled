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
    private double zoom = 1, scale = 1;
    private CancellationTokenSource? drawing;
    private readonly Dictionary<(string Path, long Time), BitmapImage> thumbnails = new();
    private readonly Dictionary<(string Path, long In, long Out, int Stream), float[]> waveforms = new();
    private readonly SemaphoreSlim decoding = new(2);
    private const double RulerHeight = 23, MomentsHeight = 22, FilmHeight = 48, AudioHeight = 32;
    private const double FilmTop = RulerHeight + MomentsHeight;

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

    private void BuildInspector()
    {
        Inspector.Children.Clear();
        if (document.Selected is not { } s) return;
        var segmentList = new ComboBox
        {
            Header = L("Selected"), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = document.Sequence.Segments.Select((segment, i) => $"{i + 1} · {System.IO.Path.GetFileName(segment.Source.Path)}").ToArray(),
            SelectedIndex = document.Selection
        };
        segmentList.SelectionChanged += (_, _) =>
        {
            if (segmentList.SelectedIndex < 0 || segmentList.SelectedIndex == document.Selection) return;
            SelectSegment(segmentList.SelectedIndex);
        };
        Inspector.Children.Add(segmentList);

        var fields = new Grid { ColumnSpacing = 6 };
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        var input = TimeField(L("SourceIn"), s.In, s.Source.Duration);
        var output = TimeField(L("SourceOut"), s.Out, s.Source.Duration);
        Grid.SetColumn(output, 1);
        fields.Children.Add(input); fields.Children.Add(output);
        Inspector.Children.Add(fields);
        Inspector.Children.Add(ActionButton(L("ApplyTrim"), () =>
        {
            if (!double.IsFinite(input.Value) || !double.IsFinite(output.Value) ||
                input.Value < 0 || output.Value > s.Source.Duration.TotalSeconds || input.Value >= output.Value)
            {
                Status.Text = L("InvalidTrim");
                return;
            }
            if (document.Trim(TimeSpan.FromSeconds(input.Value), TimeSpan.FromSeconds(output.Value))) RefreshEdit();
        }));

        if (!s.Tracks.IsEmpty)
            Inspector.Children.Add(Label(L("Audio"), 17));
        for (int i = 0; i < s.Tracks.Length; i++)
        {
            int index = i;
            var mix = s.Tracks[i];
            string name = TrackName(s, mix.StreamIndex);
            Inspector.Children.Add(Label(name));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var mute = new ToggleButton { Content = L("Mute"), IsChecked = mix.Muted };
            var solo = new ToggleButton { Content = L("Solo"), IsChecked = mix.Solo };
            Describe(mute, name + " · " + L("Mute")); Describe(solo, name + " · " + L("Solo"));
            mute.Click += (_, _) => CommitMix(index, document.Selected!.Tracks[index] with { Muted = mute.IsChecked == true });
            solo.Click += (_, _) => CommitMix(index, document.Selected!.Tracks[index] with { Solo = solo.IsChecked == true });
            row.Children.Add(mute); row.Children.Add(solo);
            Inspector.Children.Add(row);
            var gain = new NumberBox
            {
                Header = L("Gain"), Minimum = 0, Maximum = 200, SmallChange = 5, Value = Math.Round(mix.Gain * 100, 2),
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
            };
            Describe(gain, name + " · " + L("Gain"));
            gain.ValueChanged += (_, e) =>
            {
                if (double.IsFinite(e.NewValue) && document.Selected is { } selected &&
                    index < selected.Tracks.Length && selected.Tracks[index].StreamIndex == mix.StreamIndex)
                    CommitMix(index, selected.Tracks[index] with { Gain = e.NewValue / 100 });
            };
            Inspector.Children.Add(gain);
        }

        var moments = document.Moments(Bookmarks).ToList();
        if (moments.Count > 0) Inspector.Children.Add(Label(L("Moments"), 17));
        foreach (var moment in moments)
        {
            string time = TimeLabel(moment.Start);
            if (moment.End > moment.Start) time += "–" + TimeLabel(moment.End);
            var jump = ActionButton(time + "  " + moment.Bookmark.DisplayLabel, () => SeekTo(moment.Start));
            Inspector.Children.Add(jump);
            if (moment.End > moment.Start)
            {
                Inspector.Children.Add(ActionButton(L("UseRange"), () =>
                {
                    int index = document.At(moment.Start);
                    document.Select(index);
                    var part = document.Sequence.Segments[index];
                    var origin = part.In - document.StartOf(index);
                    document.Trim(origin + moment.Start, origin + moment.End);
                    RefreshEdit();
                }));
            }
        }
    }

    private void CommitMix(int index, TrackMix mix)
    {
        document.Mix(index, mix);
        // Keep focus in the inspector while adjusting the same track.
        ClearProxy();
        RefreshControls(); DrawTimeline(); RequestStill(); UpdateTransport();
    }

    private static NumberBox TimeField(string label, TimeSpan value, TimeSpan duration) => new()
    {
        Header = label, Value = value.TotalSeconds, Minimum = 0, Maximum = duration.TotalSeconds,
        SmallChange = .1, LargeChange = 1,
        NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter
        {
            FractionDigits = 3, IntegerDigits = 1
        }
    };

    private string TrackName(EditSegment s, int streamIndex) =>
        s.Source.AudioStreams.FirstOrDefault(a => a.StreamIndex == streamIndex)?.Name ?? (L("Audio") + " " + streamIndex);

    private IEnumerable<ClipBookmark> Bookmarks(string path) =>
        sources.TryGetValue(path, out var clip) ? clip.Bookmarks : [];

    private void SelectSegment(int index)
    {
        document.Select(index);
        SeekTo(document.StartOf(index));
        RefreshView();
    }

    private void ZoomInClick(object sender, RoutedEventArgs e) => SetZoom(zoom * 2);
    private void ZoomOutClick(object sender, RoutedEventArgs e) => SetZoom(zoom / 2);
    private void FitClick(object sender, RoutedEventArgs e) => SetZoom(1);
    private void SetZoom(double value)
    {
        zoom = Math.Clamp(value, 1, 128);
        DrawTimeline();
        TimelineScroll.ChangeView(Math.Max(0, document.Position.TotalSeconds * scale - TimelineScroll.ViewportWidth * .45), null, null, true);
        UpdateTransport();
    }

    private void TimelineSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ready) { DrawTimeline(); UpdateTransport(); }
    }

    private void LaneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (document.Selected == null) return;
        var p = e.GetPosition(Lanes);
        var time = TimeSpan.FromSeconds(Math.Clamp(p.X / scale, 0, document.Sequence.Duration.TotalSeconds));
        var nearby = document.Moments(Bookmarks).SelectMany(m => new[] { m.Start, m.End })
            .Where(t => Math.Abs((t - time).TotalSeconds) * scale <= 6)
            .OrderBy(t => Math.Abs((t - time).Ticks)).Take(1);
        foreach (var marker in nearby) time = marker;
        int index = document.At(time);
        if (index != document.Selection)
        {
            document.Select(index);
            BuildInspector(); RefreshControls(); DrawTimeline();
        }
        SeekTo(time);
    }

    private void Place(FrameworkElement item, double x, double y)
    {
        Canvas.SetLeft(item, x); Canvas.SetTop(item, y);
        Lanes.Children.Add(item);
    }

    private void DrawTimeline()
    {
        if (!ready || closed) return;
        drawing?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        drawing = request;
        Lanes.Children.Clear();
        var sequence = document.Sequence;
        var viewport = Math.Max(100, TimelineScroll.ViewportWidth > 0 ? TimelineScroll.ViewportWidth : TimelineScroll.ActualWidth);
        var width = Math.Min(250000, viewport * zoom);
        scale = width / Math.Max(.001, sequence.Duration.TotalSeconds);
        int tracks = sequence.Segments.IsEmpty ? 0 : sequence.Segments.Max(s => s.Tracks.Length);
        Lanes.Width = width;
        Lanes.Height = FilmTop + FilmHeight + tracks * AudioHeight;
        ZoomOut.IsEnabled = Fit.IsEnabled = zoom > 1;
        ZoomIn.IsEnabled = zoom < 128 && !sequence.Segments.IsEmpty;
        if (sequence.Segments.IsEmpty)
        {
            drawing = null; request.Dispose(); return;
        }
        double left = Math.Max(0, TimelineScroll.HorizontalOffset - 90);
        double right = Math.Min(width, TimelineScroll.HorizontalOffset + viewport + 90);
        var jobs = new List<Func<Task>>();
        double interval = TickInterval(86 / scale);
        for (double t = Math.Floor(left / scale / interval) * interval; t * scale < right; t += interval)
        {
            var text = Label(TimeLabel(TimeSpan.FromSeconds(t)), 11);
            Place(text, t * scale + 3, 0);
        }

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
            mark.Tapped += (_, e) => { SeekTo(moment.Start); e.Handled = true; };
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
        _ = RunVisualJobs(jobs, request);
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
        bool selected = index == document.Selection;
        var borderBrush = Brush(selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
        var film = new Border
        {
            Width = visibleWidth, Height = FilmHeight - 2, BorderBrush = borderBrush,
            BorderThickness = new Thickness(selected ? 2 : 1), Background = Brush("CardBackgroundFillColorDefaultBrush"),
            CornerRadius = new CornerRadius(3), IsHitTestVisible = false
        };
        Place(film, visibleLeft, FilmTop);
        const double tile = 86;
        for (double local = Math.Floor((visibleLeft - x) / tile) * tile; local < visibleRight - x; local += tile)
        {
            double start = Math.Max(visibleLeft, x + local);
            double end = Math.Min(visibleRight, x + local + tile);
            if (end - start < 4) continue;
            var image = new Image { Width = end - start - 2, Height = FilmHeight - 8, Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
            Place(image, start + 1, FilmTop + 3);
            var t = segment.In + TimeSpan.FromSeconds(Math.Min(segment.Duration.TotalSeconds * .999, (local + (end - start) * .5) / scale));
            jobs.Add(() => LoadThumbnail(image, segment.Source, t, ct));
        }

        if (visibleWidth > 52)
        {
            var title = new Border
            {
                Background = Brush("LayerFillColorDefaultBrush"), Padding = new Thickness(4,0,4,0),
                MaxWidth = visibleWidth - 12, Child = Label(System.IO.Path.GetFileName(segment.Source.Path), 11),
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
        dragSurface.DropCompleted += (_, _) => draggedSegment = -1;
        Place(dragSurface, visibleLeft, FilmTop);
        if (selected && width >= 24)
        {
            if (x >= left) TrimHandle(segment, true, x);
            if (x + width <= right) TrimHandle(segment, false, x + width - 8);
        }

        for (int i = 0; i < segment.Tracks.Length; i++)
        {
            var mix = segment.Tracks[i];
            double y = FilmTop + FilmHeight + i * AudioHeight;
            var waveform = new Polyline
            {
                IsHitTestVisible = false, Stroke = Brush("AccentTextFillColorPrimaryBrush"), StrokeThickness = 1,
                Opacity = mix.Muted || (segment.Tracks.Any(t => t.Solo) && !mix.Solo) ? .35 : .85
            };
            Place(new Border { Width = visibleWidth, Height = AudioHeight - 1, BorderBrush = borderBrush,
                BorderThickness = new Thickness(1), Background = Brush("CardBackgroundFillColorDefaultBrush"), IsHitTestVisible = false }, visibleLeft, y);
            Place(waveform, visibleLeft, y);
            jobs.Add(() => LoadWave(waveform, segment, mix.StreamIndex, visibleLeft - x, visibleWidth, width, ct));
            if (visibleWidth > 72)
            {
                var name = Label(TrackName(segment, mix.StreamIndex), 10);
                Place(new Border { Child = name, Background = Brush("LayerFillColorDefaultBrush"), MaxWidth = visibleWidth - 6, IsHitTestVisible = false }, visibleLeft + 3, y + 1);
            }
        }
    }

    private void TrimHandle(EditSegment s, bool start, double x)
    {
        double delta = 0;
        double originalScale = scale;
        var handle = new Thumb { Width = 8, Height = FilmHeight - 6, Background = Brush("AccentFillColorDefaultBrush"), IsTabStop = false };
        Describe(handle, start ? L("SourceIn") : L("SourceOut"));
        handle.DragDelta += (_, e) =>
        {
            delta += e.HorizontalChange;
            var offset = TimeSpan.FromSeconds(delta / originalScale);
            var target = (start ? s.In : s.Out) + offset;
            Status.Text = (start ? L("SourceIn") : L("SourceOut")) + " " + TimeLabel(target < TimeSpan.Zero ? TimeSpan.Zero : target);
        };
        handle.DragCompleted += (_, e) =>
        {
            if (e.Canceled) return;
            var frame = Math.Min(s.Duration.TotalSeconds, 1 / Math.Max(1, s.Source.FrameRate));
            var seconds = delta / originalScale;
            var input = start ? TimeSpan.FromSeconds(Math.Clamp(s.In.TotalSeconds + seconds, 0, Math.Max(0, s.Out.TotalSeconds - frame))) : s.In;
            var output = start ? s.Out : TimeSpan.FromSeconds(Math.Clamp(s.Out.TotalSeconds + seconds, Math.Min(s.Source.Duration.TotalSeconds, s.In.TotalSeconds + frame), s.Source.Duration.TotalSeconds));
            if (document.Trim(input, output)) RefreshEdit(); else Status.Text = "";
        };
        Place(handle, x, FilmTop + 2);
    }

    private async Task RunVisualJobs(List<Func<Task>> jobs, CancellationTokenSource request)
    {
        try
        {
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
        var key = (source.Path, time.Ticks);
        if (!thumbnails.TryGetValue(key, out var bitmap))
        {
            var bytes = await renderer.ThumbnailAsync(source, time, ct);
            ct.ThrowIfCancellationRequested();
            bitmap = await DecodeAsync(bytes);
            ct.ThrowIfCancellationRequested();
            if (thumbnails.Count >= 256) thumbnails.Remove(thumbnails.Keys.First());
            thumbnails[key] = bitmap;
        }
        image.Source = bitmap;
    }

    private async Task LoadWave(Polyline line, EditSegment s, int stream, double offset, double visibleWidth, double width, CancellationToken ct)
    {
        var key = (s.Source.Path, s.In.Ticks, s.Out.Ticks, stream);
        if (!waveforms.TryGetValue(key, out var values))
        {
            values = await renderer.WaveformAsync(s, stream, 2048, ct);
            ct.ThrowIfCancellationRequested();
            if (waveforms.Count >= 128) waveforms.Remove(waveforms.Keys.First());
            waveforms[key] = values;
        }
        if (values.Length == 0) return;
        var points = new PointCollection();
        const double center = AudioHeight / 2;
        for (int x = 1; x < visibleWidth - 1; x += 3)
        {
            int index = Math.Clamp((int)((x + offset) / width * values.Length), 0, values.Length - 1);
            double amp = Math.Max(.5, Math.Clamp(values[index], 0f, 1f) * (center - 2));
            points.Add(new Point(x, center - amp));
            points.Add(new Point(x, center + amp));
        }
        line.Points = points;
    }
}
