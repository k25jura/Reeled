using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Reeled.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace Reeled.Controls;

/// <summary>
/// Shared drag state so the floating tray in PlayerPage can drag buttons, spacers, and dividers
/// directly onto the real BottomControlBar (and drag items from the real bar back onto the tray).
/// </summary>
internal static class ToolbarDragBus
{
    public static string? ItemId { get; private set; }
    /// <summary>-1 = tray/palette, 0 = Left, 1 = Center, 2 = Right.</summary>
    public static int SourceZone { get; private set; } = -1;
    public static bool IsTemplateToken { get; private set; }

    public static void Begin(string id, int sourceZone, bool isTemplateToken = false)
    {
        ItemId = id;
        SourceZone = sourceZone;
        IsTemplateToken = isTemplateToken;
    }

    public static void Clear()
    {
        ItemId = null;
        SourceZone = -1;
        IsTemplateToken = false;
    }
}

/// <summary>
/// Whole-bar live preview & drag-and-drop editor for the player's bottom bar.
/// - In SettingsPage (ShowBarPreview = true): renders a realistic player bar mockup (Classic 2-row
///   with timeline above, or Compact 1-row with inline timeline), dashed drop zones, live flexible
///   spacers and vertical dividers, plus a draggable spacing palette and unused-buttons tray.
/// - In PlayerPage (ShowBarPreview = false): acts as the floating palette/tray above the real live
///   BottomControlBar so users drag items directly on the actual player controls.
/// Built purely in C# with zero XamlReader.Load calls.
/// </summary>
public sealed class ToolbarEditor : StackPanel
{
    public static readonly Dictionary<string, string> Glyphs = new()
    {
        ["play"] = "\uE768", ["prev"] = "\uE892", ["next"] = "\uE893", ["moments"] = "\uE8A4", ["repeat"] = "\uE8EE",
        ["shuffle"] = "\uE8B1", ["tracks"] = "\uED1E", ["queue"] = "\uE90B", ["volume"] = "\uE767", ["fullscreen"] = "\uE740",
        ["share"] = "\uE72D", ["speed"] = "\uEC4A", ["session"] = "\uE9E9", ["snapshot"] = "\uE722", ["pip"] = "\uEE49", ["stop"] = "\uE71A",
        ["skipback"] = "\uE7A6", ["skipforward"] = "\uE7A7", ["frameback"] = "\uE76B", ["frameforward"] = "\uE76C",
        ["spacer"] = "\uE76F", ["divider"] = "\uE94F",
    };

    private readonly List<string> _left = new();
    private readonly List<string> _center = new();
    private readonly List<string> _right = new();
    private ToolbarLayoutMode _mode = ToolbarLayoutMode.Classic;
    private bool _showBarPreview = true;
    private bool _suppress;

    private readonly Button _classicButton, _compactButton;
    private readonly Border _previewShell;
    private readonly Grid _previewRoot;
    private readonly Grid _previewSeekRow;
    private readonly Grid _previewControlsRow;
    private readonly Grid[] _zoneHosts = new Grid[3];
    private readonly Grid[] _zoneGrids = new Grid[3];
    private readonly Rectangle[] _zoneDashes = new Rectangle[3];
    private readonly TextBlock[] _zoneHints = new TextBlock[3];
    private readonly StackPanel _layoutPalette;
    private readonly Border _trayBorder;
    private readonly VariableSizedWrapGrid _trayWrap;

    public event EventHandler<PlayerToolbarLayout>? LayoutChanged;

    public string[] AllIds { get; set; } = Array.Empty<string>();

