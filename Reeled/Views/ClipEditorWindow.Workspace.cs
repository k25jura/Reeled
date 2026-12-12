using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Reeled.Services;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private ILocalStorageService LayoutStorage => App.GetService<ILocalStorageService>();
    private double timelineHeight;
    private bool fitTimelineOnLoad;
    private double previousLaneHeight;
    private bool previewFullscreen;
    private uint? scrubPointer;
    private uint? timelineResizePointer;
    private double resizeStartY, resizeStartHeight;
    private int? selectedAudio;
    private bool linkedSelection = true;
    private bool panelClosing, settingsClosing;
    private Storyboard? panelAnimation, settingsAnimation, monitorLayoutAnimation;

    private void CenterEditorWindow()
    {
        var owner = App.Window is MainWindow main ? main.AppWindow.Id : AppWindow.Id;
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(owner, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min(1500, (int)(area.Width * .9));
        int height = Math.Min(980, (int)(area.Height * .9));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }

    private void ConfigureChrome()
    {
        var settings = LayoutStorage.CurrentSettings;
        snapTimeline = settings.EditorTimelineSnap;
        previewDivisor = settings.EditorPreviewDivisor is 1 or 2 or 4 or 8 ? settings.EditorPreviewDivisor : 1;
        timelineHeight = double.IsFinite(settings.EditorTimelineHeight) ? settings.EditorTimelineHeight : 250;
        exportDraft.Format = settings.EditorDefaultFormat == 1 ? Models.Editing.ExportContainer.WebM : Models.Editing.ExportContainer.Mp4;
        exportDraft.AudioBitrate = Math.Clamp(settings.EditorDefaultAudioBitrateKbps, 64, 512);
        exportDraft.BesideSource = settings.EditorExportBesideSource;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(EditorTitleBar);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        Root.ActualThemeChanged += (_, _) => ApplyCaptionTheme();
        ApplyCaptionTheme();
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "EditorIcon.ico");
        if (File.Exists(icon))
        {
            EditorTitleIcon.Source = new BitmapImage(new Uri("ms-appx:///Assets/EditorIcon.ico"));
            EditorTitleIcon.Visibility = Visibility.Visible;
            EditorTitleGlyph.Visibility = Visibility.Collapsed;
        }
        else icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        SetEditorTaskbarIdentity(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Undo.KeyboardAcceleratorPlacementMode = Redo.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        LaneGrid.PointerWheelChanged += TimelineWheel;
        TrackHeaders.PointerWheelChanged += TimelineWheel;
        Reeled.Helpers.CursorHelper.SetElementCursor(TimelineDivider,
            Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth));
        Lanes.RightTapped += TimelineContextMenu;
    }

    private void ApplyCaptionTheme()
    {
        var color = Root.ActualTheme == ElementTheme.Light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        AppWindow.TitleBar.ButtonForegroundColor = color;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = color;
    }

    private void ApplyLayout()
    {
        var inset = previewFullscreen ? 0 : 48;
        PreviewInset.Width = PreviewActionsColumn.Width = new GridLength(inset);
        ProjectSidebarHost.Width = ProjectPanelWidth;
        ProjectSpacer.Width = !previewFullscreen && projectPanelOpen ? ProjectPanelWidth : 0;
        ProjectActions.Visibility = previewFullscreen ? Visibility.Collapsed : Visibility.Visible;
        ProjectSidebar.Visibility = !previewFullscreen && (projectPanelOpen || panelClosing) ? Visibility.Visible : Visibility.Collapsed;
        ApplySettingsLayout();
        UpdateTimelinePanelHeight();
    }

    private double MonitorWidth(double left, double right) => Math.Max(1,
        MonitorRow.ActualWidth - MonitorRow.Padding.Left - MonitorRow.Padding.Right -
        PreviewInset.Width.Value - PreviewActionsColumn.Width.Value - left - right);

    private void AnimateSidebar(bool project, bool show)
    {
        var oldLeft = ProjectSpacer.Width;
        var oldWidth = MonitorWidth(oldLeft, SettingsSpacer.Width);
        var displayedLeft = oldLeft + ViewportLayoutMotion.TranslateX;
        var displayedWidth = oldWidth * ViewportLayoutMotion.ScaleX;
        var sidebar = project ? ProjectSidebar : SettingsSidebar;
        var slide = project ? ProjectSlide : SettingsSlide;
        double hiddenX = project ? -ProjectPanelWidth : SettingsPanelWidth;
        double from = sidebar.Visibility == Visibility.Visible ? slide.X : hiddenX;

        (project ? panelAnimation : settingsAnimation)?.Stop();
        monitorLayoutAnimation?.Stop();
        monitorLayoutAnimation = null;
        bool animate = !Motion.IsReduced && !previewFullscreen;
        if (project) panelClosing = animate && !show;
        else settingsClosing = animate && !show;
        ApplyLayout();

        if (!animate)
        {
            slide.X = 0;
            return;
        }

        var sidebarAnimation = new Storyboard();
        if (project) panelAnimation = sidebarAnimation;
        else settingsAnimation = sidebarAnimation;
        double duration = show ? Motion.Medium : Motion.Short;
        slide.X = from;
        sidebarAnimation.Children.Add(Motion.Spline(slide, "X", show ? 0 : hiddenX, duration, from: from));
        sidebarAnimation.Completed += (_, _) =>
        {
            if (!ReferenceEquals(sidebarAnimation, project ? panelAnimation : settingsAnimation)) return;
            if (project) { panelAnimation = null; panelClosing = false; }
            else { settingsAnimation = null; settingsClosing = false; }
            sidebarAnimation.Stop();
            slide.X = 0;
            ApplyLayout();
        };

        // Commit the column widths once. The compositor animates the old bounds to the new bounds.
        double width = MonitorWidth(ProjectSpacer.Width, SettingsSpacer.Width);
        var layoutAnimation = new Storyboard();
        monitorLayoutAnimation = layoutAnimation;
        foreach (var transform in new[] { ViewportLayoutMotion, TransportLayoutMotion })
        {
            layoutAnimation.Children.Add(Motion.Spline(transform, "TranslateX", 0, duration, from: displayedLeft - ProjectSpacer.Width));
            layoutAnimation.Children.Add(Motion.Spline(transform, "ScaleX", 1, duration, from: displayedWidth / width));
        }
        layoutAnimation.Completed += (_, _) =>
        {
            if (!ReferenceEquals(monitorLayoutAnimation, layoutAnimation)) return;
            monitorLayoutAnimation = null;
            layoutAnimation.Stop();
        };
        Motion.BeginExact(layoutAnimation);
        Motion.BeginExact(sidebarAnimation);
    }

    private double MaximumTimelineHeight => Math.Max(110, Root.ActualHeight - 200);

    private void UpdateTimelinePanelHeight()
    {
        if (fitTimelineOnLoad && Root.ActualHeight > 0) FitTimelineToTracks(openingProject: true);
        TimelineRow.Height = new GridLength(previewFullscreen ? 0 : Math.Clamp(timelineHeight, 110, MaximumTimelineHeight));
    }

    private double TimelineChromeHeight()
    {
        double commands = TimelineCommands.ActualHeight > 0 ? TimelineCommands.ActualHeight : 48;
        double panelInsets = TimelinePanel.Margin.Top + TimelinePanel.Margin.Bottom +
            TimelinePanel.Padding.Top + TimelinePanel.Padding.Bottom;
        double workspaceInsets = TimelineWorkspace.Margin.Top + TimelineWorkspace.Margin.Bottom +
            TimelineWorkspace.BorderThickness.Top + TimelineWorkspace.BorderThickness.Bottom;
        return Math.Ceiling(panelInsets + commands + workspaceInsets + 24);
    }

    private void FitTimelineToTracks(bool openingProject = false)
    {
        var laneHeight = document.Duration > TimeSpan.Zero ? TimelineContentHeight : 0;
        bool grew = laneHeight > previousLaneHeight;
        previousLaneHeight = laneHeight;
        if ((!openingProject && !grew) || laneHeight <= 0) return;
        if (Root.ActualHeight <= 0) { fitTimelineOnLoad = true; return; }
        fitTimelineOnLoad = false;
        double target = Math.Min(Math.Max(laneHeight + TimelineChromeHeight(), 156), MaximumTimelineHeight);
        if (openingProject || target > timelineHeight) timelineHeight = target;
        TimelineRow.Height = new GridLength(previewFullscreen ? 0 : Math.Clamp(timelineHeight, 110, MaximumTimelineHeight));
    }

    private void FullscreenClick(object sender, RoutedEventArgs e) => TogglePreviewFullscreen();

    private void TogglePreviewFullscreen()
    {
        monitorLayoutAnimation?.Stop();
        monitorLayoutAnimation = null;
        previewFullscreen = !previewFullscreen;
        var visibility = previewFullscreen ? Visibility.Collapsed : Visibility.Visible;
        TitleStrip.Visibility = TimelinePanel.Visibility = TimelineDivider.Visibility = PreviewActions.Visibility = visibility;
        MonitorRow.Padding = previewFullscreen ? new Thickness(16, 12, 16, 12) : new Thickness(12, 8, 12, 0);
        MonitorRow.RowSpacing = previewFullscreen ? 12 : 8;
        SetTitleBar(previewFullscreen ? null : EditorTitleBar);
        AppWindow.SetPresenter(previewFullscreen ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen :
            Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
        FullscreenIcon.Glyph = previewFullscreen ? "\uE73F" : "\uE740";
        Describe(FullscreenButton, ShortcutTip(previewFullscreen ? "ExitFullscreen" : "Fullscreen", "F"));
        ApplyLayout();
        UpdateViewportTransform();
    }

    private string PreviewResolutionLabel(int divisor) => divisor == 1 ? L("PreviewNative") : $"1/{divisor}";

    private void ShowPreviewResolutions(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        foreach (int divisor in new[] { 1, 2, 4, 8 })
        {
            var item = new RadioMenuFlyoutItem { GroupName = "EditorPreviewResolution", Text = PreviewResolutionLabel(divisor),
                IsChecked = divisor == previewDivisor };
            item.Click += async (_, _) =>
            {
                await ChangePreviewResolutionAsync(divisor);
                if (settingsPage == 0) RefreshSettings(force: true);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(PreviewResolution);
    }

    private async Task ChangePreviewResolutionAsync(int divisor)
    {
        if (divisor == previewDivisor) return;
        previewDivisor = divisor;
        Describe(PreviewResolution, $"{L("PreviewResolution")} · {PreviewResolutionLabel(divisor)}");
        RefreshPreview();
        var storage = LayoutStorage;
        storage.CurrentSettings.EditorPreviewDivisor = divisor;
        await storage.SaveSettingsAsync(storage.CurrentSettings);
    }

    private void TimelineDividerEntered(object sender, PointerRoutedEventArgs e) =>
        TimelineDividerHighlight.Opacity = timelineResizePointer.HasValue ? 1 : .6;

    private void TimelineDividerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!timelineResizePointer.HasValue) TimelineDividerHighlight.Opacity = 0;
    }

    private void TimelineDividerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (timelineResizePointer.HasValue || !e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed ||
            !TimelineDivider.CapturePointer(e.Pointer)) return;
        timelineResizePointer = e.Pointer.PointerId;
        resizeStartY = e.GetCurrentPoint(Root).Position.Y;
        resizeStartHeight = TimelineRow.ActualHeight;
        TimelineDividerHighlight.Opacity = 1;
        e.Handled = true;
    }

    private void TimelineDividerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != timelineResizePointer) return;
        timelineHeight = Math.Clamp(resizeStartHeight + resizeStartY - e.GetCurrentPoint(Root).Position.Y,
            110, MaximumTimelineHeight);
        UpdateTimelinePanelHeight();
        e.Handled = true;
    }

    private async void TimelineDividerReleased(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (e.Pointer.PointerId != timelineResizePointer) return;
            timelineResizePointer = null;
            TimelineDividerHighlight.Opacity = 0;
            TimelineDivider.ReleasePointerCapture(e.Pointer);
            var storage = LayoutStorage;
            storage.CurrentSettings.EditorTimelineHeight = timelineHeight;
            await storage.SaveSettingsAsync(storage.CurrentSettings);
        }
        catch (Exception ex) { Log.Error("Editor TimelineDividerReleased", ex); }
    }

    private void TimelineWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(TimelineScroll);
        if (document.Duration <= TimeSpan.Zero) return;
        bool zoom = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0;
        e.Handled = true;
        if (timelineItemPointer.HasValue) return;

        double offset = pendingTimelineOffset ?? TimelineScroll.HorizontalOffset;
        int delta = point.Properties.MouseWheelDelta;
        if (!zoom)
        {
            if ((e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0)
                TimelineScroll.ChangeView(null, Math.Clamp(TimelineScroll.VerticalOffset - delta * .8, 0, TimelineScroll.ScrollableHeight), null, true);
            else ScrollTimelineTo(offset + (point.Properties.IsHorizontalMouseWheel ? delta : -delta) * .8);
            return;
        }

        double x = Math.Clamp(point.Position.X, 0, TimelineViewportWidth);
        double anchor = (offset + x) / scale;
        SetTimelineScale(scale + fitScale * delta / 480d);
        ScrollTimelineTo(anchor * scale - x);
    }

    private void ScrubPressed(object sender, PointerRoutedEventArgs e)
    {
        if (document.Duration <= TimeSpan.Zero || !e.GetCurrentPoint(RulerInput).Properties.IsLeftButtonPressed ||
            !RulerInput.CapturePointer(e.Pointer)) return;
        scrubPointer = e.Pointer.PointerId;
        BeginScrub();
        ScrubMoved(sender, e);
    }

    private void ScrubMoved(object sender, PointerRoutedEventArgs e)
    {
        if (scrubPointer != e.Pointer.PointerId) return;
        MoveScrub(TimelineTime(e.GetCurrentPoint(Lanes).Position.X,
            (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Menu) == 0));
        e.Handled = true;
    }

    private void ScrubReleased(object sender, PointerRoutedEventArgs e)
    {
        ScrubMoved(sender, e);
        RulerInput.ReleasePointerCapture(e.Pointer);
        EndScrub();
    }

    private void ScrubLost(object sender, PointerRoutedEventArgs e)
    {
        scrubPointer = null;
        EndScrub();
    }

    private void ToggleLinkedSelection()
    {
        linkedSelection = !linkedSelection;
        RefreshControls();
        ScheduleTimelineDraw();
    }

    private void TimelineContextMenu(object sender, RightTappedRoutedEventArgs e)
    {
        var point = e.GetPosition(Lanes);
        SelectLane(point.X, point.Y);
        if (document.Selected == null) return;
        ShowTimelineContextMenu(e.GetPosition(TimelineScroll));
        e.Handled = true;
    }

    private MenuFlyoutItem AddEditorMenuItem(MenuFlyout menu, string key, string glyph, Action action, string shortcut = "")
    {
        var item = new MenuFlyoutItem
        {
            Text = L(key), Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = shortcut,
            Padding = new Thickness(11, 8, 11, 8), VerticalContentAlignment = VerticalAlignment.Center
        };
        if (shortcut.Length > 0)
        {
            item.Loaded += (_, _) =>
            {
                if (VisualTreeHelper.GetChildrenCount(item) == 0 ||
                    VisualTreeHelper.GetChild(item, 0) is not FrameworkElement template ||
                    template.FindName("KeyboardAcceleratorTextBlock") is not TextBlock hint) return;
                hint.FontFamily = item.FontFamily;
                hint.FontSize = item.FontSize;
            };
        }
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private static PathIcon KeyframeDiamondIcon() => new()
    {
        Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "M 8,2 L 14,8 L 8,14 L 2,8 Z")
    };

    private void ShowTimelineContextMenu(Point position)
    {
        var element = SelectedElement();
        var menu = new MenuFlyout();
        AddEditorMenuItem(menu, "Properties", "\uE713", () =>
        {
            ShowProjectPanel(true);
            SelectProjectTab(0);
            RefreshProjectPanel();
        });
        AddEditorMenuItem(menu, "ApplyTrim", "\uE7A8", () =>
            ShowPreciseTrim(TimelineScroll, position), "Ctrl+T");
        if (SelectedMotionTarget() is { } motion)
            AddEditorMenuItem(menu, "AddKeyframe", "\uE735", () => ToggleKeyframe(motion, addOnly: true)).Icon =
                KeyframeDiamondIcon();
        menu.Items.Add(new MenuFlyoutSeparator());

        if (element != null)
        {
            var up = LayerDrop(element, 0);
            var down = LayerDrop(element, TimelineContentHeight);
            AddEditorMenuItem(menu, "LayerUp", "\uE70E", () => MoveTimelineLayer(element, -1)).IsEnabled = up.Delta < 0;
            AddEditorMenuItem(menu, "LayerDown", "\uE70D", () => MoveTimelineLayer(element, 1)).IsEnabled = down.Delta > 0;
            if (element.Kind == ElementKind.Audio)
                AddEditorMenuItem(menu, element.AudioMuted ? "Unmute" : "Mute", "\uE74F", ToggleSelectedMute, "M");
            else
            {
                AddEditorMenuItem(menu, "BringToFront", "\uE74A", () => MoveVisualLayer(element.Id, true));
                AddEditorMenuItem(menu, "SendToBack", "\uE74B", () => MoveVisualLayer(element.Id, false));
            }
        }
        else
        {
            AddEditorMenuItem(menu, linkedSelection ? "Unlink" : "Link", "\uE71B", ToggleLinkedSelection, "Ctrl+L");
            if (selectedAudio is null || linkedSelection)
                AddEditorMenuItem(menu, "Split", "\uE8C6", () => SplitClick(this, new RoutedEventArgs()), "C");
            if (selectedAudio is int track && document.Selected is { } segment)
                AddEditorMenuItem(menu, segment.Tracks[track].Muted ? "Unmute" : "Mute", "\uE74F", ToggleSelectedMute, "M");
            if (!selectedAudio.HasValue && linkedSelection)
                AddEditorMenuItem(menu, "RemoveVideoOnly", "\uE714", () =>
                {
                    document.RemoveMediaPart(null);
                    transformSegment = null;
                    RefreshEdit();
                });
        }
        AddEditorMenuItem(menu, selectedAudio.HasValue ? "RemoveAudio" : "Remove", "\uE74D",
            () => RemoveClick(this, new RoutedEventArgs()), "Del");
        menu.ShowAt(TimelineScroll, new FlyoutShowOptions { Position = position });
    }

    private string ShortcutTip(string key, string keys) => $"{L(key)} ({keys})";

    private void ToggleSelectedMute()
    {
        if (SelectedElement() is { Kind: ElementKind.Audio } audio)
        {
            document.PutElement(audio with { AudioMuted = !audio.AudioMuted });
            RefreshEdit();
            return;
        }
        if (selectedAudio is not int track || document.Selected is not { } segment) return;
        var mix = segment.Tracks[track];
        CommitMix(track, mix with { Muted = !mix.Muted });
        BuildTrackHeaders();
        RefreshProjectPanel();
    }

    private void ShowPreciseTrim()
    {
        var element = SelectedElement();
        if (element == null && document.Selected == null) return;
        double start = element?.Start.TotalSeconds ?? document.StartOf(document.Selection).TotalSeconds;
        double top = element != null ? ElementLaneTop(element) : selectedAudio is int track ?
            SourceAudioTop + Math.Max(0, Array.IndexOf(audioLaneIndices, track)) * AudioHeight : FilmTop;
        var point = new Point(
            Math.Clamp(start * scale - TimelineScroll.HorizontalOffset, 0, TimelineViewportWidth),
            Math.Clamp(top - TimelineScroll.VerticalOffset, 0, TimelineScroll.ViewportHeight));
        ShowPreciseTrim(TimelineScroll, point);
    }

    private async void ShowPreciseTrim(FrameworkElement anchor, Point? position = null)
    {
        try
        {
            var element = SelectedElement();
            int selection = document.Selection;
            int? track = selectedAudio;
            var segment = document.Selected;
            if (element == null && segment == null) return;
            bool detached = false;
            if (element == null && track is int index) element = document.EmbeddedAudio(selection, index);
            if (element is { Kind: ElementKind.Audio } audio && audio.AudioSourceDuration == null)
            {
                var duration = await AudioDurationAsync(audio);
                if (closed || selection != document.Selection || track != selectedAudio ||
                    (track == null && SelectedElement()?.Id != audio.Id)) return;
                if (duration.HasValue) element = audio with { AudioSourceDuration = duration };
            }

            var fields = new StackPanel { Width = 290, Spacing = 9, Tag = ItemHistoryScope("precise-trim") };
            var heading = Label(L("ApplyTrim"));
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            fields.Children.Add(heading);
            if (element != null)
            {
                var current = element;
                var duration = document.Duration.TotalSeconds;
                Parameter(fields, "ElementStart", current.Start.TotalSeconds, 0, duration, value =>
                    ApplyElementTrim(TimeSpan.FromSeconds(value), TimelineEditEdge.Move)?.Start.TotalSeconds);
                Parameter(fields, "ElementLength", current.Length.TotalSeconds, .001, Math.Max(duration, current.Length.TotalSeconds), value =>
                    ApplyElementTrim(current.Start + TimeSpan.FromSeconds(value), TimelineEditEdge.End)?.Length.TotalSeconds);

                EditElement? ApplyElementTrim(TimeSpan target, TimelineEditEdge edge)
                {
                    var updated = current.WithTimelineTiming(target, edge, document.Duration);
                    if (updated == current) return current;
                    if (track is int trackIndex && !detached)
                    {
                        if (selection != document.Selection || !document.DetachAudio(selection, trackIndex, updated)) return null;
                        detached = true;
                        selectedElement = updated.Id;
                        selectedAudio = null;
                        transformSegment = null;
                    }
                    else document.PutElement(updated);
                    RefreshEdit(refreshInspector: false);
                    return current = updated;
                }
            }
            else if (segment != null) AddTrimFields(segment, fields);
            var flyout = new Flyout { Content = fields, Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
            flyout.Closed += (_, _) => { if (detached && !closed) RefreshProjectPanel(); };
            if (!anchor.IsLoaded) return;
            if (position is Point point)
                flyout.ShowAt(anchor, new FlyoutShowOptions { Position = point, Placement = flyout.Placement });
            else flyout.ShowAt(anchor);
        }
        catch (Exception ex) { Log.Error("Editor ShowPreciseTrim", ex); }
    }

    private static void SetEditorTaskbarIdentity(nint hwnd)
    {
        var iid = typeof(WindowPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, in iid, out var store) < 0) return;
        var key = new WindowPropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        var value = new WindowPropertyValue { Type = 31, Text = Marshal.StringToCoTaskMemUni("Reeled.ClipEditor") };
        try
        {
            if (store.SetValue(in key, in value) >= 0) store.Commit();
        }
        finally { Marshal.FreeCoTaskMem(value.Text); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WindowPropertyKey { public Guid Format; public int Id; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct WindowPropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Text;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface WindowPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out WindowPropertyKey key);
        [PreserveSig] int GetValue(in WindowPropertyKey key, out WindowPropertyValue value);
        [PreserveSig] int SetValue(in WindowPropertyKey key, in WindowPropertyValue value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out WindowPropertyStore store);
}
