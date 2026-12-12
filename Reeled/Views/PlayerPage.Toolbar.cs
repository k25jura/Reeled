using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Reeled.Controls;
using Reeled.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace Reeled.Views;

/// <summary>
/// The player's bottom bar: items are defined once (the pool in XAML) and placed into the left, centre
/// and right zones from the saved <see cref="PlayerToolbarLayout"/>. Supports flexible spacers, dividers,
/// and direct live drag-and-drop editing right on the player bar itself.
/// </summary>
public sealed partial class PlayerPage
{
    /// <summary>Every item the toolbar can show, in the order the editor lists them.</summary>
    public static readonly string[] ToolbarItemIds =
    {
        "play", "prev", "next", "moments", "repeat", "shuffle", "tracks", "queue", "volume", "fullscreen",
        "speed", "session", "snapshot", "share", "pip", "stop", "skipback", "skipforward", "frameback", "frameforward"
    };

    private readonly Dictionary<string, FrameworkElement> _toolbarItems = new();
    private PlayerToolbarLayout _activeToolbarLayout = PlayerToolbarLayout.Default;

    private void InitializeToolbar()
    {
        foreach (var child in ToolbarPool.Children.OfType<FrameworkElement>().ToList())
        {
            if (child.Tag is string id) _toolbarItems[id] = child;
        }

        WireLiveBarZoneDrops();

        TimelineSeekBar.FormatPreview = FormatSeekPreview;
        TimelineSeekBar.DragStarted += (s, e) =>
        {
            _isUserDraggingSlider = true;
            ViewModel.OnSliderDragStarted();
        };
        TimelineSeekBar.DragDelta += (s, value) =>
        {
            ViewModel.OnSliderDeltaChanged(value);
            if (_activePickTarget != TimelinePickTarget.None && TimelinePickerCurrentTimeText != null)
            {
                TimelinePickerCurrentTimeText.Text = ViewModel.FormattedCurrentTime;
            }
        };
        TimelineSeekBar.DragCompleted += (s, value) =>
        {
            _isUserDraggingSlider = false;
            ViewModel.OnSliderDragCompleted(value);
        };
        TimelineSeekBar.MarkersCanvas.SizeChanged += (s, e) => LayoutTimelineMarkers();

        VolumeWedgeControl.ValueChangedByUser += (s, value) => ViewModel.SetVolume((int)Math.Round(value));
        UpdateVolumeVisuals();
        UpdateShuffleVisual();
    }

    private void WireLiveBarZoneDrops()
    {
        var hosts = new[] { ToolbarLeftHost, ToolbarCenterHost, ToolbarRightHost };
        var zones = new[] { ToolbarLeftZone, ToolbarCenterZone, ToolbarRightZone };
        var dashes = new[] { ToolbarLeftDash, ToolbarCenterDash, ToolbarRightDash };

        for (int z = 0; z < 3; z++)
        {
            int zoneIndex = z;
            var host = hosts[z];
            var zoneGrid = zones[z];
            var dash = dashes[z];

            host.DragOver += (s, e) =>
            {
                if (!_isToolbarEditorOpen || ToolbarDragBus.ItemId == null) return;
                e.AcceptedOperation = DataPackageOperation.Move;
                if (e.DragUIOverride != null) { e.DragUIOverride.IsCaptionVisible = false; e.DragUIOverride.IsGlyphVisible = false; }
                dash.Stroke = Helpers.ThemeBrushes.Get("AccentFillColorDefaultBrush", ElementTheme.Dark);
                dash.Fill = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
            };
            host.DragLeave += (s, e) =>
            {
                dash.Stroke = new SolidColorBrush(Color.FromArgb(85, 255, 255, 255));
                dash.Fill = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
            };
            host.Drop += (s, e) =>
            {
                dash.Stroke = new SolidColorBrush(Color.FromArgb(85, 255, 255, 255));
                dash.Fill = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
                if (!_isToolbarEditorOpen || _toolbarEditor == null || ToolbarDragBus.ItemId is not { } draggedId) return;

                int insertIdx = ComputeLiveInsertIndex(zoneGrid, e.GetPosition(zoneGrid).X);
                _toolbarEditor.MoveOrInsertItem(draggedId, ToolbarDragBus.SourceZone, ToolbarDragBus.IsTemplateToken, zoneIndex, insertIdx);
                ToolbarDragBus.Clear();
            };
        }
    }

