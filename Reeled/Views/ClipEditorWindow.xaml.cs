using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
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
    private readonly EditorAudioEngine audioEngine;
    private readonly EditorGpuCompositor compositor;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer scrubTimer = new() { Interval = TimeSpan.FromMilliseconds(24) };
    private readonly GameClip? initialClip;
    private readonly string? initialProject, initialDraft;
    private readonly TimeSpan? initialPosition;
    private readonly (TimeSpan Start, TimeSpan Length)? initialRange;
    private readonly ShareDestination? destination;
    private int previewDivisor = 1;
    private bool ready, loading, playing, closed, exportDialogOpen;
    private bool scrubbing, spaceCaptured;
    private TimeSpan? scrubFramePosition;
    private long nextScrubFrameAt;

    public ClipEditorWindow(GameClip? clip = null, TimeSpan? position = null,
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null, string? projectFile = null, string? draftFile = null)
    {
        initialClip = clip;
        initialProject = openingProject = projectFile;
        initialDraft = draftFile;
        initialPosition = position;
        initialRange = range;
        this.destination = destination;
        projectPanelOpen = projectFile != null || draftFile != null;
        audioEngine = new EditorAudioEngine(renderer);
        InitializeComponent();
        compositor = new EditorGpuCompositor(renderer, DispatcherQueue,
            () => { if (!closed) PreviewCanvas?.Invalidate(); },
            () => { if (!closed) UpdateViewportTransform(); });
        audioEngine.PlaybackEnded += OnAudioPlaybackEnded;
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
            if (pendingTimelineOffset.HasValue) ApplyTimelineScroll();
            if (pendingElementScroll.HasValue) ApplyElementScroll();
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
            Helpers.Tip.Set(Status, string.IsNullOrEmpty(Status.Text) ? null : Status.Text));
        Activated += (_, e) =>
        {
            Root.RequestedTheme = App.CurrentTheme;
            if (e.WindowActivationState != WindowActivationState.Deactivated) CursorHelper.RestoreGlobalCursor();
        };
        Root.SizeChanged += (_, _) => ApplyLayout();
        Closed += OnClosed;
        timer.Tick += (_, _) =>
        {
            if (closed || !playing) return;
            var pos = audioEngine.Position;
            if (document.Duration > TimeSpan.Zero && pos >= document.Duration)
            {
                document.Seek(document.Duration);
                PausePlayback();
                return;
            }
            document.Seek(pos);
            compositor.SyncDecoders(ActivePreviewSequence, pos, playing: true);
            PreviewCanvas?.Invalidate();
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
        LayerUp.Label = L("LayerUp"); LayerDown.Label = L("LayerDown"); AddKeyframeButton.Label = L("AddKeyframe");
        LinkSelection.Label = L(linkedSelection ? "Unlink" : "Link");
        LinkSelection.IsChecked = linkedSelection;
        ZoomOut.Label = L("ZoomOut"); ZoomIn.Label = L("ZoomIn"); Fit.Label = L("Fit");
        EmptyPrompt.Content = L("Empty");
        AutomationProperties.SetName(Seek, L("Playhead"));
        foreach (var button in new[] { Split, Remove, Earlier, Later, LayerUp, LayerDown, AddKeyframeButton, ZoomOut, ZoomIn, Fit })
            Describe(button, button.Label);
        Describe(LinkSelection, ShortcutTip(linkedSelection ? "Unlink" : "Link", "Ctrl+L"));
        Describe(Split, ShortcutTip("Split", "C"));
        Describe(Remove, ShortcutTip("Remove", "Del"));
        Describe(FullscreenButton, ShortcutTip(previewFullscreen ? "ExitFullscreen" : "Fullscreen", "F"));
        AutomationProperties.SetName(TimelineScroll, L("Timeline"));
        AutomationProperties.SetHelpText(TimelineScroll, L("TimelineWheelTip"));
        Helpers.Tip.Set(ZoomIn, L("ZoomIn") + " · " + L("TimelineWheelTip"));
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        localize();
        RefreshSettings(force: true);
        Helpers.Tip.Set(Play, null);
        Helpers.Tip.Set(AspectLock, null);
        RefreshView();
    });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Root.Loaded -= OnLoaded;
            ready = true;
            RefreshView();
            if (initialDraft != null)
                await ReadDraftAsync(initialDraft);
            else if (initialProject != null)
                await ReadProjectAsync(initialProject);
            else if (initialClip != null)
                await AppendAsync([initialClip], initialRange, initialPosition);
            if (closed) return;
            if (initialRange == null && initialDraft == null) cleanSequence = document.Sequence;
            StartDrafts();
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
        var element = SelectedElement();
        Add.IsEnabled = !loading;
        Undo.IsEnabled = !loading && document.CanUndo;
        Redo.IsEnabled = !loading && document.CanRedo;
        bool hasMedia = document.Duration > TimeSpan.Zero;
        Export.IsEnabled = Play.IsEnabled = Seek.IsHitTestVisible = !loading && hasMedia;
        Remove.IsEnabled = !loading && (selected != null || element != null);
        bool editVideo = !loading && selected != null && (linkedSelection || selectedAudio is null);
        Split.IsEnabled = editVideo;
        Earlier.IsEnabled = editVideo && document.Selection > 0;
        Later.IsEnabled = editVideo && document.Selection < document.Sequence.Segments.Length - 1;
        LayerUp.IsEnabled = !loading && element != null && LayerDrop(element, 0).Delta < 0;
        LayerDown.IsEnabled = !loading && element != null && LayerDrop(element, TimelineContentHeight).Delta > 0;
        AddKeyframeButton.IsEnabled = !loading && hasMedia && SelectedMotionTarget() != null;
        LinkSelection.IsEnabled = !loading && hasMedia;
        LinkSelection.IsChecked = linkedSelection;
        LinkSelection.Label = L(linkedSelection ? "Unlink" : "Link");
        Describe(LinkSelection, ShortcutTip(linkedSelection ? "Unlink" : "Link", "Ctrl+L"));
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
    private void LinkSelectionClick(object sender, RoutedEventArgs e) => ToggleLinkedSelection();
    private void LayerUpClick(object sender, RoutedEventArgs e)
    {
        if (SelectedElement() is { } item) MoveTimelineLayer(item, -1);
    }
    private void LayerDownClick(object sender, RoutedEventArgs e)
    {
        if (SelectedElement() is { } item) MoveTimelineLayer(item, 1);
    }
    private void AddKeyframeClick(object sender, RoutedEventArgs e)
    {
        if (SelectedMotionTarget() is { } motion) ToggleKeyframe(motion);
    }

    private void ExportClick(object sender, RoutedEventArgs e) => ShowSettingsPanel(!settingsOpen || settingsPage != 1, 1);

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
        string glyph = playing ? "\uE769" : "\uE768";
        if (PlayIcon.Glyph == glyph && ToolTipService.GetToolTip(Play) != null) return;
        PlayIcon.Glyph = glyph;
        AutomationProperties.SetName(Play, playing ? L("Pause") : L("Play"));
        Helpers.Tip.Set(Play, ShortcutTip(playing ? "Pause" : "Play", "Space"));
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
        PausePlayback();
        SeekTo(document.Position + TimeSpan.FromSeconds(direction / Math.Max(1, fps)));
    }

    private void OnPreviewCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        compositor.ResetGpuResources();
        if (!closed) sender.Invalidate();
    }

    private void OnPreviewCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (closed) return;
        compositor.Draw(sender, args, ActivePreviewSequence, document.Position, previewDivisor, playing,
            liveElement, liveTransformOverride, inspectorOpacity);
    }

    private void OnAudioPlaybackEnded()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !playing) return;
            document.Seek(document.Duration);
            PausePlayback();
        });
    }

    private void PausePlayback()
    {
        if (!playing)
        {
            audioEngine.Pause();
            compositor.PauseAllVideos();
            return;
        }
        playing = false;
        timer.Stop();
        audioEngine.Pause();
        compositor.PauseAllVideos();
        if (!closed)
        {
            PreviewCanvas?.Invalidate();
            UpdateTransport();
        }
    }

    private void SeekTo(TimeSpan time)
    {
        if (time != document.Position) ClearLivePreview(preservePicture: true);
        document.Seek(time);
        audioEngine.Seek(document.Position);
        compositor.SyncDecoders(ActivePreviewSequence, document.Position, playing);
        PreviewCanvas?.Invalidate();
        UpdateTransport();
        RefreshMotionInspector();
    }

    private void BeginScrub()
    {
        if (scrubbing) return;
        ClearLivePreview(preservePicture: true);
        PausePlayback();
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
        compositor.SyncDecoders(document.Sequence, document.Position, playing: false);
        PreviewCanvas?.Invalidate();
        nextScrubFrameAt = now + 24;
        scrubFramePosition = document.Position;
    }

    private void EndScrub()
    {
        if (!scrubbing) return;
        scrubTimer.Stop();
        scrubbing = false;
        audioEngine.Seek(document.Position);
        compositor.SyncDecoders(ActivePreviewSequence, document.Position, playing: false);
        PreviewCanvas?.Invalidate();
        UpdateTransport();
        RefreshMotionInspector();
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        if (closed || document.Duration <= TimeSpan.Zero) return;
        if (playing)
        {
            document.Seek(audioEngine.Position);
            PausePlayback();
            return;
        }
        if (document.Position >= document.Duration)
        {
            ClearLivePreview(preservePicture: true);
            document.Seek(TimeSpan.Zero);
            audioEngine.Seek(TimeSpan.Zero);
        }
        playing = true;
        compositor.SyncDecoders(ActivePreviewSequence, document.Position, playing: true);
        _ = audioEngine.PlayAsync(document.Position);
        timer.Start();
        PreviewCanvas?.Invalidate();
        UpdateTransport();
    }

    private void RefreshPreview(bool prewarm = true)
    {
        if (closed) return;
        bool hasMedia = document.Duration > TimeSpan.Zero;
        if (!hasMedia)
        {
            PausePlayback();
            ClearLivePreview();
            audioEngine.SetSequence(document.Sequence);
            compositor.PauseAllVideos();
            PreviewCanvas?.Invalidate();
            UpdateViewportTransform();
            return;
        }
        audioEngine.SetSequence(document.Sequence);
        compositor.SyncDecoders(ActivePreviewSequence, document.Position, playing);
        PreviewCanvas?.Invalidate();
        UpdateViewportTransform();
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] bytes, BitmapImage? target = null)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var image = target ?? new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }

    private void OnClosed(object sender, WindowEventArgs e)
    {
        try
        {
            closed = true;
            AppWindow.Closing -= OnEditorClosing;
            loc.LanguageChanged -= OnLanguageChanged;
            audioEngine.PlaybackEnded -= OnAudioPlaybackEnded;
            lifetime.Cancel();
            timer.Stop();
            draftTimer.Stop();
            scrubTimer.Stop();
            timelineDrawTimer.Stop();
            audioEngine.Dispose();
            compositor.Dispose();
            PreviewCanvas.RemoveFromVisualTree();
        }
        catch (Exception ex)
        {
            Log.Error("Editor OnClosed", ex);
        }
    }
}
