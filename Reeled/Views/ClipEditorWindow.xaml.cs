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
    private readonly DispatcherTimer scrubTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly GameClip? initialClip;
    private readonly string? initialProject;
    private readonly TimeSpan? initialPosition;
    private readonly (TimeSpan Start, TimeSpan Length)? initialRange;
    private readonly ShareDestination? destination;
    private CancellationTokenSource? previewRequest;
    private CancellationTokenSource? stillRequest;
    private readonly Dictionary<(string Path, long Ticks, int Divisor), BitmapImage> monitorFrames = new();
    private MediaPlaybackList? previewList;
    private QueuedPreview? playingItem, queuedItem;
    private MediaPlaybackList? heldPreviewList;
    private QueuedPreview? heldPlayingItem, heldQueuedItem;
    private int previewDivisor = 1;
    private readonly EditPreviewCache previewCache;
    private ViewportBlock? desiredPreview;
    private ViewportBlock? openedBlock;
    private CancellationTokenSource? prefetchRequest;
    private string? prefetchKey;
    private string? openedPreviewKey;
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
                (Math.Abs(lastViewportWidth - TimelineViewportWidth) > .5 ||
                 Math.Abs(lastViewportHeight - TimelineScroll.ViewportHeight) > .5))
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
        player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || previewList == null || proxyOpened || openedBlock == null) return;
            proxyOpened = true;
            if (scrubbing && !OpenedBlockContainsPosition()) return;
            if (document.Position >= openedBlock.Start && document.Position <= openedBlock.End)
                player.PlaybackSession.Position = document.Position - openedBlock.Start;
            Still.Visibility = Visibility.Collapsed;
            FinishLivePreview(openedBlock!);
            if (playWhenReady) player.Play();
            PrefetchNext();
            UpdateTransport();
        });
        player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !proxyOpened || queuedItem != null || openedBlock is not { } block) return;
            document.Seek(block.End);
            if (playWhenReady && block.End < document.Sequence.Duration)
                RefreshPreview(prewarm: true);
            else
            {
                playWhenReady = false;
                player.Pause();
            }
            UpdateTransport();
        });
        player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (closed || previewList == null) return;
            string? failedKey = openedPreviewKey;
            ClearProxy();
            Status.Text = L("PreviewFailed") + " " + e.ErrorMessage;
            if (failedKey == null) return;
            await previewRenderGate.WaitAsync();
            try { if (!closed) previewCache.Invalidate(failedKey); }
            finally { previewRenderGate.Release(); }
        });
        timer.Tick += (_, _) =>
        {
            if (!proxyOpened || player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing) return;
            document.Seek(openedBlock!.Start + player.PlaybackSession.Position);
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
        Root.Loaded -= OnLoaded;
        ready = true;
        timer.Start();
        RefreshView();
        if (initialProject != null)
            await ReadProjectAsync(initialProject);
        else if (initialClip != null)
            await AppendAsync([initialClip], initialRange, initialPosition);
        if (initialRange == null) cleanSequence = document.Sequence;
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
        if (segments.Count > 0 && document.Position.TotalSeconds * scale >= TimelineScroll.HorizontalOffset + TimelineViewportWidth)
            ScrollTimelineTo(document.Position.TotalSeconds * scale - TimelineViewportWidth * .15);
        if (Play.IsEnabled) Play.Focus(FocusState.Programmatic);
        Status.Text = string.Join(Environment.NewLine, failures);
    }

    private async void AddClick(object sender, RoutedEventArgs e) => await ShowAddMediaAsync();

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
        bool hasMedia = !document.Sequence.Segments.IsEmpty;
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
        if (!linkedSelection && selectedAudio is int track && document.Selected is { } segment)
        {
            CommitMix(track, segment.Tracks[track] with { Muted = true, Solo = false });
            BuildTrackHeaders();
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
        var playing = proxyOpened && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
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
        int index = document.At(document.Position);
        if (index < 0) return;
        double fps = document.Sequence.Segments[index].Source.FrameRate;
        player.Pause();
        playWhenReady = false;
        SeekTo(document.Position + TimeSpan.FromSeconds(direction / Math.Max(1, fps)));
    }

    private sealed record ViewportBlock(TimeSpan Start, TimeSpan End, EditPreviewCache.Plan Plan);
    private sealed record QueuedPreview(ViewportBlock Block, MediaSource Source, MediaPlaybackItem Item);
    private bool playWhenReady;
    private bool mixAwaitingPlayback;
    private readonly SemaphoreSlim previewRenderGate = new(1);

    private ViewportBlock BlockAt(TimeSpan position)
    {
        var (start, sequence) = PreviewWindow.At(document.Sequence, position);
        return new(start, start + sequence.Duration, EditPreviewCache.Describe(sequence, previewDivisor));
    }

    private void SeekTo(TimeSpan time)
    {
        if (time != document.Position) ClearLivePreview(preservePicture: true);
        document.Seek(time);
        SeekPreview();
        UpdateTransport();
    }

    private void SeekPreview()
    {
        if (OpenedBlockContainsPosition())
        {
            CancelStill();
            Still.Visibility = Visibility.Collapsed;
            player.PlaybackSession.Position = document.Position - openedBlock!.Start;
            FinishLivePreview(openedBlock);
        }
        else
            RefreshPreview(prewarm: HasVisualEditsAtPlayhead());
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
            player.PlaybackSession.Position = document.Position - openedBlock!.Start;
            FinishLivePreview(openedBlock);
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
    }

    private bool HasVisualEditsAtPlayhead()
    {
        int index = document.At(document.Position);
        return index >= 0 && (document.Sequence.Segments[index].Effects with { AspectLocked = true } != VideoAdjustment.Default ||
            document.Sequence.Segments[index].VideoEffects.Any(effect => effect.Enabled) ||
            document.Sequence.Elements.Any(item => item.Kind != ElementKind.Audio &&
                item.Start <= document.Position && item.End > document.Position));
    }

    private bool OpenedBlockContainsPosition() => proxyOpened && openedBlock is { } block &&
        document.Position >= block.Start && (document.Position < block.End || block.End == document.Duration);

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        if (closed || document.Sequence.Segments.IsEmpty) return;
        CancelStill();
        if (document.Position >= document.Sequence.Duration) SeekTo(TimeSpan.Zero);
        playWhenReady = !playWhenReady;
        if (playWhenReady && mixAwaitingPlayback)
        {
            mixAwaitingPlayback = false;
            RefreshPreview(prewarm: true);
            if (!proxyOpened) { UpdateTransport(); return; }
        }
        if (proxyOpened)
        {
            if (playWhenReady) { player.Play(); PrefetchNext(); }
            else player.Pause();
        }
        else if (playWhenReady)
            RefreshPreview(prewarm: true);
        UpdateTransport();
    }

    private void RefreshPreview(bool prewarm = true)
    {
        mixAwaitingPlayback = false;
        var next = document.Sequence.Segments.IsEmpty ? null : BlockAt(document.Position);
        bool same = next?.Plan.Key == desiredPreview?.Plan.Key && next?.Start == desiredPreview?.Start;
        if (!same)
        {
            var resume = playWhenReady;
            ClearProxy(next?.Plan.Key, holdPicture: next != null);
            playWhenReady = resume && next != null;
            desiredPreview = next;
        }
        if (next == null || closed)
        {
            CancelStill();
            Still.Source = null;
            ClearLivePreview();
            return;
        }
        if (proxyOpened)
        {
            VerifyQueuedPreview(next);
            var position = document.Position - next.Start;
            if (Math.Abs((player.PlaybackSession.Position - position).TotalMilliseconds) > 50)
                player.PlaybackSession.Position = position;
            if (playWhenReady) PrefetchNext();
            return;
        }
        if (previewList != null || previewRequest != null) return;
        if (!HasVisualEditsAtPlayhead()) RequestStill();

        if (previewRenderGate.Wait(0))
        {
            try
            {
                if (previewCache.Find(next.Plan.Key) is string cached)
                {
                    OpenPreview(next, cached);
                    return;
                }
            }
            finally { previewRenderGate.Release(); }
        }
        if (prewarm || playWhenReady) _ = PreparePreviewAsync(next, eager: playWhenReady);
    }

    private async Task PreparePreviewAsync(ViewportBlock block, bool eager)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        previewRequest = request;
        try
        {
            if (!eager) await Task.Delay(220, request.Token);
            CancelPreview.Visibility = Visibility.Visible;
            Status.Text = L("Preparing");
            await previewRenderGate.WaitAsync(request.Token);
            string output;
            try { output = await Task.Run(() => previewCache.PrepareAsync(block.Plan, null, request.Token), request.Token); }
            finally
            {
                try { previewCache.Prune(block.Plan.Key, openedPreviewKey ?? heldPlayingItem?.Block.Plan.Key); }
                finally { previewRenderGate.Release(); }
            }
            request.Token.ThrowIfCancellationRequested();
            OpenPreview(block, output);
            Status.Text = "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) Status.Text = L("PreviewFailed") + " " + ex.Message; }
        finally
        {
            if (ReferenceEquals(previewRequest, request))
            {
                previewRequest = null;
                if (!closed) CancelPreview.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async void PrefetchNext()
    {
        if (openedBlock is not { } current || previewList is not { } list || current.End >= document.Sequence.Duration ||
            queuedItem != null || prefetchRequest != null || closed) return;
        var next = BlockAt(current.End);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        prefetchRequest = request;
        prefetchKey = next.Plan.Key;
        try
        {
            await previewRenderGate.WaitAsync(request.Token);
            string path;
            try
            {
                path = await Task.Run(() => previewCache.PrepareAsync(next.Plan, null, request.Token), request.Token);
                previewCache.Prune(next.Plan.Key, openedPreviewKey);
            }
            finally { previewRenderGate.Release(); }
            if (!request.IsCancellationRequested && ReferenceEquals(previewList, list) && ReferenceEquals(openedBlock, current))
            {
                queuedItem = CreatePlaybackItem(next, path);
                list.Items.Add(queuedItem.Item);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error("Editor preview prefetch", ex); }
        finally
        {
            if (ReferenceEquals(prefetchRequest, request))
            {
                prefetchRequest = null;
                prefetchKey = null;
            }
        }
    }

    private void OpenPreview(ViewportBlock block, string path)
    {
        var list = new MediaPlaybackList { MaxPrefetchTime = PreviewWindow.Length, MaxPlayedItemsToKeepOpen = 0 };
        list.CurrentItemChanged += (sender, args) =>
        {
            var item = args.NewItem;
            DispatcherQueue.TryEnqueue(() => AdvancePreview(sender, item));
        };
        playingItem = CreatePlaybackItem(block, path);
        list.Items.Add(playingItem.Item);
        openedBlock = block;
        openedPreviewKey = block.Plan.Key;
        previewList = list;
        player.Source = list;
        ReleaseHeldPreview();
    }

    private static QueuedPreview CreatePlaybackItem(ViewportBlock block, string path)
    {
        var source = MediaSource.CreateFromUri(new Uri(path));
        return new(block, source, new MediaPlaybackItem(source, TimeSpan.Zero, block.End - block.Start));
    }

    private void AdvancePreview(MediaPlaybackList list, MediaPlaybackItem? item)
    {
        if (closed || !ReferenceEquals(previewList, list) || queuedItem is not { } next ||
            !Equals(item, next.Item)) return;
        var previous = playingItem!;
        playingItem = next;
        queuedItem = null;
        openedBlock = next.Block;
        desiredPreview = next.Block;
        openedPreviewKey = next.Block.Plan.Key;
        document.Seek(next.Block.Start);
        list.Items.Remove(previous.Item);
        previous.Source.Dispose();
        if (playWhenReady) PrefetchNext();
        UpdateTransport();
    }

    private void VerifyQueuedPreview(ViewportBlock current)
    {
        if (prefetchRequest == null && queuedItem == null) return;
        var next = current.End < document.Sequence.Duration ? BlockAt(current.End) : null;
        if (next != null && next.Plan.Key == (queuedItem?.Block.Plan.Key ?? prefetchKey)) return;
        prefetchRequest?.Cancel();
        prefetchRequest = null;
        prefetchKey = null;
        if (queuedItem is not { } queued) return;
        queuedItem = null;
        previewList?.Items.Remove(queued.Item);
        queued.Source.Dispose();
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
        var t = s.In + document.Position - document.StartOf(index);
        if (t >= s.Out) t = TimeSpan.FromTicks(Math.Max(s.In.Ticks, s.Out.Ticks - TimeSpan.TicksPerSecond / 25));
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

    private void CancelStill()
    {
        stillRequest?.Cancel();
        stillRequest = null;
    }

    private void ClearProxy(string? retainPrefetch = null, bool holdPicture = false)
    {
        playWhenReady = false;
        previewRequest?.Cancel();
        previewRequest = null;
        if (prefetchRequest != null && (retainPrefetch == null || prefetchKey != retainPrefetch))
        {
            prefetchRequest.Cancel();
            prefetchRequest = null;
            prefetchKey = null;
        }
        if (!closed) CancelPreview.Visibility = Visibility.Collapsed;
        player.Pause();
        if (holdPicture && proxyOpened)
        {
            heldPreviewList = previewList;
            heldPlayingItem = playingItem;
            heldQueuedItem = queuedItem;
        }
        else if (!holdPicture || previewList != null)
        {
            player.Source = null;
            previewList?.Items.Clear();
            playingItem?.Source.Dispose();
            queuedItem?.Source.Dispose();
            ReleaseHeldPreview();
        }
        proxyOpened = false;
        previewList = null;
        playingItem = queuedItem = null;
        openedPreviewKey = null;
        openedBlock = null;
    }

    private void ReleaseHeldPreview()
    {
        heldPreviewList?.Items.Clear();
        heldPlayingItem?.Source.Dispose();
        heldQueuedItem?.Source.Dispose();
        heldPreviewList = null;
        heldPlayingItem = heldQueuedItem = null;
    }

    private async void OnClosed(object sender, WindowEventArgs e)
    {
        closed = true;
        AppWindow.Closing -= OnEditorClosing;
        loc.LanguageChanged -= OnLanguageChanged;
        lifetime.Cancel();
        timer.Stop();
        scrubTimer.Stop();
        timelineDrawTimer.Stop();
        ClearProxy();
        Monitor.SetMediaPlayer(null);
        player.Dispose();
        await previewRenderGate.WaitAsync();
        previewCache.Dispose();
        previewRenderGate.Release();
        lifetime.Dispose();
    }
}