    private static int ComputeLiveInsertIndex(Grid zoneGrid, double pointerX)
    {
        int count = zoneGrid.Children.Count;
        for (int i = 0; i < count; i++)
        {
            if (zoneGrid.Children[i] is FrameworkElement fe)
            {
                var p = fe.TransformToVisual(zoneGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (pointerX < p.X + fe.ActualWidth / 2.0) return i;
            }
        }
        return count;
    }

    /// <summary>The bubble over the seek bar: the time, plus the moment under the pointer if any.</summary>
    private string FormatSeekPreview(double percent)
    {
        if (ViewModel.TotalTime <= TimeSpan.Zero) return string.Empty;
        var t = TimeSpan.FromSeconds(ViewModel.TotalTime.TotalSeconds * percent / 100.0);
        string time = ViewModel_FormatTime(t);

        double tolerance = Math.Max(1.0, ViewModel.TotalTime.TotalSeconds * 6.0 / Math.Max(1, TimelineSeekBar.ActualWidth));
        foreach (var bm in ViewModel.Bookmarks)
        {
            bool inside = bm.IsRange && bm.EndTimestamp.HasValue
                ? t >= bm.Timestamp && t <= bm.EndTimestamp.Value
                : Math.Abs((t - bm.Timestamp).TotalSeconds) <= tolerance;
            if (inside && !string.IsNullOrWhiteSpace(bm.Label)) return $"{bm.Label}  ·  {time}";
        }
        return time;
    }

    private static string ViewModel_FormatTime(TimeSpan t) => ViewModels.PlayerViewModel.FormatTime(t);

    public void ApplyToolbarLayout()
    {
        var layout = App.GetService<Services.ILocalStorageService>().CurrentSettings.PlayerToolbar ?? PlayerToolbarLayout.Default;
        ApplyToolbarLayout(layout);
    }

    /// <summary>Applies the saved layout (and edit-mode drag handles/dashed zones when editing live).</summary>
    public void ApplyToolbarLayout(PlayerToolbarLayout layout)
    {
        _activeToolbarLayout = layout.Clone();

        // Return all real buttons cleanly to ToolbarPool (unwrapping any edit-mode drag hosts)
        var zones = new[] { ToolbarLeftZone, ToolbarCenterZone, ToolbarRightZone };
        foreach (var zone in zones)
        {
            foreach (var child in zone.Children.OfType<FrameworkElement>().ToList())
            {
                zone.Children.Remove(child);
                if (child is Border wrapper && wrapper.Child is FrameworkElement inner && inner.Tag is string innerId && _toolbarItems.ContainsKey(innerId))
                {
                    wrapper.Child = null;
                    inner.IsHitTestVisible = true;
                    ToolbarPool.Children.Add(inner);
                }
                else if (child.Tag is string id && _toolbarItems.ContainsKey(id))
                {
                    child.IsHitTestVisible = true;
                    ToolbarPool.Children.Add(child);
                }
            }
            zone.ColumnDefinitions.Clear();
        }

        bool editing = _isToolbarEditorOpen;
        var placedButtons = new HashSet<string>();

        void Fill(Grid zone, int zoneIndex, List<string> ids, HorizontalAlignment align)
        {
            bool hasSpacer = ids.Any(PlayerToolbarLayout.IsSpacer);
            zone.HorizontalAlignment = (hasSpacer || editing) ? HorizontalAlignment.Stretch : align;
            zone.Margin = editing ? new Thickness(4, 3, 4, 3) : new Thickness(0);

            int col = 0;
            foreach (var rawId in ids)
            {
                if (PlayerToolbarLayout.IsSpacer(rawId))
                {
                    zone.ColumnDefinitions.Add(new ColumnDefinition
                    {
                        Width = new GridLength(1, GridUnitType.Star),
                        MinWidth = editing ? 44 : 16
                    });
                    var spacer = CreateLiveSpacer(rawId, zoneIndex, editing);
                    Grid.SetColumn(spacer, col++);
                    zone.Children.Add(spacer);
                }
                else if (PlayerToolbarLayout.IsDivider(rawId))
                {
                    zone.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var divider = CreateLiveDivider(rawId, zoneIndex, editing);
                    Grid.SetColumn(divider, col++);
                    zone.Children.Add(divider);
                }
                else if (placedButtons.Add(rawId) && _toolbarItems.TryGetValue(rawId, out var item))
                {
                    ToolbarPool.Children.Remove(item);
                    zone.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    FrameworkElement placed = editing ? WrapForLiveEdit(item, rawId, zoneIndex) : item;
                    if (!editing) item.IsHitTestVisible = true;
                    Grid.SetColumn(placed, col++);
                    zone.Children.Add(placed);
                }
            }

            if (editing && !hasSpacer)
            {
                // Keep non-spacer zones neatly aligned inside their dashed drop host
                zone.HorizontalAlignment = align;
            }
        }

        Fill(ToolbarLeftZone, 0, layout.Left, HorizontalAlignment.Left);
        Fill(ToolbarCenterZone, 1, layout.Center, HorizontalAlignment.Center);
        Fill(ToolbarRightZone, 2, layout.Right, HorizontalAlignment.Right);

        // Play must stay reachable even if a layout lost it
        if (!placedButtons.Contains("play") && _toolbarItems.TryGetValue("play", out var play))
        {
            ToolbarPool.Children.Remove(play);
            ToolbarCenterZone.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            FrameworkElement placed = editing ? WrapForLiveEdit(play, "play", 1) : play;
            if (!editing) play.IsHitTestVisible = true;
            Grid.SetColumn(placed, ToolbarCenterZone.Children.Count);
            ToolbarCenterZone.Children.Add(placed);
        }

        UpdateLiveEditChrome(editing);
        ApplyToolbarMode(layout.Mode);
        RenderTimelineMarkers();
    }

    private FrameworkElement WrapForLiveEdit(FrameworkElement realControl, string id, int zoneIndex)
    {
        realControl.IsHitTestVisible = false;
        var host = new Border
        {
            Child = realControl,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
            Padding = new Thickness(1),
            CanDrag = true
        };
        ToolTipService.SetToolTip(host, ToolbarEditor.LabelOf(id));
        AttachLiveDragEvents(host, id, zoneIndex);
        return host;
    }

    private FrameworkElement CreateLiveSpacer(string id, int zoneIndex, bool editing)
    {
        if (!editing)
        {
            return new Border { MinWidth = 16, Height = 1, Background = new SolidColorBrush(Colors.Transparent), IsHitTestVisible = false };
        }
        var dash = new Rectangle
        {
            RadiusX = 5,
            RadiusY = 5,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            Stroke = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            Fill = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            Height = 30
        };
        var grid = new Grid { MinWidth = 44, Height = 32, HorizontalAlignment = HorizontalAlignment.Stretch, CanDrag = true, Background = new SolidColorBrush(Colors.Transparent) };
        grid.Children.Add(dash);
        grid.Children.Add(new FontIcon { Glyph = "\uE76F", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        ToolTipService.SetToolTip(grid, ToolbarEditor.LabelOf(id));
        AttachLiveDragEvents(grid, id, zoneIndex);
        return grid;
    }

    private FrameworkElement CreateLiveDivider(string id, int zoneIndex, bool editing)
    {
        var line = new Border
        {
            Width = 1,
            Height = 18,
            Background = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!editing)
        {
            line.Margin = new Thickness(4, 0, 4, 0);
            line.IsHitTestVisible = false;
            return line;
        }
        var dash = new Rectangle
        {
            RadiusX = 4,
            RadiusY = 4,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 2, 2 },
            Stroke = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            Fill = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))
        };
        var grid = new Grid { Width = 22, Height = 32, CanDrag = true, Background = new SolidColorBrush(Colors.Transparent) };
        grid.Children.Add(dash);
        grid.Children.Add(line);
        ToolTipService.SetToolTip(grid, ToolbarEditor.LabelOf(id));
        AttachLiveDragEvents(grid, id, zoneIndex);
        return grid;
    }