    public bool ShowBarPreview
    {
        get => _showBarPreview;
        set
        {
            _showBarPreview = value;
            _previewShell.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public ToolbarEditor(bool showBarPreview = true)
    {
        _showBarPreview = showBarPreview;
        Spacing = 12;
        var loc = App.GetService<Services.ILocalizationService>();

        // 1. Mode switch + Spacing palette row
        var topRow = new Grid { ColumnSpacing = 12 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var modeRow = new Grid { ColumnSpacing = 6, MinWidth = 250, VerticalAlignment = VerticalAlignment.Center };
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _classicButton = ModeButton(loc["Toolbar_ModeClassic"], ToolbarLayoutMode.Classic);
        _compactButton = ModeButton(loc["Toolbar_ModeCompact"], ToolbarLayoutMode.Compact);
        Grid.SetColumn(_compactButton, 1);
        modeRow.Children.Add(_classicButton);
        modeRow.Children.Add(_compactButton);
        topRow.Children.Add(modeRow);

        _layoutPalette = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _layoutPalette.Children.Add(BuildPaletteToken(PlayerToolbarLayout.SpacerPrefix, loc["Toolbar_Item_spacer"], isSpacer: true));
        _layoutPalette.Children.Add(BuildPaletteToken(PlayerToolbarLayout.DividerPrefix, loc["Toolbar_Item_divider"], isSpacer: false));
        Grid.SetColumn(_layoutPalette, 1);
        topRow.Children.Add(_layoutPalette);
        Children.Add(topRow);

        // 2. Whole Player Bar Live Preview (SettingsPage)
        _previewSeekRow = BuildPreviewSeekRow();
        _previewControlsRow = new Grid { ColumnSpacing = 4 };
        var zoneNames = new[] { loc["Toolbar_ZoneLeft"], loc["Toolbar_ZoneCenter"], loc["Toolbar_ZoneRight"] };
        var zoneAligns = new[] { HorizontalAlignment.Left, HorizontalAlignment.Center, HorizontalAlignment.Right };
        for (int z = 0; z < 3; z++)
        {
            BuildPreviewZone(z, zoneNames[z], zoneAligns[z]);
        }

        _previewRoot = new Grid { RowSpacing = 6 };
        _previewRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _previewRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_previewSeekRow, 0);
        Grid.SetRow(_previewControlsRow, 1);
        _previewRoot.Children.Add(_previewSeekRow);
        _previewRoot.Children.Add(_previewControlsRow);

        _previewShell = new Border
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(Color.FromArgb(245, 20, 20, 24)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 8, 14, 10),
            Child = _previewRoot,
            Visibility = showBarPreview ? Visibility.Visible : Visibility.Collapsed
        };
        Children.Add(_previewShell);

        // 3. Available buttons tray (also acts as drop-to-remove target from both preview & real player bar)
        var trayLabel = new TextBlock
        {
            Text = loc["Toolbar_Available"],
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(2, 2, 0, -4)
        };
        Helpers.ThemeBrushes.Bind(trayLabel, TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        Children.Add(trayLabel);

        _trayWrap = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = 148,
            ItemHeight = 36,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _trayBorder = new Border
        {
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            MinHeight = 48,
            AllowDrop = true,
            Background = new SolidColorBrush(Colors.Transparent),
            Child = _trayWrap
        };
        Helpers.ThemeBrushes.Bind(_trayBorder, Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _trayBorder.DragOver += (s, e) =>
        {
            if (ToolbarDragBus.ItemId == null || ToolbarDragBus.SourceZone < 0) return;
            if (ToolbarDragBus.ItemId == "play") { e.AcceptedOperation = DataPackageOperation.None; return; }
            e.AcceptedOperation = DataPackageOperation.Move;
            if (e.DragUIOverride != null) { e.DragUIOverride.IsCaptionVisible = false; e.DragUIOverride.IsGlyphVisible = false; }
            _trayBorder.BorderBrush = Helpers.ThemeBrushes.Get("AccentFillColorDefaultBrush", this);
        };
        _trayBorder.DragLeave += (s, e) =>
            _trayBorder.BorderBrush = Helpers.ThemeBrushes.Get("CardStrokeColorDefaultBrush", this);
        _trayBorder.Drop += (s, e) =>
        {
            _trayBorder.BorderBrush = Helpers.ThemeBrushes.Get("CardStrokeColorDefaultBrush", this);
            if (ToolbarDragBus.ItemId is { } id && ToolbarDragBus.SourceZone >= 0 && id != "play")
            {
                RemoveItemFromZone(id, ToolbarDragBus.SourceZone);
                ToolbarDragBus.Clear();
            }
        };
        Children.Add(_trayBorder);

        var hint = new TextBlock
        {
            Text = loc["Toolbar_Hint"],
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        Helpers.ThemeBrushes.Bind(hint, TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
        Children.Add(hint);
    }

    public static string LabelOf(string id)
    {
        var loc = App.GetService<Services.ILocalizationService>();
        string baseId = PlayerToolbarLayout.BaseId(id);
        string key = "Toolbar_Item_" + baseId;
        string val = loc[key];
        return string.IsNullOrEmpty(val) || val == key ? baseId : val;
    }

    public static string GlyphOf(string id)
    {
        string baseId = PlayerToolbarLayout.BaseId(id);
        return Glyphs.TryGetValue(baseId, out var g) ? g : "\uE10C";
    }

    private Grid BuildPreviewSeekRow()
    {
        var row = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center, MinHeight = 20 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftTime = new TextBlock { Text = "00:42", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(208, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center };
        var rightTime = new TextBlock { Text = "02:00", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center };

        var track = new Grid { Height = 16, VerticalAlignment = VerticalAlignment.Center };
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36, GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64, GridUnitType.Star) });

        var bgTrack = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumnSpan(bgTrack, 2);

        var fillTrack = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center
        };
        Helpers.ThemeBrushes.Bind(fillTrack, Border.BackgroundProperty, "AccentFillColorDefaultBrush");

        var thumb = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(Colors.White),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, -6, 0)
        };

        track.Children.Add(bgTrack);
        track.Children.Add(fillTrack);
        track.Children.Add(thumb);

        Grid.SetColumn(track, 1);
        Grid.SetColumn(rightTime, 2);
        row.Children.Add(leftTime);
        row.Children.Add(track);
        row.Children.Add(rightTime);
        return row;
    }

