using System.Runtime.InteropServices;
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
    private readonly DispatcherTimer scrubTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly GameClip? initialClip;
    private readonly string? initialProject;
    private readonly TimeSpan? initialPosition;
    private readonly (TimeSpan Start, TimeSpan Length)? initialRange;
    private readonly ShareDestination? destination;
    private CancellationTokenSource? previewRequest;
    private CancellationTokenSource? stillRequest;
    private readonly Dictionary<(string Path, long Ticks, int Divisor), BitmapImage> monitorFrames = new();
    private EditPreviewStream? previewStream, pendingPreview, heldPreview;
    private int previewDivisor = 1;
    private readonly EditPreviewCache previewCache;
    private bool ready, loading, proxyOpened, closed, exportDialogOpen;
    private bool scrubbing, spaceCaptured;
    private TimeSpan? scrubFramePosition;
    private long nextScrubFrameAt;

    public ClipEditorWindow(GameClip? clip = null, TimeSpan? position = null,
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null, string? projectFile = null)
    {
        initialClip = clip;
        initialProject = projectFile;
        initialPosition = position;
        initialRange = range;
        this.destination = destination;
        projectPanelOpen = projectFile != null;
        previewCache = new EditPreviewCache(renderer);
        InitializeComponent();
        Root.RequestedTheme = App.CurrentTheme;
        ConfigureChrome();
        AppWindow.Closing += OnEditorClosing;
        timelineDrawTimer.Tick += (_, _) =>
        {
            timelineDrawTimer.Stop();
            DrawTimeline();
        };
        CenterEditorWindow();
        Root.Loaded += OnLoaded;
        TimelineScroll.ViewChanged += (_, e) =>
        {
            if (Math.Abs(TrackHeaderScroll.VerticalOffset - TimelineScroll.VerticalOffset) > .5)
                TrackHeaderScroll.ChangeView(null, TimelineScroll.VerticalOffset, null, true);
            if (ready && Math.Abs(lastRenderedOffset - TimelineScroll.HorizontalOffset) > TimelineOverscan / 2)
                ScheduleTimelineDraw();
        };
        TimelineScroll.LayoutUpdated += (_, _) =>
        {
            ApplyTimelineScroll();
            ApplyElementScroll();
            if (ready && !previewFullscreen && !timelineDrawTimer.IsEnabled &&
                Math.Abs(lastViewportWidth - TimelineViewportWidth) > .5)
                ScheduleTimelineDraw();
        };
        TrackHeaderScroll.ViewChanged += (_, _) =>
        {
            if (Math.Abs(TrackHeaderScroll.VerticalOffset - TimelineScroll.VerticalOffset) > .5)
                TimelineScroll.ChangeView(null, TrackHeaderScroll.VerticalOffset, null, true);
        };
        Seek.FormatPreview = percent => TimeLabel(document.Duration * (percent / 100));
        Seek.DragStarted += (_, _) => BeginScrub();
        Seek.DragDelta += (_, percent) => MoveScrub(document.Duration * (percent / 100));
        Seek.DragCompleted += (_, percent) =>
        {
            MoveScrub(document.Duration * (percent / 100));
            EndScrub();
        };
        scrubTimer.Tick += (_, _) =>
        {
            UpdateTransportLabels();
            DisplayScrubFrame();
        };
        Status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            ToolTipService.SetToolTip(Status, string.IsNullOrEmpty(Status.Text) ? null : Status.Text));
        Activated += (_, e) =>
        {
            Root.RequestedTheme = App.CurrentTheme;
            if (e.WindowActivationState != WindowActivationState.Deactivated) CursorHelper.RestoreGlobalCursor();
        };
        Root.SizeChanged += (_, _) => ApplyLayout();
        Closed += OnClosed;
        Monitor.SetMediaPlayer(player);
        player.MediaOpened += OnPlayerMediaOpened;
        player.MediaEnded += OnPlayerMediaEnded;
        player.PlaybackSession.SeekCompleted += OnPlayerSeekCompleted;
        player.MediaFailed += OnPlayerMediaFailed;
        timer.Tick += (_, _) =>
        {
            if (closed || !proxyOpened) return;
            try
            {
                if (player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing) return;
                document.Seek(player.PlaybackSession.Position);
            }
            catch (COMException) { return; }
            catch (ObjectDisposedException) { return; }
            previewStream?.Warm(document.Position);
            UpdateTransport();
        };
        Shortcut(VirtualKey.Z, VirtualKeyModifiers.Control, () => { document.Undo(); RefreshEdit(); });
        Shortcut(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => { document.Redo(); RefreshEdit(); });
        Shortcut(VirtualKey.O, VirtualKeyModifiers.Control, () => AddClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.C, VirtualKeyModifiers.None, () => SplitClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.Left, VirtualKeyModifiers.Control, () => Frame(-1));
        Shortcut(VirtualKey.Right, VirtualKeyModifiers.Control, () => Frame(1));
        Root.PreviewKeyDown += PreviewPlaybackKey;
        Root.PreviewKeyUp += (_, e) =>
        {
            if (e.Key != VirtualKey.Space || !spaceCaptured) return;
            spaceCaptured = false;
            e.Handled = true;
        };
        Shortcut(VirtualKey.F, VirtualKeyModifiers.None, () => TogglePreviewFullscreen());
        Shortcut(VirtualKey.Escape, VirtualKeyModifiers.None, () => { if (previewFullscreen) TogglePreviewFullscreen(); });
        Shortcut(VirtualKey.Home, VirtualKeyModifiers.None, () => SeekTo(TimeSpan.Zero));
        Shortcut(VirtualKey.End, VirtualKeyModifiers.None, () => SeekTo(document.Sequence.Duration));
        Shortcut(VirtualKey.L, VirtualKeyModifiers.Control, ToggleLinkedSelection);
        Shortcut(VirtualKey.B, VirtualKeyModifiers.Control, () => ShowProjectPanel(!projectPanelOpen));
        Shortcut(VirtualKey.S, VirtualKeyModifiers.Control, () => SaveProjectClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.S, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => SaveProjectAsClick(this, new RoutedEventArgs()));
        Shortcut(VirtualKey.M, VirtualKeyModifiers.None, ToggleSelectedMute);
        Shortcut(VirtualKey.T, VirtualKeyModifiers.Control, ShowPreciseTrim);
        Shortcut(VirtualKey.Delete, VirtualKeyModifiers.None, () =>
        {
            if (FocusManager.GetFocusedElement(Root.XamlRoot) is not TextBox) RemoveClick(this, new RoutedEventArgs());
        });
        localize();
        loc.LanguageChanged += OnLanguageChanged;
    }

    private void PreviewPlaybackKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Space || loading || exportDialogOpen || projectDialogOpen || Root.XamlRoot == null ||
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox) return;
        const Windows.UI.Core.CoreVirtualKeyStates down = Windows.UI.Core.CoreVirtualKeyStates.Down;
        if (new[] { VirtualKey.Control, VirtualKey.Menu, VirtualKey.Shift }.Any(key =>
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & down) != 0)) return;
        e.Handled = spaceCaptured = true;
        if (!e.KeyStatus.WasKeyDown) PlayClick(sender, e);
    }

    private void Shortcut(VirtualKey key, VirtualKeyModifiers mods, Action action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = mods };
        shortcut.Invoked += (_, e) =>
        {
            if (loading || exportDialogOpen || projectDialogOpen || Root.XamlRoot == null ||
                (FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox box && (key != VirtualKey.Escape || box.Tag is Action) &&
                 !(key == VirtualKey.S && (mods & VirtualKeyModifiers.Control) != 0))) return;
            action();
            e.Handled = true;
        };
        Root.KeyboardAccelerators.Add(shortcut);
    }

    private string L(string key) => loc["Editor_" + key];

    private void localize()
    {
        LocalizeProjectPanel();
        TimelineHeading.Text = L("Timeline");
        TimelineEmptyText.Text = L("TimelineEmpty");
        Snap.Label = L("TimelineSnap");
        Snap.IsChecked = snapTimeline;
        Describe(Snap, L("TimelineSnapTip"));
        Describe(Add, ShortcutTip("AddMedia", "Ctrl+O"));
        Describe(Undo, ShortcutTip("Undo", "Ctrl+Z"));
        Describe(Redo, ShortcutTip("Redo", "Ctrl+Shift+Z"));
        Describe(Export, L("Export"));
        Describe(SettingsToggle, L("ProjectSettings"));
        Describe(PreviewResolution, $"{L("PreviewResolution")} · {PreviewResolutionLabel(previewDivisor)}");
        Split.Label = L("Split"); Remove.Label = L("Remove"); Earlier.Label = L("Earlier"); Later.Label = L("Later");
        ZoomOut.Label = L("ZoomOut"); ZoomIn.Label = L("ZoomIn"); Fit.Label = L("Fit");
        Describe(CancelPreview, L("CancelPreview"));
        EmptyPrompt.Content = L("Empty");
        AutomationProperties.SetName(Seek, L("Playhead"));
        foreach (var button in new[] { Split, Remove, Earlier, Later, ZoomOut, ZoomIn, Fit })
            Describe(button, button.Label);
        Describe(Split, ShortcutTip("Split", "C"));
        Describe(Remove, ShortcutTip("Remove", "Del"));
        Describe(FullscreenButton, L(previewFullscreen ? "ExitFullscreen" : "Fullscreen"));
        AutomationProperties.SetName(TimelineScroll, L("Timeline"));
        AutomationProperties.SetHelpText(TimelineScroll, L("TimelineWheelTip"));
        ToolTipService.SetToolTip(ZoomIn, L("ZoomIn") + " · " + L("TimelineWheelTip"));
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        localize();
        RefreshSettings(force: true);
        ToolTipService.SetToolTip(Play, null);
        ToolTipService.SetToolTip(AspectLock, null);
        RefreshView();
    });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Root.Loaded -= OnLoaded;
            ready = true;
            timer.Start();
            RefreshView();
            if (initialProject != null)
                await ReadProjectAsync(initialProject);
            else if (initialClip != null)
                await AppendAsync([initialClip], initialRange, initialPosition);
            if (closed) return;
            if (initialRange == null) cleanSequence = document.Sequence;
            if (!Motion.IsReduced)
            {
                var reveal = new Storyboard();
                reveal.Children.Add(Motion.Spline(TimelinePanel, "Opacity", 1, Motion.Medium, from: 0));
                Motion.Begin(reveal);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Editor OnLoaded", ex);
            if (!closed) Status.Text = ex.Message;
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
        if (segments.Count > 0 && document.Position.TotalSeconds * scale >= TimelineScroll.HorizontalOffset + TimelineViewportWidth)
            ScrollTimelineTo(document.Position.TotalSeconds * scale - TimelineViewportWidth * .15);
        if (Play.IsEnabled) Play.Focus(FocusState.Programmatic);
        Status.Text = string.Join(Environment.NewLine, failures);
    }

    private void AddClick(object sender, RoutedEventArgs e) => ShowAddMedia(sender as FrameworkElement ?? Add);

    private Task AppendFiles(IEnumerable<StorageFile> files)
    {
        var library = App.GetService<HomeViewModel>();
        var clips = files.Where(f => PathUtil.IsVideoFile(f.Path))
            .Select(f => library.ResolveOrCreateClip(new FileInfo(f.Path))).ToList();
        if (clips.Count > 0) return AppendAsync(clips);
        return Task.CompletedTask;
    }

    private int draggedSegment = -1;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = draggedSegment >= 0 ? DataPackageOperation.Move :
            !loading && e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (draggedSegment >= 0) ShowReorderPreview(e.GetPosition(Lanes).X);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (draggedSegment >= 0)
        {
            DragPreview.Visibility = Visibility.Collapsed;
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
        bool hasMedia = document.Duration > TimeSpan.Zero;
        Export.IsEnabled = Play.IsEnabled = Seek.IsHitTestVisible = !loading && hasMedia;
        Remove.IsEnabled = !loading && (selected != null || selectedElement.HasValue);
        bool editVideo = !loading && selected != null && (linkedSelection || selectedAudio is null);
        Split.IsEnabled = editVideo;
        Earlier.IsEnabled = editVideo && document.Selection > 0;
        Later.IsEnabled = editVideo && document.Selection < document.Sequence.Segments.Length - 1;
        EmptyPrompt.Visibility = TimelineEmpty.Visibility = hasMedia ? Visibility.Collapsed : Visibility.Visible;
        TimelineWorkspace.Opacity = hasMedia ? 1 : 0;
        TimelineWorkspace.IsHitTestVisible = hasMedia;
    }

    private void RefreshView(bool refreshInspector = true)
    {
        RefreshTimelineLanes();
        FitTimelineToTracks();
        if (SelectedElement() == null) selectedElement = null;
        if (selectedAudio is int track && (document.Selected is not { } segment || track >= segment.Tracks.Length ||
            segment.Tracks[track].IsDetached)) selectedAudio = null;
        RefreshControls();
        BuildTrackHeaders();
        if (refreshInspector) RefreshProjectPanel();
        RefreshSettings();
        ScheduleTimelineDraw();
        UpdateTransport();
    }

    private void RefreshEdit(bool refreshInspector = true)
    {
        if (keepLiveUntilRendered && committedLiveSequence != document.Sequence) ClearLivePreview(preservePicture: true);
        Status.Text = "";
        RefreshView(refreshInspector);
        RefreshPreview();
    }

    private void UndoClick(object sender, RoutedEventArgs e) { document.Undo(); RefreshEdit(); }
    private void RedoClick(object sender, RoutedEventArgs e) { document.Redo(); RefreshEdit(); }
    private void SplitClick(object sender, RoutedEventArgs e)
    {
        if (document.Selected == null || (selectedAudio.HasValue && !linkedSelection)) return;
        if (document.Split()) RefreshEdit();
        else Status.Text = L("SplitInside");
    }
    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (selectedElement is Guid element)
        {
            document.RemoveElement(element);
            selectedElement = null;
            RefreshEdit();
            return;
        }
        if (selectedAudio is int || !linkedSelection)
        {
            document.RemoveMediaPart(selectedAudio);
            selectedAudio = null;
            transformSegment = null;
            RefreshEdit();
            return;
        }
        document.Remove();
        RefreshEdit();
    }
    private void EarlierClick(object sender, RoutedEventArgs e) { document.Move(-1); RefreshEdit(); }
    private void LaterClick(object sender, RoutedEventArgs e) { document.Move(1); RefreshEdit(); }

    private void ExportClick(object sender, RoutedEventArgs e) => ShowSettingsPanel(true, 1);

    private static string TimeLabel(TimeSpan time)
    {
        var rounded = RoundClock(time);
        return rounded.ToString(rounded.TotalHours >= 1 ? @"h\:mm\:ss\.ff" : @"mm\:ss\.ff");
    }

    private void UpdateTransport()
    {
        if (!ready || closed) return;
        UpdateTimelinePlayhead();
        UpdateTransportLabels();
        if (scrubbing) return;
        UpdateViewportTransform();
        var playing = playWhenReady;
        string glyph = playing ? "\uE769" : "\uE768";
        if (PlayIcon.Glyph == glyph && ToolTipService.GetToolTip(Play) != null) return;
        PlayIcon.Glyph = glyph;
        AutomationProperties.SetName(Play, playing ? L("Pause") : L("Play"));
        ToolTipService.SetToolTip(Play, ShortcutTip(playing ? "Pause" : "Play", "Space"));
    }

    private void UpdateTimelinePlayhead()
    {
        PlayheadSlide.X = document.Position.TotalSeconds * scale;
        PlayheadVisual.Visibility = document.Duration > TimeSpan.Zero ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTransportLabels()
    {
        var duration = document.Duration;
        Seek.Value = duration > TimeSpan.Zero ? document.Position.TotalSeconds / duration.TotalSeconds * 100 : 0;
        bool hours = RoundClock(duration) >= TimeSpan.FromHours(1);
        string format = hours ? @"hh\:mm\:ss\.ff" : @"mm\:ss\.ff";
        if (clockHasHours != hours)
        {
            clockHasHours = hours;
            var measure = new TextBlock { FontFamily = Clock.FontFamily, FontSize = Clock.FontSize };
            double width = 0;
            foreach (char digit in "0123456789")
            {
                string time = (hours ? "00:00:00.00" : "00:00.00").Replace('0', digit);
                measure.Text = $"{time} / {time}";
                measure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                width = Math.Max(width, measure.DesiredSize.Width);
            }
            Clock.Width = Math.Ceiling(width) + 2;
        }
        Clock.Text = $"{RoundClock(document.Position).ToString(format)} / {RoundClock(duration).ToString(format)}";
    }

    private bool? clockHasHours;

    private static TimeSpan RoundClock(TimeSpan time) => TimeSpan.FromMilliseconds(Math.Round(time.TotalMilliseconds / 10) * 10);

    private void Frame(int direction)
    {
        if (document.Duration <= TimeSpan.Zero) return;
        double fps = EffectiveFrame(document.Sequence.Canvas, document.Sequence.Segments.FirstOrDefault()?.Source).FrameRate;
        player.Pause();
        playWhenReady = false;
        SeekTo(document.Position + TimeSpan.FromSeconds(direction / Math.Max(1, fps)));
    }

    private bool playWhenReady;
    private bool mixAwaitingPlayback;
    private bool viewportSeekPending;
    private int viewportSeekRevision;

    private void SeekTo(TimeSpan time)
    {
        if (time != document.Position) ClearLivePreview(preservePicture: true);
        document.Seek(time);
        SeekPreview();
        UpdateTransport();
        RefreshMotionInspector();
    }

    private void SeekPreview()
    {
        if (OpenedBlockContainsPosition())
        {
            CancelStill();
            Still.Visibility = Visibility.Collapsed;
            SeekPreviewDecoder();
            FinishLivePreview(previewStream!);
        }
        else
            RefreshPreview();
    }

    private async void SeekPreviewDecoder()
    {
        if (closed) return;
        int revision = ++viewportSeekRevision;
        var target = PreviewPosition;
        try
        {
            viewportSeekPending = (player.PlaybackSession.Position - target).Duration() > TimeSpan.FromMilliseconds(20);
            player.PlaybackSession.Position = target;
            if (!viewportSeekPending) return;
            // Some paused decoders report the destination without raising a seek-completed event.
            await Task.Delay(180);
            if (!closed && revision == viewportSeekRevision && viewportSeekPending)
            {
                viewportSeekPending = false;
                UpdateViewportTransform();
            }
        }
        catch (COMException) { viewportSeekPending = false; }
        catch (ObjectDisposedException) { viewportSeekPending = false; }
        catch (Exception ex) { Log.Error("Editor SeekPreviewDecoder", ex); viewportSeekPending = false; }
    }

    private void BeginScrub()
    {
        if (scrubbing) return;
        ClearLivePreview(preservePicture: true);
        player.Pause();
        playWhenReady = false;
        if (previewRequest != null)
        {
            previewRequest.Cancel();
            previewRequest = null;
            pendingPreview?.StopBuffering();
            pendingPreview = null;
            CancelPreview.Visibility = Visibility.Collapsed;
            Status.Text = "";
        }
        CancelStill();
        scrubbing = true;
        scrubFramePosition = null;
        nextScrubFrameAt = 0;
        if (transformBox != null) transformBox.Visibility = Visibility.Collapsed;
        scrubTimer.Start();
    }

    private void MoveScrub(TimeSpan time)
    {
        if (time == document.Position) return;
        document.Seek(time);
        UpdateTimelinePlayhead();
    }

    private void DisplayScrubFrame()
    {
        long now = Environment.TickCount64;
        if (!scrubbing || closed || scrubFramePosition == document.Position || now < nextScrubFrameAt) return;
        if (OpenedBlockContainsPosition())
        {
            CancelStill();
            Still.Visibility = Visibility.Collapsed;
            try { player.PlaybackSession.Position = PreviewPosition; }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            FinishLivePreview(previewStream!);
        }
        else if (HasVisualEditsAtPlayhead())
        {
            CancelStill();
        }
        else
        {
            if (stillRequest != null) return;
            RequestStill(duringScrub: true);
        }
        nextScrubFrameAt = now + 64;
        scrubFramePosition = document.Position;
    }

    private void EndScrub()
    {
        if (!scrubbing) return;
        scrubTimer.Stop();
        scrubbing = false;
        CancelStill();
        SeekPreview();
        UpdateTransport();
        RefreshMotionInspector();
    }

    private bool HasVisualEditsAtPlayhead()
    {
        int index = document.At(document.Position);
        return index < 0 || (document.Sequence.Segments[index].VideoRemoved ||
            document.Sequence.Segments[index].Effects with { AspectLocked = true } != VideoAdjustment.Default ||
            document.Sequence.Segments[index].Appearance != LayerAppearance.Default ||
            !document.Sequence.Segments[index].Keyframes.IsEmpty ||
            document.Sequence.Segments[index].VideoEffects.Any(effect => effect.Enabled) ||
            document.Sequence.Elements.Any(item => item.Kind != ElementKind.Audio &&
                item.Start <= document.Position && item.End > document.Position));
    }

    private TimeSpan PreviewPosition => TimeSpan.FromTicks(Math.Min(document.Position.Ticks, Math.Max(0, document.Duration.Ticks - 1)));

    private bool OpenedBlockContainsPosition() => !closed && proxyOpened && previewStream != null && previewStream.IsReadyAt(document.Position);

    private bool PreviewMatches(EditPreviewStream stream)
    {
        var sequence = document.Sequence;
        return stream.Divisor == previewDivisor && stream.Sequence.Segments == sequence.Segments &&
            stream.Sequence.Elements == sequence.Elements && stream.Sequence.Canvas == sequence.Canvas &&
            stream.Sequence.TimelineLength == sequence.TimelineLength;
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        if (closed || document.Duration <= TimeSpan.Zero) return;
        CancelStill();
        if (playWhenReady)
        {
            playWhenReady = false;
            player.Pause();
            if (proxyOpened) document.Seek(player.PlaybackSession.Position);
        }
        else
        {
            if (document.Position >= document.Duration) SeekTo(TimeSpan.Zero);
            playWhenReady = true;
            if (mixAwaitingPlayback || previewStream == null) RefreshPreview();
            else if (proxyOpened) player.Play();
        }
        UpdateTransport();
    }

    private void RefreshPreview(bool prewarm = true)
    {
        mixAwaitingPlayback = false;
        bool hasMedia = document.Duration > TimeSpan.Zero;
        if (hasMedia && previewStream is { } current && PreviewMatches(current) && current.IsReadyAt(document.Position))
        {
            if (proxyOpened)
            {
                if (Math.Abs((player.PlaybackSession.Position - PreviewPosition).TotalMilliseconds) > 50)
                    player.PlaybackSession.Position = PreviewPosition;
                if (playWhenReady) player.Play();
            }
            return;
        }
        if (hasMedia && pendingPreview is { } pending && PreviewMatches(pending) &&
            pending.InitialWindow == PreviewWindow.StartAt(document.Duration, document.Position)) return;

        var resume = playWhenReady;
        ClearProxy(holdPicture: hasMedia);
        playWhenReady = resume && hasMedia;
        UpdateViewportTransform();
        if (!hasMedia || closed)
        {
            CancelStill();
            Still.Source = null;
            ClearLivePreview();
            return;
        }
        if (!HasVisualEditsAtPlayhead()) RequestStill();
        if (prewarm || playWhenReady) _ = PreparePreviewAsync(PreviewPosition, eager: playWhenReady);
    }

    private async Task PreparePreviewAsync(TimeSpan position, bool eager)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        previewRequest = request;
        EditPreviewStream? stream = null;
        try
        {
            stream = new EditPreviewStream(previewCache, document.Sequence, previewDivisor, position);
            pendingPreview = stream;
            if (!eager) await Task.Delay(150, request.Token);
            Status.Text = L("Preparing");
            CancelPreview.Visibility = Visibility.Visible;
            await stream.PrepareAsync(position).WaitAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (closed) return;
            stream.SetInitialPosition(PreviewPosition);
            stream.Warm(position);
            player.Source = stream.Source;
            previewStream = stream;
            RetirePreview(heldPreview);
            heldPreview = null;
            Status.Text = "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!closed && !request.IsCancellationRequested)
            {
                Log.Error($"Preparing editor preview at {position}", ex);
                playWhenReady = false;
                Status.Text = L("PreviewFailed") + " " + ex.Message;
                UpdateTransport();
            }
        }
        finally
        {
            if (ReferenceEquals(previewRequest, request))
            {
                previewRequest = null;
                pendingPreview = null;
                if (!closed) CancelPreview.Visibility = Visibility.Collapsed;
            }
            if (!ReferenceEquals(previewStream, stream) && !ReferenceEquals(heldPreview, stream)) RetirePreview(stream);
        }
    }

    private void CancelPreviewClick(object sender, RoutedEventArgs e)
    {
        playWhenReady = false;
        ClearProxy(holdPicture: true);
        Status.Text = "";
    }

    private async void RequestStill(bool duringScrub = false)
    {
        CancelStill();
        int index = document.At(document.Position);
        if (index < 0) { Still.Source = null; return; }
        var s = document.Sequence.Segments[index];
        var t = s.SourceAt(document.Position - document.StartOf(index));
        if (t >= s.Out) t = s.Out - TimeSpan.FromTicks(Math.Min(s.Duration.Ticks,
            TimeSpan.FromSeconds(1 / s.Source.FrameRate).Ticks));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        stillRequest = request;
        try
        {
            if (!duringScrub) await Task.Delay(35, request.Token);
            var image = await MonitorFrameAsync(s.Source, t, request.Token);
            if (!request.IsCancellationRequested && !OpenedBlockContainsPosition() && !HasVisualEditsAtPlayhead())
            {
                Still.Source = image;
                Still.Visibility = Visibility.Visible;
                DiscardHeldLivePicture();
                if (!scrubbing) UpdateViewportTransform();
            }
            if (duringScrub) return;
            await Task.Delay(140, request.Token);
            if (!proxyOpened && previewRequest == null)
            {
                var next = t + TimeSpan.FromSeconds(1 / s.Source.FrameRate);
                if (next < s.Out) await MonitorFrameAsync(s.Source, next, request.Token);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed && !request.IsCancellationRequested) Status.Text = L("PreviewFailed") + " " + ex.Message; }
        finally { if (ReferenceEquals(stillRequest, request)) stillRequest = null; }
    }

    private async Task<BitmapImage> MonitorFrameAsync(SourceMedia source, TimeSpan position, CancellationToken token)
    {
        double frame = Math.Floor(position.TotalSeconds * source.FrameRate + .00001);
        var timestamp = TimeSpan.FromSeconds(frame / source.FrameRate);
        int divisor = previewDivisor;
        var key = (source.Path, timestamp.Ticks, divisor);
        if (monitorFrames.TryGetValue(key, out var cached)) return cached;
        int width = Math.Max(2, source.Width / divisor), height = Math.Max(2, source.Height / divisor);
        var bytes = await Task.Run(() => renderer.FrameAsync(source, timestamp, width, height, token), token);
        token.ThrowIfCancellationRequested();
        var image = await DecodeAsync(bytes);
        token.ThrowIfCancellationRequested();
        long pixels = (long)image.PixelWidth * image.PixelHeight;
        while (monitorFrames.Count > 0 && (monitorFrames.Count >= 8 || pixels +
            monitorFrames.Values.Sum(frame => (long)frame.PixelWidth * frame.PixelHeight) > 12_000_000))
            monitorFrames.Remove(monitorFrames.Keys.First());
        monitorFrames[key] = image;
        return image;
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] bytes, BitmapImage? target = null)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var image = target ?? new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }

    private void CancelStill()
    {
        stillRequest?.Cancel();
        stillRequest = null;
    }

    private void OnPlayerMediaOpened(MediaPlayer sender, object args)
    {
        if (closed) return;
        IMediaPlaybackSource? source;
        try { source = sender.Source; }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || previewStream == null || !Equals(source, previewStream.Source) || proxyOpened) return;
            proxyOpened = true;
            if (scrubbing && !OpenedBlockContainsPosition()) return;
            Still.Visibility = Visibility.Collapsed;
            FinishLivePreview(previewStream);
            if (playWhenReady)
            {
                try { player.Play(); }
                catch (COMException) { }
                catch (ObjectDisposedException) { }
            }
            UpdateTransport();
        });
    }

    private void OnPlayerMediaEnded(MediaPlayer sender, object args)
    {
        if (closed) return;
        IMediaPlaybackSource? source;
        try { source = sender.Source; }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || previewStream == null || !Equals(source, previewStream.Source) || !playWhenReady) return;
            document.Seek(previewStream.Sequence.Duration);
            playWhenReady = false;
            try { player.Pause(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            UpdateTransport();
        });
    }

    private void OnPlayerSeekCompleted(MediaPlaybackSession session, object args)
    {
        if (closed) return;
        TimeSpan observed;
        IMediaPlaybackSource? source;
        try
        {
            observed = session.Position;
            source = player.Source;
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && previewStream != null && Equals(source, previewStream.Source) &&
                (observed - PreviewPosition).Duration() <= TimeSpan.FromMilliseconds(70))
            {
                viewportSeekPending = false;
                UpdateViewportTransform();
            }
        });
    }

    private void OnPlayerMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs e)
    {
        if (closed) return;
        IMediaPlaybackSource? source;
        string message;
        try
        {
            source = sender.Source;
            message = e.ErrorMessage;
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || previewStream == null || !Equals(source, previewStream.Source)) return;
            ClearProxy(holdPicture: true);
            Status.Text = L("PreviewFailed") + " " + message;
            UpdateTransport();
        });
    }

    private static void RetirePreview(EditPreviewStream? stream)
    {
        if (stream == null) return;
        // Stop buffering and drop sample memory immediately, then defer closing the WinRT
        // MediaSource so MediaPlayer / RTMediaFrame finishes switching pipelines without RO_E_CLOSED.
        stream.StopBuffering();
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            stream.Dispose();
        });
    }

    private void ClearProxy(bool holdPicture = false)
    {
        viewportSeekRevision++;
        viewportSeekPending = false;
        playWhenReady = false;
        previewRequest?.Cancel();
        previewRequest = null;
        pendingPreview?.StopBuffering();
        pendingPreview = null;
        if (!closed) CancelPreview.Visibility = Visibility.Collapsed;
        try { player.Pause(); }
        catch (COMException) { }
        catch (ObjectDisposedException) { }
        if (holdPicture && proxyOpened)
        {
            var previousHeld = heldPreview;
            heldPreview = previewStream;
            heldPreview?.StopBuffering();
            if (!ReferenceEquals(previousHeld, heldPreview)) RetirePreview(previousHeld);
        }
        else if (!holdPicture || previewStream != null)
        {
            try { player.Source = null; }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            RetirePreview(previewStream);
            RetirePreview(heldPreview);
            heldPreview = null;
        }
        proxyOpened = false;
        previewStream = null;
    }

    private async void OnClosed(object sender, WindowEventArgs e)
    {
        try
        {
            closed = true;
            AppWindow.Closing -= OnEditorClosing;
            loc.LanguageChanged -= OnLanguageChanged;
            try
            {
                player.MediaOpened -= OnPlayerMediaOpened;
                player.MediaEnded -= OnPlayerMediaEnded;
                player.PlaybackSession.SeekCompleted -= OnPlayerSeekCompleted;
                player.MediaFailed -= OnPlayerMediaFailed;
            }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            lifetime.Cancel();
            timer.Stop();
            scrubTimer.Stop();
            timelineDrawTimer.Stop();
            ClearProxy();
            Monitor.SetMediaPlayer(null);
            // Give RTMediaFrame / MediaPlayerElement a beat to detach from the MediaPlayer before closing it.
            await Task.Delay(200);
            try { player.Dispose(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            await previewCache.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Editor OnClosed", ex);
        }
    }
}
