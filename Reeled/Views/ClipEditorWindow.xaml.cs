using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Models.Editing;
using Reeled.Services;
using Reeled.Services.Editing;
using Reeled.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow : Window
{
    private readonly ClipEditorDocument document = new();
    private readonly EditRenderer renderer = new();
    private readonly Dictionary<string, GameClip> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILocalizationService loc = App.GetService<ILocalizationService>();
    private readonly CancellationTokenSource lifetime = new();
    private readonly MediaPlayer player = new() { AutoPlay = false, CommandManager = { IsEnabled = false } };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly GameClip? initialClip;
    private readonly TimeSpan? initialPosition;
    private readonly (TimeSpan Start, TimeSpan Length)? initialRange;
    private readonly ShareDestination? destination;
    private CancellationTokenSource? previewRequest;
    private CancellationTokenSource? stillRequest;
    private MediaSource? proxyMedia;
    private string? proxyPath;
    private bool ready, loading, settingSeek, proxyOpened, closed;

    public ClipEditorWindow(GameClip? clip = null, TimeSpan? position = null,
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null)
    {
        initialClip = clip;
        initialPosition = position;
        initialRange = range;
        this.destination = destination;
        InitializeComponent();
        Root.RequestedTheme = App.CurrentTheme;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1160, 760));
        Root.Loaded += OnLoaded;
        TimelineScroll.ViewChanged += (_, e) =>
        {
            if (ready && !e.IsIntermediate) DrawTimeline();
        };
        Activated += (_, _) => Root.RequestedTheme = App.CurrentTheme;
        Root.SizeChanged += (_, _) =>
        {
            InspectorColumn.Width = new GridLength(Root.ActualWidth < 720 ? 195 : 294);
            TimelineScroll.Height = Root.ActualHeight < 560 ? 110 : 166;
        };
        Closed += OnClosed;
        Monitor.SetMediaPlayer(player);
        player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || proxyMedia == null || !ReferenceEquals(player.Source, proxyMedia)) return;
            proxyOpened = true;
            player.PlaybackSession.Position = document.Position;
            Still.Visibility = Visibility.Collapsed;
            player.Play();
            UpdateTransport();
        });
        player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !proxyOpened) return;
            player.Pause();
            document.Seek(document.Sequence.Duration);
            UpdateTransport();
        });
        player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || player.Source == null) return;
            ClearProxy();
            Status.Text = L("PreviewFailed") + " " + e.ErrorMessage;
        });
        timer.Tick += (_, _) =>
        {
            if (!proxyOpened || player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing) return;
            document.Seek(player.PlaybackSession.Position);
            UpdateTransport();
        };
        Shortcut(VirtualKey.Z, VirtualKeyModifiers.Control, () => { document.Undo(); RefreshEdit(); });
        Shortcut(VirtualKey.Y, VirtualKeyModifiers.Control, () => { document.Redo(); RefreshEdit(); });
        Shortcut(VirtualKey.S, VirtualKeyModifiers.Control, () => ExportClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.O, VirtualKeyModifiers.Control, () => AddClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.K, VirtualKeyModifiers.Control, () => SplitClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.Left, VirtualKeyModifiers.Control, () => Frame(-1));
        Shortcut(VirtualKey.Right, VirtualKeyModifiers.Control, () => Frame(1));
        localize();
        loc.LanguageChanged += OnLanguageChanged;
    }

    private void Shortcut(VirtualKey key, VirtualKeyModifiers mods, Action action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = mods };
        shortcut.Invoked += (_, e) => { if (!loading) action(); e.Handled = true; };
        Root.KeyboardAccelerators.Add(shortcut);
    }

    private string L(string key) => loc["Editor_" + key];

    private void localize()
    {
        Title = "Reeled · " + L("Title");
        Heading.Text = L("Title");
        TimelineHeading.Text = L("Timeline");
        Add.Label = L("Add"); Undo.Label = L("Undo"); Redo.Label = L("Redo"); Export.Label = L("Export");
        Split.Label = L("Split"); Remove.Label = L("Remove"); Earlier.Label = L("Earlier"); Later.Label = L("Later");
        ZoomOut.Label = L("ZoomOut"); ZoomIn.Label = L("ZoomIn"); Fit.Label = L("Fit");
        CancelPreview.Content = L("CancelPreview");
        EmptyPrompt.Content = L("Empty");
        AutomationProperties.SetName(Seek, L("Playhead"));
        AutomationProperties.SetName(TimelineScroll, L("Timeline"));
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        localize();
        RefreshView();
    });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ready = true;
        timer.Start();
        RefreshView();
        if (initialClip != null)
            await AppendAsync([initialClip], initialRange, initialPosition);
        if (!Motion.IsReduced)
        {
            var reveal = new Storyboard();
            reveal.Children.Add(Motion.Spline(TimelinePanel, "Opacity", 1, Motion.Medium, from: 0));
            Motion.Begin(reveal);
        }
    }

    private async Task AppendAsync(IEnumerable<GameClip> clips, (TimeSpan Start, TimeSpan Length)? range = null,
        TimeSpan? position = null)
    {
        if (loading || closed) return;
        loading = true;
        RefreshControls();
        Status.Text = L("Reading");
        var segments = new List<EditSegment>();
        var failures = new List<string>();
        foreach (var clip in clips)
        {
            try
            {
                var media = await renderer.ProbeAsync(clip.FilePath, lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                var segment = EditSegment.FromSource(media);
                if (range is { } r && r.Length > TimeSpan.Zero)
                {
                    var start = TimeSpan.FromTicks(Math.Clamp(r.Start.Ticks, 0, media.Duration.Ticks));
                    var end = TimeSpan.FromTicks(Math.Clamp((r.Start + r.Length).Ticks, 0, media.Duration.Ticks));
                    if (start < end) segment = segment with { In = start, Out = end };
                }
                segments.Add(segment);
                sources[media.Path] = clip;
            }
            catch (OperationCanceledException) when (closed) { return; }
            catch (Exception ex) { failures.Add(clip.FileName + " — " + ex.Message); }
        }
        if (closed) return;
        loading = false;
        document.Append(segments);
        if (position.HasValue && segments.Count == 1)
            document.Seek(position.Value - segments[0].In);
        RefreshEdit();
        Status.Text = string.Join(Environment.NewLine, failures);
    }

    private async void AddClick(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach (var ext in PathUtil.VideoExtensions) picker.FileTypeFilter.Add(ext);
            var files = await picker.PickMultipleFilesAsync();
            await AppendFiles(files);
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
    }

    private Task AppendFiles(IEnumerable<StorageFile> files)
    {
        var library = App.GetService<HomeViewModel>();
        var clips = files.Where(f => PathUtil.IsVideoFile(f.Path))
            .Select(f => library.ResolveOrCreateClip(new FileInfo(f.Path))).ToList();
        if (clips.Count > 0) return AppendAsync(clips);
        return Task.CompletedTask;
    }

    private int draggedSegment = -1;

    private void OnDragOver(object sender, DragEventArgs e) =>
        e.AcceptedOperation = draggedSegment >= 0 ? DataPackageOperation.Move :
            !loading && e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy : DataPackageOperation.None;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (draggedSegment >= 0)
        {
            var p = e.GetPosition(Lanes);
            if (p.Y >= 0 && p.Y <= Lanes.Height)
            {
                var target = document.At(TimeSpan.FromSeconds(Math.Max(0, p.X / scale)));
                document.Select(draggedSegment);
                document.Move(target - draggedSegment);
                RefreshEdit();
            }
            draggedSegment = -1;
            e.Handled = true;
            return;
        }
        if (loading || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var files = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().ToArray();
            await AppendFiles(files);
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
        finally { deferral.Complete(); }
    }

    private void RefreshControls()
    {
        var selected = document.Selected;
        Add.IsEnabled = !loading;
        Undo.IsEnabled = !loading && document.CanUndo;
        Redo.IsEnabled = !loading && document.CanRedo;
        Export.IsEnabled = Play.IsEnabled = Seek.IsEnabled = Remove.IsEnabled = Split.IsEnabled = !loading && selected != null;
        Earlier.IsEnabled = !loading && document.Selection > 0;
        Later.IsEnabled = !loading && selected != null && document.Selection < document.Sequence.Segments.Length - 1;
        EmptyPrompt.Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshView()
    {
        RefreshControls();
        BuildInspector();
        DrawTimeline();
        UpdateTransport();
    }

    private void RefreshEdit()
    {
        ClearProxy();
        Status.Text = "";
        RefreshView();
        RequestStill();
    }

    private void UndoClick(object sender, RoutedEventArgs e) { document.Undo(); RefreshEdit(); }
    private void RedoClick(object sender, RoutedEventArgs e) { document.Redo(); RefreshEdit(); }
    private void SplitClick(object sender, RoutedEventArgs e)
    {
        if (document.Split()) RefreshEdit();
        else Status.Text = L("SplitInside");
    }
    private void RemoveClick(object sender, RoutedEventArgs e) { document.Remove(); RefreshEdit(); }
    private void EarlierClick(object sender, RoutedEventArgs e) { document.Move(-1); RefreshEdit(); }
    private void LaterClick(object sender, RoutedEventArgs e) { document.Move(1); RefreshEdit(); }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (loading || document.Sequence.Segments.IsEmpty) return;
        player.Pause();
        try
        {
            var first = document.Sequence.Segments[0];
            await EditorExportUi.ShowAsync(this, sources[first.Source.Path], document.Sequence, Root.ActualTheme, destination);
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
    }

    private static string TimeLabel(TimeSpan time) =>
        time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss\.ff" : @"m\:ss\.ff");

    private void UpdateTransport()
    {
        if (!ready || closed) return;
        settingSeek = true;
        Seek.Maximum = Math.Max(.001, document.Sequence.Duration.TotalSeconds);
        Seek.Value = document.Position.TotalSeconds;
        settingSeek = false;
        Clock.Text = TimeLabel(document.Position) + " / " + TimeLabel(document.Sequence.Duration);
        Playhead.Margin = new Thickness(document.Position.TotalSeconds * scale, 0, 0, 0);
        var playing = proxyOpened && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        PlayIcon.Glyph = playing ? "\uE769" : "\uE768";
        AutomationProperties.SetName(Play, playing ? L("Pause") : L("Play"));
        ToolTipService.SetToolTip(Play, playing ? L("Pause") : L("Play"));
    }

    private void OnSeek(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!settingSeek && ready) SeekTo(TimeSpan.FromSeconds(e.NewValue));
    }

    private void Frame(int direction)
    {
        int index = document.At(document.Position);
        if (index < 0) return;
        double fps = document.Sequence.Segments[index].Source.FrameRate;
        player.Pause();
        SeekTo(document.Position + TimeSpan.FromSeconds(direction / Math.Max(1, fps)));
    }

    private void SeekTo(TimeSpan time)
    {
        document.Seek(time);
        if (proxyOpened) player.PlaybackSession.Position = document.Position;
        else RequestStill();
        UpdateTransport();
    }

    private async void PlayClick(object sender, RoutedEventArgs e)
    {
        if (closed || document.Selected == null || previewRequest != null) return;
        if (document.Position >= document.Sequence.Duration) SeekTo(TimeSpan.Zero);
        if (proxyOpened)
        {
            if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
            else player.Play();
            UpdateTransport();
            return;
        }
        if (proxyMedia != null) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        previewRequest = request;
        var output = Path.Combine(Path.GetTempPath(), "reeled-preview-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            CancelPreview.Visibility = Visibility.Visible;
            Status.Text = L("Preparing");
            var progress = new Progress<double>(p =>
            {
                if (ReferenceEquals(previewRequest, request) && !request.IsCancellationRequested)
                    Status.Text = L("Preparing") + " " + p.ToString("P0", loc.CurrentCulture);
            });
            await renderer.PreviewAsync(document.Sequence, output, progress, request.Token);
            request.Token.ThrowIfCancellationRequested();
            proxyMedia = MediaSource.CreateFromUri(new Uri(output));
            proxyPath = output;
            player.Source = proxyMedia;
            Status.Text = "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) Status.Text = L("PreviewFailed") + " " + ex.Message; }
        finally
        {
            if (proxyPath != output) DeleteTemporary(output);
            if (ReferenceEquals(previewRequest, request))
            {
                previewRequest = null;
                if (!closed) CancelPreview.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void CancelPreviewClick(object sender, RoutedEventArgs e)
    {
        previewRequest?.Cancel();
        Status.Text = "";
    }

    private async void RequestStill()
    {
        stillRequest?.Cancel();
        Still.Visibility = Visibility.Visible;
        int index = document.At(document.Position);
        if (index < 0) { Still.Source = null; return; }
        var s = document.Sequence.Segments[index];
        var t = s.In + document.Position - document.StartOf(index);
        if (t >= s.Out) t = TimeSpan.FromTicks(Math.Max(s.In.Ticks, s.Out.Ticks - TimeSpan.TicksPerSecond / 25));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        stillRequest = request;
        try
        {
            await Task.Delay(90, request.Token);
            var data = await renderer.ThumbnailAsync(s.Source, t, request.Token);
            var image = await DecodeAsync(data);
            if (!request.IsCancellationRequested && !proxyOpened) Still.Source = image;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed && !request.IsCancellationRequested) Status.Text = L("PreviewFailed") + " " + ex.Message; }
        finally { if (ReferenceEquals(stillRequest, request)) stillRequest = null; }
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }

    private static void DeleteTemporary(string? path)
    {
        if (path != null) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void ClearProxy()
    {
        previewRequest?.Cancel();
        player.Pause();
        proxyOpened = false;
        player.Source = null;
        proxyMedia?.Dispose();
        proxyMedia = null;
        DeleteTemporary(proxyPath);
        proxyPath = null;
    }

    private void OnClosed(object sender, WindowEventArgs e)
    {
        closed = true;
        loc.LanguageChanged -= OnLanguageChanged;
        lifetime.Cancel();
        timer.Stop();
        ClearProxy();
        Monitor.SetMediaPlayer(null);
        player.Dispose();
        lifetime.Dispose();
    }
}