    private void BuildPreviewZone(int zoneIndex, string zoneName, HorizontalAlignment align)
    {
        var dash = new Rectangle
        {
            RadiusX = 6,
            RadiusY = 6,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Stroke = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255)),
            Fill = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
            IsHitTestVisible = false
        };
        var hint = new TextBlock
        {
            Text = zoneName,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var grid = new Grid
        {
            ColumnSpacing = 3,
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 3, 4, 3)
        };
        var host = new Grid
        {
            MinHeight = 40,
            MinWidth = 48,
            AllowDrop = true,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        host.Children.Add(dash);
        host.Children.Add(hint);
        host.Children.Add(grid);

        int z = zoneIndex;
        host.DragOver += (s, e) =>
        {
            if (ToolbarDragBus.ItemId == null) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            if (e.DragUIOverride != null) { e.DragUIOverride.IsCaptionVisible = false; e.DragUIOverride.IsGlyphVisible = false; }
            dash.Stroke = Helpers.ThemeBrushes.Get("AccentFillColorDefaultBrush", ElementTheme.Dark);
            dash.Fill = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
        };
        host.DragLeave += (s, e) => ResetZoneDash(z);
        host.Drop += (s, e) =>
        {
            ResetZoneDash(z);
            if (ToolbarDragBus.ItemId is not { } draggedId) return;
            int targetIdx = ComputeInsertIndex(grid, e.GetPosition(grid).X);
            MoveOrInsertItem(draggedId, ToolbarDragBus.SourceZone, ToolbarDragBus.IsTemplateToken, z, targetIdx);
            ToolbarDragBus.Clear();
        };

        _zoneHosts[z] = host;
        _zoneGrids[z] = grid;
        _zoneDashes[z] = dash;
        _zoneHints[z] = hint;
    }

    private void ResetZoneDash(int z)
    {
        _zoneDashes[z].Stroke = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255));
        _zoneDashes[z].Fill = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255));
    }

    private static int ComputeInsertIndex(Grid zoneGrid, double pointerX)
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

    private Border BuildPaletteToken(string prefix, string label, bool isSpacer)
    {
        var dash = new Rectangle
        {
            RadiusX = 5,
            RadiusY = 5,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            IsHitTestVisible = false
        };
        Helpers.ThemeBrushes.Bind(dash, Shape.StrokeProperty, "TextFillColorTertiaryBrush");

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(9, 4, 10, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isSpacer)
        {
            content.Children.Add(new FontIcon { Glyph = "\uE76F", FontSize = 11 });
        }
        else
        {
            var bar = new Border { Width = 1.5, Height = 12, CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Center };
            Helpers.ThemeBrushes.Bind(bar, Border.BackgroundProperty, "TextFillColorSecondaryBrush");
            content.Children.Add(bar);
        }
        content.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

        var grid = new Grid();
        grid.Children.Add(dash);
        grid.Children.Add(content);

        var pill = new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(5),
            CanDrag = true,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        Helpers.ThemeBrushes.Bind(pill, Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        ToolTipService.SetToolTip(pill, label);

        pill.DragStarting += (s, e) =>
        {
            ToolbarDragBus.Begin(prefix, sourceZone: -1, isTemplateToken: true);
            e.Data.SetText(prefix);
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        pill.DropCompleted += (s, e) => ToolbarDragBus.Clear();
        pill.Tapped += (s, e) => ShowQuickAddMenu(prefix, pill, isTemplateToken: true);
        return pill;
    }

    private Button ModeButton(string text, ToolbarLayoutMode mode)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 6),
            FontSize = 12.5,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        button.Click += (s, e) =>
        {
            if (_mode == mode) return;
            _mode = mode;
            UpdateModeButtons();
            ApplyPreviewMode();
            Raise();
        };
        return button;
    }

    private void UpdateModeButtons()
    {
        Helpers.SegmentedButtons.Select(_mode == ToolbarLayoutMode.Classic ? _classicButton : _compactButton,
            _classicButton, _compactButton);
    }

    private void ApplyPreviewMode()
    {
        if (!_showBarPreview) return;
        _previewRoot.Children.Remove(_previewSeekRow);
        _previewControlsRow.Children.Clear();
        _previewControlsRow.ColumnDefinitions.Clear();

        if (_mode == ToolbarLayoutMode.Compact)
        {
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _left.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _center.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 110 });
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = _right.Any(PlayerToolbarLayout.IsSpacer) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

            Grid.SetColumn(_zoneHosts[0], 0);
            Grid.SetColumn(_zoneHosts[1], 1);
            Grid.SetColumn(_previewSeekRow, 2);
            Grid.SetColumn(_zoneHosts[2], 3);
            _previewSeekRow.Margin = new Thickness(4, 0, 4, 0);
            _previewControlsRow.Children.Add(_zoneHosts[0]);
            _previewControlsRow.Children.Add(_zoneHosts[1]);
            _previewControlsRow.Children.Add(_previewSeekRow);
            _previewControlsRow.Children.Add(_zoneHosts[2]);
        }
        else
        {
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _previewControlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(_zoneHosts[0], 0);
            Grid.SetColumn(_zoneHosts[1], 1);
            Grid.SetColumn(_zoneHosts[2], 2);
            Grid.SetRow(_previewSeekRow, 0);
            Grid.SetColumn(_previewSeekRow, 0);
            _previewSeekRow.Margin = new Thickness(0, 0, 0, 2);
            _previewRoot.Children.Insert(0, _previewSeekRow);
            _previewControlsRow.Children.Add(_zoneHosts[0]);
            _previewControlsRow.Children.Add(_zoneHosts[1]);
            _previewControlsRow.Children.Add(_zoneHosts[2]);
        }
    }

    private List<string> ZoneListFor(int z) => z switch { 0 => _left, 1 => _center, _ => _right };

    public void MoveOrInsertItem(string id, int sourceZone, bool isTemplateToken, int targetZone, int targetIndex)
    {
        string finalId = isTemplateToken
            ? (PlayerToolbarLayout.IsSpacer(id) ? PlayerToolbarLayout.NewSpacerId() : PlayerToolbarLayout.NewDividerId())
            : id;

        if (!isTemplateToken && sourceZone >= 0)
        {
            var src = ZoneListFor(sourceZone);
            int oldIdx = src.IndexOf(id);
            if (oldIdx >= 0)
            {
                src.RemoveAt(oldIdx);
                if (sourceZone == targetZone && oldIdx < targetIndex) targetIndex--;
            }
        }
        else if (!isTemplateToken && !PlayerToolbarLayout.IsLayoutToken(finalId))
        {
            // Ensure unique buttons aren't duplicated
            _left.Remove(finalId);
            _center.Remove(finalId);
            _right.Remove(finalId);
        }

        var dst = ZoneListFor(targetZone);
        dst.Insert(Math.Clamp(targetIndex, 0, dst.Count), finalId);
        RebuildVisuals();
        Raise();
    }

    public void RemoveItemFromZone(string id, int sourceZone)
    {
        if (id == "play") return;
        ZoneListFor(sourceZone).Remove(id);
        RebuildVisuals();
        Raise();
    }

    private void RebuildVisuals()
    {
        if (_showBarPreview)
        {
            ApplyPreviewMode();
            RebuildPreviewZone(0, _left, HorizontalAlignment.Left);
            RebuildPreviewZone(1, _center, HorizontalAlignment.Center);
            RebuildPreviewZone(2, _right, HorizontalAlignment.Right);
        }
        RebuildTray();
    }

    private void RebuildPreviewZone(int z, List<string> items, HorizontalAlignment align)
    {
        var grid = _zoneGrids[z];
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        bool hasSpacer = items.Any(PlayerToolbarLayout.IsSpacer);
        grid.HorizontalAlignment = hasSpacer ? HorizontalAlignment.Stretch : align;
        _zoneHints[z].Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < items.Count; i++)
        {
            string id = items[i];
            bool isSpacer = PlayerToolbarLayout.IsSpacer(id);
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = isSpacer ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
                MinWidth = isSpacer ? 36 : 0
            });
            var chip = BuildPreviewBarItem(id, z);
            Grid.SetColumn(chip, i);
            grid.Children.Add(chip);
        }
    }

    private FrameworkElement BuildPreviewBarItem(string id, int zoneIndex)
    {
        string label = LabelOf(id);
        FrameworkElement visual;

        if (PlayerToolbarLayout.IsSpacer(id))
        {
            var dash = new Rectangle
            {
                RadiusX = 5,
                RadiusY = 5,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 3, 2 },
                Stroke = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
                Fill = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                Height = 28
            };
            var inner = new Grid { MinWidth = 34, Height = 28, HorizontalAlignment = HorizontalAlignment.Stretch };
            inner.Children.Add(dash);
            inner.Children.Add(new FontIcon { Glyph = "\uE76F", FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(130, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            visual = inner;
        }
        else if (PlayerToolbarLayout.IsDivider(id))
        {
            var dash = new Rectangle
            {
                RadiusX = 4,
                RadiusY = 4,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 2 },
                Stroke = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                Fill = new SolidColorBrush(Color.FromArgb(16, 255, 255, 255))
            };
            var line = new Border { Width = 1.5, Height = 16, Background = new SolidColorBrush(Color.FromArgb(130, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var inner = new Grid { Width = 18, Height = 28 };
            inner.Children.Add(dash);
            inner.Children.Add(line);
            visual = inner;
        }
        else if (id == "play")
        {
            var playPill = new Border
            {
                Width = 42,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Child = new FontIcon { Glyph = "\uE768", FontSize = 13, Foreground = new SolidColorBrush(Colors.Black), Margin = new Thickness(2, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            Helpers.ThemeBrushes.Bind(playPill, Border.BackgroundProperty, "AccentFillColorDefaultBrush");
            visual = playPill;
        }
        else if (id == "volume")
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Padding = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new FontIcon { Glyph = "\uE767", FontSize = 12, Foreground = new SolidColorBrush(Colors.White) });
            var wedge = new Grid { Width = 34, Height = 8, VerticalAlignment = VerticalAlignment.Center };
            wedge.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center });
            wedge.Children.Add(new Border { Width = 24, Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Color.FromArgb(255, 130, 200, 75)), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(wedge);
            sp.Children.Add(new TextBlock { Text = "75%", FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center });
            visual = new Border
            {
                Height = 30,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = sp
            };
        }
        else if (id == "moments")
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Padding = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new FontIcon { Glyph = "\uE8A4", FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 215, 0)) });
            sp.Children.Add(new TextBlock { Text = "3", FontSize = 11, Foreground = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center });
            visual = new Border
            {
                Height = 30,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = sp
            };
        }
        else
        {
            visual = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = new FontIcon { Glyph = GlyphOf(id), FontSize = 12.5, Foreground = new SolidColorBrush(Colors.White) }
            };
        }

        visual.CanDrag = true;
        ToolTipService.SetToolTip(visual, label);
        visual.DragStarting += (s, e) =>
        {
            ToolbarDragBus.Begin(id, sourceZone: zoneIndex, isTemplateToken: false);
            e.Data.SetText(id);
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        visual.DropCompleted += (s, e) => ToolbarDragBus.Clear();
        visual.Tapped += (s, e) => ShowBarItemMenu(id, zoneIndex, visual);
        return visual;
    }

    private void RebuildTray()
    {
        _trayWrap.Children.Clear();
        var used = new HashSet<string>(_left.Concat(_center).Concat(_right));
        var pool = AllIds.Length > 0 ? AllIds : Glyphs.Keys.Where(k => !PlayerToolbarLayout.IsLayoutToken(k)).ToArray();

        foreach (var id in pool)
        {
            if (used.Contains(id) || PlayerToolbarLayout.IsLayoutToken(id)) continue;
            string itemId = id;
            string label = LabelOf(itemId);
            var chip = new Border
            {
                Width = 142,
                Height = 30,
                Margin = new Thickness(2),
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                CanDrag = true,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = GlyphOf(itemId), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 104 }
                    }
                }
            };
            Helpers.ThemeBrushes.Bind(chip, Border.BackgroundProperty, "ControlFillColorDefaultBrush");
            Helpers.ThemeBrushes.Bind(chip, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            ToolTipService.SetToolTip(chip, label);

            chip.DragStarting += (s, e) =>
            {
                ToolbarDragBus.Begin(itemId, sourceZone: -1, isTemplateToken: false);
                e.Data.SetText(itemId);
                e.Data.RequestedOperation = DataPackageOperation.Move;
            };
            chip.DropCompleted += (s, e) => ToolbarDragBus.Clear();
            chip.Tapped += (s, e) => ShowQuickAddMenu(itemId, chip, isTemplateToken: false);
            _trayWrap.Children.Add(chip);
        }
    }

    private void ShowQuickAddMenu(string id, FrameworkElement anchor, bool isTemplateToken)
    {
        var loc = App.GetService<Services.ILocalizationService>();
        var menu = new MenuFlyout();
        var zones = new[] { (0, loc["Toolbar_ZoneLeft"]), (1, loc["Toolbar_ZoneCenter"]), (2, loc["Toolbar_ZoneRight"]) };
        foreach (var (z, name) in zones)
        {
            int targetZone = z;
            var item = new MenuFlyoutItem { Text = string.Format(loc["Toolbar_AddTo"], name), Icon = new FontIcon { Glyph = "\uE710" } };
            item.Click += (s, e) => MoveOrInsertItem(id, -1, isTemplateToken, targetZone, ZoneListFor(targetZone).Count);
            menu.Items.Add(item);
        }
        menu.ShowAt(anchor);
    }

    public void ShowBarItemMenu(string id, int sourceZone, FrameworkElement anchor)
    {
        var loc = App.GetService<Services.ILocalizationService>();
        var list = ZoneListFor(sourceZone);
        int index = list.IndexOf(id);
        if (index < 0) return;

        var menu = new MenuFlyout();
        MenuFlyoutItem Entry(string text, string glyph, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += (s, e) => action();
            return item;
        }

        menu.Items.Add(Entry(loc["Toolbar_MoveEarlier"], "\uE76B", () => MoveOrInsertItem(id, sourceZone, false, sourceZone, index - 1), index > 0));
        menu.Items.Add(Entry(loc["Toolbar_MoveLater"], "\uE76C", () => MoveOrInsertItem(id, sourceZone, false, sourceZone, index + 2), index < list.Count - 1));
        menu.Items.Add(new MenuFlyoutSeparator());
        var zones = new[] { (0, loc["Toolbar_ZoneLeft"]), (1, loc["Toolbar_ZoneCenter"]), (2, loc["Toolbar_ZoneRight"]) };
        foreach (var (z, name) in zones)
        {
            if (z == sourceZone) continue;
            int targetZone = z;
            menu.Items.Add(Entry(string.Format(loc["Toolbar_MoveTo"], name), "\uE8AB", () => MoveOrInsertItem(id, sourceZone, false, targetZone, ZoneListFor(targetZone).Count)));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Entry(loc["Toolbar_Remove"], "\uE738", () => RemoveItemFromZone(id, sourceZone), id != "play"));
        menu.ShowAt(anchor);
    }

    private bool _hasLayout;

    public void SetLayout(PlayerToolbarLayout layout)
    {
        var nextLeft = new List<string>();
        var nextCenter = new List<string>();
        var nextRight = new List<string>();

        var usedButtons = new HashSet<string>();
        void Fill(List<string> target, IEnumerable<string> ids)
        {
            foreach (var raw in ids)
            {
                if (PlayerToolbarLayout.IsSpacer(raw))
                {
                    target.Add(raw == PlayerToolbarLayout.SpacerPrefix ? PlayerToolbarLayout.NewSpacerId() : raw);
                }
                else if (PlayerToolbarLayout.IsDivider(raw))
                {
                    target.Add(raw == PlayerToolbarLayout.DividerPrefix ? PlayerToolbarLayout.NewDividerId() : raw);
                }
                else if (Glyphs.ContainsKey(raw) && usedButtons.Add(raw))
                {
                    target.Add(raw);
                }
            }
        }
        Fill(nextLeft, layout.Left);
        Fill(nextCenter, layout.Center);
        Fill(nextRight, layout.Right);

        if (_hasLayout && _mode == layout.Mode &&
            _left.SequenceEqual(nextLeft) &&
            _center.SequenceEqual(nextCenter) &&
            _right.SequenceEqual(nextRight))
        {
            return;
        }

        _hasLayout = true;
        _suppress = true;
        _left.Clear();
        _left.AddRange(nextLeft);
        _center.Clear();
        _center.AddRange(nextCenter);
        _right.Clear();
        _right.AddRange(nextRight);

        _mode = layout.Mode;
        UpdateModeButtons();
        RebuildVisuals();
        _suppress = false;
    }

    public PlayerToolbarLayout GetLayout() => new()
    {
        Mode = _mode,
        Left = new List<string>(_left),
        Center = new List<string>(_center),
        Right = new List<string>(_right)
    };

    private void Raise()
    {
        if (_suppress) return;
        if (!_left.Concat(_center).Concat(_right).Contains("play"))
        {
            _center.Insert(0, "play");
            RebuildVisuals();
        }
        LayoutChanged?.Invoke(this, GetLayout());
    }
}