    private void AttachLiveDragEvents(FrameworkElement element, string id, int zoneIndex)
    {
        element.DragStarting += (s, e) =>
        {
            ToolbarDragBus.Begin(id, sourceZone: zoneIndex, isTemplateToken: false);
            e.Data.SetText(id);
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        element.DropCompleted += (s, e) => ToolbarDragBus.Clear();
        element.Tapped += (s, e) =>
        {
            e.Handled = true;
            _toolbarEditor?.ShowBarItemMenu(id, zoneIndex, element);
        };
    }

    private void UpdateLiveEditChrome(bool editing)
    {
        var vis = editing ? Visibility.Visible : Visibility.Collapsed;
        ToolbarLeftDash.Visibility = vis;
        ToolbarCenterDash.Visibility = vis;
        ToolbarRightDash.Visibility = vis;
        ToolbarLeftHost.MinHeight = editing ? 40 : 0;
        ToolbarCenterHost.MinHeight = editing ? 40 : 0;
        ToolbarRightHost.MinHeight = editing ? 40 : 0;
        ToolbarLeftHost.MinWidth = editing ? 48 : 0;
        ToolbarCenterHost.MinWidth = editing ? 48 : 0;
        ToolbarRightHost.MinWidth = editing ? 48 : 0;
        TimelineSeekBar.IsHitTestVisible = !editing;
    }

    private void ApplyToolbarMode(ToolbarLayoutMode mode)
    {
        // Detach from wherever it is (Parent isn't reliable before the page has loaded)
        BarLayoutRoot.Children.Remove(SeekRow);
        ControlsRow.Children.Remove(SeekRow);
        if (SeekRow.Parent is Panel parent) parent.Children.Remove(SeekRow);
        ControlsRow.ColumnDefinitions.Clear();

        if (mode == ToolbarLayoutMode.Compact)
        {
            // [left][centre]  time ───●─── time  [right]
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _activeToolbarLayout.Left.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _activeToolbarLayout.Center.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _activeToolbarLayout.Right.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(ToolbarLeftHost, 0);
            Grid.SetColumn(ToolbarCenterHost, 1);
            Grid.SetColumn(SeekRow, 2);
            Grid.SetColumn(ToolbarRightHost, 3);
            SeekRow.Margin = new Thickness(6, 0, 6, 0);
            ControlsRow.Children.Add(SeekRow);
            ControlsRow.Margin = new Thickness(0, 2, 0, 0);
            BottomControlBarContent.Padding = new Thickness(12, 6, 12, 6);
        }
        else
        {
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(ToolbarLeftHost, 0);
            Grid.SetColumn(ToolbarCenterHost, 1);
            Grid.SetColumn(ToolbarRightHost, 2);
            Grid.SetRow(SeekRow, 0);
            Grid.SetColumn(SeekRow, 0);
            SeekRow.Margin = new Thickness(0);
            BarLayoutRoot.Children.Insert(0, SeekRow);
            ControlsRow.Margin = new Thickness(0);
            BottomControlBarContent.Padding = new Thickness(14, 4, 14, 8);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // In-player live toolbar editor (right-click > Customize controls)
    // The real BottomControlBar enters live edit mode, with a compact tray floating directly above it.
    // ---------------------------------------------------------------------------------------------

    private Border? _toolbarEditorOverlay;
    private Controls.ToolbarEditor? _toolbarEditor;
    private bool _isToolbarEditorOpen;

    public void OpenToolbarEditor()
    {
        var loc = Loc;
        if (_toolbarEditorOverlay == null)
        {
            _toolbarEditor = new Controls.ToolbarEditor(showBarPreview: false) { AllIds = ToolbarItemIds };
            _toolbarEditor.LayoutChanged += (s, layout) =>
            {
                ApplyToolbarLayout(layout);
                Storage.CurrentSettings.PlayerToolbar = layout.Clone();
                _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
            };

            var title = new TextBlock { Text = loc["Toolbar_EditorTitle"], FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var reset = new Button
            {
                Content = new FontIcon { Glyph = "\uE777", FontSize = 14 },
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Width = 32,
                Height = 32,
                Padding = new Thickness(0)
            };
            ToolTipService.SetToolTip(reset, loc["Toolbar_Reset"]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(reset, loc["Toolbar_Reset"]);
            reset.Click += (s, e) =>
            {
                var layout = PlayerToolbarLayout.Default;
                _toolbarEditor.SetLayout(layout);
                ApplyToolbarLayout(layout);
                Storage.CurrentSettings.PlayerToolbar = layout;
                _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
            };
            var done = new Button { Content = loc["Toolbar_Done"], Style = (Style)Application.Current.Resources["AccentButtonStyle"], Padding = new Thickness(18, 5, 18, 6) };
            done.Click += (s, e) => CloseToolbarEditor();

            var header = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 10) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(title);
            Grid.SetColumn(reset, 1);
            Grid.SetColumn(done, 2);
            header.Children.Add(reset);
            header.Children.Add(done);

            var content = new StackPanel();
            content.Children.Add(header);
            content.Children.Add(_toolbarEditor);

            _toolbarEditorOverlay = new Border
            {
                Child = content,
                MaxWidth = 760,
                Margin = new Thickness(24, 0, 24, BarClearance + 12),
                Padding = new Thickness(18, 14, 18, 14),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(51, 255, 255, 255)),
                Background = (Brush)Resources["PlayerFlyoutBackdropBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                RequestedTheme = ElementTheme.Dark,
                RenderTransform = new TranslateTransform(),
                Visibility = Visibility.Collapsed,
                Opacity = 0
            };
            Helpers.VideoGlass.Wrap(_toolbarEditorOverlay, "Flyout");
            RootContainer.Children.Add(_toolbarEditorOverlay);
        }

        _isToolbarEditorOpen = true;
        var currentLayout = Storage.CurrentSettings.PlayerToolbar ?? PlayerToolbarLayout.Default;
        _toolbarEditor!.SetLayout(currentLayout);
        ApplyToolbarLayout(currentLayout);

        _inactivityTimer.Stop();
        ViewModel.IsControlsVisible = true;
        _toolbarEditorOverlay.Visibility = Visibility.Visible;
        _videoGlass?.Track(500);
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(Helpers.Motion.Spline(_toolbarEditorOverlay, "Opacity", 1, Helpers.Motion.Medium, from: 0));
        sb.Children.Add(Helpers.Motion.Spline(_toolbarEditorOverlay.RenderTransform, "Y", 0, Helpers.Motion.Long, from: 16));
        Helpers.Motion.BeginExact(sb);
    }

    private void CloseToolbarEditor()
    {
        if (!_isToolbarEditorOpen || _toolbarEditorOverlay == null) return;
        _isToolbarEditorOpen = false;
        ToolbarDragBus.Clear();
        ApplyToolbarLayout(_activeToolbarLayout);

        _videoGlass?.Track(400);
        var overlay = _toolbarEditorOverlay;
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(Helpers.Motion.Spline(overlay, "Opacity", 0, Helpers.Motion.Short, accelerate: true));
        sb.Children.Add(Helpers.Motion.Spline(overlay.RenderTransform, "Y", 10, Helpers.Motion.Short, accelerate: true));
        sb.Completed += (s, e) => { if (!_isToolbarEditorOpen) overlay.Visibility = Visibility.Collapsed; };
        Helpers.Motion.BeginExact(sb);
        if (ViewModel.IsPlaying && !AreFlyoutsOrPopupsOpen) RestartInactivityTimer();
    }

    // ---------------------------------------------------------------------------------------------
    // Item behaviour
    // ---------------------------------------------------------------------------------------------

    private void UpdateVolumeVisuals()
    {
        if (VolumeWedgeControl == null) return;
        VolumeWedgeControl.Maximum = ViewModel.MaxVolume;
        VolumeWedgeControl.Value = ViewModel.IsMuted ? 0 : ViewModel.Volume;
        VolumeValueText.Text = ViewModel.IsMuted ? "—" : $"{ViewModel.Volume}%";
        VolumeValueText.Foreground = new SolidColorBrush(ViewModel.IsVolumeBoosted
            ? Color.FromArgb(255, 255, 176, 64)
            : Color.FromArgb(230, 255, 255, 255));
    }

    private void UpdateShuffleVisual()
    {
        double opacity = ViewModel.IsShuffleEnabled ? 1.0 : 0.45;
        var brush = ViewModel.IsShuffleEnabled
            ? Helpers.ThemeBrushes.Get("AccentTextFillColorPrimaryBrush", ElementTheme.Dark)
            : new SolidColorBrush(Colors.White);
        if (ShuffleButtonIcon != null) { ShuffleButtonIcon.Opacity = opacity; ShuffleButtonIcon.Foreground = brush; }
        if (QueueShuffleIcon != null) { QueueShuffleIcon.Opacity = opacity; QueueShuffleIcon.Foreground = brush; }
    }

    private void OnShuffleClick(object sender, RoutedEventArgs e) => ViewModel.IsShuffleEnabled = !ViewModel.IsShuffleEnabled;

    private void OnFrameBackClick(object sender, RoutedEventArgs e) => ViewModel.StepFrame(forward: false);

    private void OnFrameForwardClick(object sender, RoutedEventArgs e) => ViewModel.StepFrame(forward: true);

    private async void OnSnapshotClick(object sender, RoutedEventArgs e) => await ViewModel.TakeSnapshotAsync();

    private void OnSpeedButtonClick(object sender, RoutedEventArgs e) => OpenSessionPanel(SessionTabPlayback);

    /// <summary>Mini player: a small always-on-top window (Windows compact overlay).</summary>
    private void OnPipClick(object sender, RoutedEventArgs e) => TogglePictureInPicture();

    public void TogglePictureInPicture()
    {
        try
        {
            var appWindow = App.Window.AppWindow;
            bool isPip = appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay;
            if (!isPip && appWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen)
            {
                ToggleFullscreen();
            }
            appWindow.SetPresenter(isPip
                ? Microsoft.UI.Windowing.AppWindowPresenterKind.Default
                : Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay);
            RefreshVideoLayout();
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("PictureInPicture", ex);
        }
    }
}
