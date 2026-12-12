using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Models;
using Reeled.Models.Editing;
using Reeled.Services;
using Reeled.Services.Sharing;

namespace Reeled.Helpers;

/// <summary>
/// The Share dialog, the same from every place a clip can be shared (library menu, player title bar, player
/// menu). Picks the quality and where to upload (remembered for next time), explains what's missing
/// (FFmpeg, a PixelDrain key, a file too big for the host), shows the job's progress and then the link.
/// Closing it while a share runs keeps the job going; the result then arrives as a notification.
/// </summary>
internal static class ShareUi
{
    private static bool _isOpen;

    /// <summary>True while the dialog is on screen (finished jobs then report there, not as a notification).</summary>
    public static bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            IsOpenChanged?.Invoke(value);
        }
    }

    /// <summary>Raised whenever a Share or History dialog opens or closes.</summary>
    public static event Action<bool>? IsOpenChanged;

    /// <summary>Opened when the user asks for the PixelDrain key or FFmpeg settings from the dialog; carries a callback to reopen the dialog on return.</summary>
    public static event Action<Func<XamlRoot?, ElementTheme, Task>>? OpenSettingsRequested;

    private static ILocalizationService Loc => App.GetService<ILocalizationService>();

    /// <param name="range">The player's loop (start, length) when one is set, offered as "only this part".</param>
    public static async Task ShowAsync(GameClip clip, XamlRoot? root, ElementTheme theme, (TimeSpan Start, TimeSpan Length)? range = null,
        Action<(TimeSpan Start, TimeSpan Length)?, ShareDestination>? editBeforeSharing = null,
        EditSequence? sequence = null, ExportOptions? export = null, ShareDestination? initialDestination = null,
        Action? editedExported = null)
    {
        if (root == null || IsOpen) return;
        var loc = Loc;
        var service = App.GetService<ShareService>();
        var storage = App.GetService<ILocalStorageService>();
        var prefs = storage.CurrentSettings.Share ??= new SharePreferences();

        // A share already running (maybe of another clip) is shown instead of starting a new one
        ShareJob? job = service.Current?.IsRunning == true ? service.Current : null;
        var subject = job?.Clip ?? clip;

        Brush Brush(string key) => ThemeBrushes.Get(key, theme);

        // ---- Clip header (flat, thumbnail always >= right-side text height) ----
        var thumb = new Border
        {
            Width = 120,
            Height = 68,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brush("ControlFillColorSecondaryBrush")
        };
        if (subject.Thumbnail != null) thumb.Child = new Image { Source = subject.Thumbnail, Stretch = Stretch.UniformToFill };
        else _ = LoadThumbAsync(thumb, subject);

        var name = new TextBlock
        {
            Text = subject.DisplayName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(name, subject.DisplayName);

        Button? editButton = null;
        if (editBeforeSharing != null)
        {
            editButton = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Top,
                Content = new FontIcon { Glyph = "\uE8B2", FontSize = 13 }
            };
            ToolTipService.SetToolTip(editButton, loc["Export_EditBeforeSharing"]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editButton, loc["Export_EditBeforeSharing"]);
        }

        var nameRow = new Grid { ColumnSpacing = 6 };
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nameRow.Children.Add(name);
        if (editButton != null)
        {
            Grid.SetColumn(editButton, 1);
            nameRow.Children.Add(editButton);
        }

        var shownSequence = job?.Request.Sequence ?? (job == null ? sequence : null);
        var facts = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Text = shownSequence == null ? Facts(subject) : string.Format(loc["Export_Duration"], FormatTime(shownSequence.Duration))
        };
        var headerText = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(nameRow);
        headerText.Children.Add(facts);
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(thumb);
        Grid.SetColumn(headerText, 1);
        header.Children.Add(headerText);

        // ---- Quality ----
        TextBlock SectionHeader(string text, double topMargin = 0) => new()
        {
            Text = text,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("TextFillColorPrimaryBrush"),
            Margin = new Thickness(0, topMargin, 0, 8)
        };
        var qualityHelpIcon = new FontIcon
        {
            Glyph = "\uE946",
            FontSize = 13,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var qualityHelpHost = new Border
        {
            Child = qualityHelpIcon,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(4, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8)
        };
        ToolTipService.SetToolTip(qualityHelpHost, loc["Share_QualityHelpTip"]);
        var qualityHeaderRow = new Grid();
        qualityHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        qualityHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qualityHeaderRow.Children.Add(SectionHeader(loc["Share_Quality"], topMargin: 0));
        Grid.SetColumn(qualityHelpHost, 1);
        qualityHeaderRow.Children.Add(qualityHelpHost);

        Button Segment(string text) => new()
        {
            Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 10, 7),
            CornerRadius = new CornerRadius(5)
        };
        var compressedButton = Segment(string.Format(loc["Share_SegCompressed"], prefs.TargetSizeMb));
        var originalButton = Segment(loc["Share_SegOriginal"]);
        var customButton = Segment(loc["Share_SegCustom"]);
        var qualityRow = new Grid { ColumnSpacing = 4 };
        qualityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        qualityRow.ColumnDefinitions.Add(new ColumnDefinition());
        qualityRow.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(originalButton, 1);
        Grid.SetColumn(customButton, 2);
        qualityRow.Children.Add(compressedButton);
        qualityRow.Children.Add(originalButton);
        qualityRow.Children.Add(customButton);
        var qualityTrack = new Border
        {
            Child = qualityRow,
            Background = Brush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(3)
        };

        // ---- Custom quality: resolution, frame rate, bitrate (remembered) ----
        int[] heights = CustomHeights;
        int[] frameRates = CustomFrameRates;
        var heightBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, Header = loc["Share_CustomResolution"] };
        foreach (var h in heights) heightBox.Items.Add(h == 0 ? loc["Share_CustomSameAsClip"] : $"{h}p");
        heightBox.SelectedIndex = Math.Max(0, Array.IndexOf(heights, prefs.CustomHeight));
        var fpsBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, Header = loc["Share_CustomFps"] };
        foreach (var f in frameRates) fpsBox.Items.Add(f == 0 ? loc["Share_CustomSameAsClip"] : $"{f} fps");
        fpsBox.SelectedIndex = Math.Max(0, Array.IndexOf(frameRates, prefs.CustomFps));
        var bitrateBox = new NumberBox
        {
            Header = loc["Share_CustomBitrate"],
            Minimum = 0.3,
            Maximum = 100,
            SmallChange = 0.5,
            LargeChange = 2,
            Value = Math.Round(prefs.CustomVideoKbps / 1000.0, 1),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 1, IntegerDigits = 1 }
        };
        var customPanel = new Grid { ColumnSpacing = 8 };
        customPanel.ColumnDefinitions.Add(new ColumnDefinition());
        customPanel.ColumnDefinitions.Add(new ColumnDefinition());
        customPanel.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(fpsBox, 1);
        Grid.SetColumn(bitrateBox, 2);
        customPanel.Children.Add(heightBox);
        customPanel.Children.Add(fpsBox);
        customPanel.Children.Add(bitrateBox);
        var customHost = new Border
        {
            Child = customPanel,
            Padding = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed
        };

        // ---- Destination + dynamic provider state row ----
        var destinations = new[] { ShareDestination.Litterbox, ShareDestination.Catbox, ShareDestination.GoFile, ShareDestination.PixelDrain, ShareDestination.FileOnly };
        var destinationBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        foreach (var d in destinations)
        {
            var itemRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            itemRow.Children.Add(new FontIcon
            {
                Glyph = d == ShareDestination.FileOnly ? "\uE8C8" : "\uE753",
                FontSize = 13,
                Foreground = Brush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            itemRow.Children.Add(new TextBlock
            {
                Text = DestinationName(d, prefs),
                VerticalAlignment = VerticalAlignment.Center
            });
            destinationBox.Items.Add(new ComboBoxItem { Content = itemRow });
        }
        destinationBox.SelectedIndex = Math.Max(0, Array.IndexOf(destinations, initialDestination ?? prefs.Destination));

        var providerStateIcon = new FontIcon
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var providerStateText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var providerStateLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        providerStateLeft.Children.Add(providerStateIcon);
        providerStateLeft.Children.Add(providerStateText);

        var providerStateAction = new HyperlinkButton
        {
            Padding = new Thickness(2, 0, 0, 0),
            MinHeight = 0,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var providerStateInfoHost = new Border
        {
            Child = new FontIcon { Glyph = "\uE946", FontSize = 13, Foreground = Brush("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center },
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(4, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var providerStateRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        providerStateRight.Children.Add(providerStateAction);
        providerStateRight.Children.Add(providerStateInfoHost);

        var providerStateRow = new Grid { ColumnSpacing = 10, Margin = new Thickness(2, 7, 0, 0) };
        providerStateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        providerStateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        providerStateRow.Children.Add(providerStateLeft);
        Grid.SetColumn(providerStateRight, 1);
        providerStateRow.Children.Add(providerStateRight);

        // ---- Only the looped part ----
        CheckBox? rangeBox = null;
        if (range is { } r && job == null)
        {
            rangeBox = new CheckBox
            {
                Content = string.Format(loc["Share_OnlyLoop"], FormatTime(r.Start), FormatTime(r.Start + r.Length)),
                IsChecked = true,
                MinHeight = 0,
                Padding = new Thickness(8, 0, 0, 0),
                Margin = new Thickness(0, 12, 0, 0)
            };
        }

        // ---- Output file summary footer ----
        var outputDivider = new Border
        {
            Height = 1,
            Background = Brush("CardStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 16, 0, 12)
        };
        var outputIcon = new FontIcon
        {
            Glyph = "\uE714",
            FontSize = 16,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var outputHeading = new TextBlock
        {
            Text = loc["Share_OutputFile"],
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("TextFillColorPrimaryBrush")
        };
        var outputSpecs = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var outputTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        outputTextStack.Children.Add(outputHeading);
        outputTextStack.Children.Add(outputSpecs);
        var outputInfoHost = new Border
        {
            Child = new FontIcon { Glyph = "\uE946", FontSize = 13, Foreground = Brush("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center },
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(4, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        var outputRow = new Grid { ColumnSpacing = 12 };
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outputRow.Children.Add(outputIcon);
        Grid.SetColumn(outputTextStack, 1);
        outputRow.Children.Add(outputTextStack);
        Grid.SetColumn(outputInfoHost, 2);
        outputRow.Children.Add(outputInfoHost);

        // ---- Problems ----
        var noticeIcon = new FontIcon { FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        var noticeTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var noticeMessage = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorSecondaryBrush") };
        var noticeButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        var noticeText = new StackPanel { Spacing = 4 };
        noticeText.Children.Add(noticeTitle);
        noticeText.Children.Add(noticeMessage);
        noticeText.Children.Add(noticeButtons);
        var noticeGrid = new Grid { ColumnSpacing = 12 };
        noticeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        noticeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(noticeText, 1);
        noticeGrid.Children.Add(noticeIcon);
        noticeGrid.Children.Add(noticeText);
        var notice = new Border
        {
            Child = noticeGrid,
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 11, 14, 12),
            Visibility = Visibility.Collapsed
        };

        // ---- Progress view (flat, percentage next to progress bar) ----
        var progressRing = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stageTitleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var progressHeader = new Grid { ColumnSpacing = 10 };
        progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressHeader.Children.Add(progressRing);
        Grid.SetColumn(stageTitleText, 1);
        progressHeader.Children.Add(stageTitleText);

        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 5, CornerRadius = new CornerRadius(2.5), IsIndeterminate = true, VerticalAlignment = VerticalAlignment.Center };
        var percentText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var barRow = new Grid { ColumnSpacing = 10 };
        barRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        barRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        barRow.Children.Add(bar);
        Grid.SetColumn(percentText, 1);
        barRow.Children.Add(percentText);

        var detailText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        var hideHint = new TextBlock
        {
            Text = loc["Share_HideHint"],
            FontSize = 12,
            Foreground = Brush("TextFillColorTertiaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var progressPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        progressPanel.Children.Add(progressHeader);
        progressPanel.Children.Add(barRow);
        progressPanel.Children.Add(detailText);
        progressPanel.Children.Add(hideHint);

        // ---- Result panel ----
        var linkBox = new TextBox { IsReadOnly = true, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        linkBox.GotFocus += (s, e) => linkBox.SelectAll();

        var copyLink = new Button
        {
            Content = IconLabel("\uE71B", loc["Share_CopyLink"]),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7)
        };
        var copyPlayerLink = new Button
        {
            Content = IconLabel("\uE774", loc["Share_CopyPlayerLink"]),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(copyPlayerLink, loc["Share_PlayerLinkTip"]);
        string? playerLink = null;
        var openLink = new Button
        {
            Content = new FontIcon { Glyph = "\uE8A7", FontSize = 14 },
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(6)
        };
        ToolTipService.SetToolTip(openLink, loc["Share_OpenLink"]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(openLink, loc["Share_OpenLink"]);

        var linkLine = new Grid { ColumnSpacing = 6 };
        linkLine.ColumnDefinitions.Add(new ColumnDefinition());
        linkLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(openLink, 1);
        linkLine.Children.Add(linkBox);
        linkLine.Children.Add(openLink);

        var copyLine = new Grid { ColumnSpacing = 6 };
        copyLine.ColumnDefinitions.Add(new ColumnDefinition());
        copyLine.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumnSpan(copyLink, 2);
        Grid.SetColumn(copyPlayerLink, 1);
        copyLine.Children.Add(copyLink);
        copyLine.Children.Add(copyPlayerLink);

        var linkRow = new StackPanel { Spacing = 8 };
        linkRow.Children.Add(linkLine);
        linkRow.Children.Add(copyLine);

        var subtleStyle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        var copyFile = new Button
        {
            Style = subtleStyle,
            Content = IconLabel("\uE8C8", loc["Share_CopyVideo"]),
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(6)
        };
        var showFile = new Button
        {
            Style = subtleStyle,
            Content = IconLabel("\uEC50", loc["Share_ShowFile"]),
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(6)
        };
        var fileRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        fileRow.Children.Add(copyFile);
        fileRow.Children.Add(showFile);

        var resultIcon = new FontIcon { Glyph = "\uE73E", FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        var resultText = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        var resultHead = new Grid { ColumnSpacing = 10 };
        resultHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        resultHead.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(resultText, 1);
        resultHead.Children.Add(resultIcon);
        resultHead.Children.Add(resultText);

        var copyToast = new CopyFeedbackBanner(Brush, topMargin: 10);

        var resultInner = new StackPanel { Spacing = 10 };
        resultInner.Children.Add(resultHead);
        resultInner.Children.Add(linkRow);
        resultInner.Children.Add(fileRow);
        var resultPanel = new StackPanel { Spacing = 0, Visibility = Visibility.Collapsed };
        resultPanel.Children.Add(resultInner);
        resultPanel.Children.Add(copyToast.Root);

        var options = new StackPanel { Spacing = 0 };
        if (sequence == null)
        {
            options.Children.Add(qualityHeaderRow);
            options.Children.Add(qualityTrack);
            options.Children.Add(customHost);
        }
        options.Children.Add(SectionHeader(loc["Share_Destination"], topMargin: sequence == null ? 16 : 0));
        options.Children.Add(destinationBox);
        options.Children.Add(providerStateRow);
        if (rangeBox != null) options.Children.Add(rangeBox);
        if (sequence == null)
        {
            options.Children.Add(outputDivider);
            options.Children.Add(outputRow);
        }
        bool openEditor = false;

        var panel = new StackPanel { Spacing = 18, Width = 448, RequestedTheme = theme };
        panel.Children.Add(header);
        panel.Children.Add(options);
        panel.Children.Add(notice);
        panel.Children.Add(progressPanel);
        panel.Children.Add(resultPanel);

        var scroller = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            RequestedTheme = theme
        };

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = loc["Share_Title"],
            Content = scroller,
            PrimaryButtonText = loc["Share_Button"],
            CloseButtonText = loc["Common_Cancel"],
            DefaultButton = ContentDialogButton.Primary
        };
        ShareQuality quality = prefs.Quality;
        bool optionsInitialized = false;
        bool customShown = false;
        if (editButton != null)
        {
            editButton.Click += (s, e) =>
            {
                prefs.Quality = quality;
                prefs.Destination = Destination();
                _ = storage.SaveSettingsAsync(storage.CurrentSettings);
                openEditor = true;
                dialog.Hide();
            };
        }

        ShareDestination Destination() => destinations[Math.Max(0, destinationBox.SelectedIndex)];
        bool UseRange() => rangeBox?.IsChecked == true;

        void OpenSharingSettingsAndResume()
        {
            var resumeDestination = Destination();
            if (sequence == null) prefs.Quality = quality;
            prefs.Destination = resumeDestination;
            _ = storage.SaveSettingsAsync(storage.CurrentSettings);
            dialog.Hide();
            OpenSettingsRequested?.Invoke((r, t) => ShowAsync(
                clip, r, t,
                range: range,
                editBeforeSharing: editBeforeSharing,
                sequence: sequence,
                export: export,
                initialDestination: resumeDestination,
                editedExported: editedExported));
        }

        providerStateAction.Click += (s, e) => OpenSharingSettingsAndResume();

        // ---- State ----
        void ShowNotice(InfoBarSeverity severity, string title, string message, params (string Text, Action Click)[] actions)
        {
            bool warning = severity == InfoBarSeverity.Warning;
            notice.Background = Brush(warning ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorAttentionBackgroundBrush");
            noticeIcon.Glyph = warning ? "\uE7BA" : "\uE946";
            noticeIcon.Foreground = Brush(warning ? "SystemFillColorCautionBrush" : "AccentTextFillColorPrimaryBrush");
            noticeTitle.Text = title;
            noticeMessage.Text = message;
            noticeButtons.Children.Clear();
            foreach (var (text, click) in actions)
            {
                var b = new Button { Content = text, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 5, 12, 6) };
                b.Click += (s, e) => click();
                noticeButtons.Children.Add(b);
            }
            noticeButtons.Visibility = actions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            notice.Visibility = Visibility.Visible;
        }

        void Refresh()
        {
            if (job != null) return;
            SegmentedButtons.Select(quality switch
            {
                ShareQuality.Original => originalButton,
                ShareQuality.Custom => customButton,
                _ => compressedButton
            }, compressedButton, originalButton, customButton);

            bool wantCustom = quality == ShareQuality.Custom;
            if (!optionsInitialized)
            {
                customHost.Visibility = wantCustom ? Visibility.Visible : Visibility.Collapsed;
                customShown = wantCustom;
                optionsInitialized = true;
            }
            else if (wantCustom != customShown)
            {
                customShown = wantCustom;
                Motion.Reveal(customHost, wantCustom);
            }
            var destination = Destination();
            double seconds = UseRange() && range is { } rr ? rr.Length.TotalSeconds : subject.Duration.TotalSeconds;
            long originalBytes = UseRange() && subject.Duration.TotalSeconds > 0
                ? (long)(subject.FileSizeBytes * seconds / subject.Duration.TotalSeconds)
                : subject.FileSizeBytes;
            long target = prefs.TargetSizeMb * 1024L * 1024L;
            // A whole clip that already fits is sent as it is (see ShareService), so FFmpeg isn't needed for it
            bool alreadySmall = !UseRange() && originalBytes > 0 && originalBytes <= target;
            bool needsFfmpeg = sequence != null || (ShareService.NeedsFfmpeg(quality, UseRange()) && !(quality == ShareQuality.Compressed && alreadySmall));
            bool hasFfmpeg = FfmpegLocator.IsAvailable;
            long customBytes = ClipCompressor.EstimateCustomBytes(TimeSpan.FromSeconds(seconds), CustomKbps(subject, prefs));
            string outputLine;
            string outputTip;
            switch (quality)
            {
                case ShareQuality.Compressed when !alreadySmall:
                    outputLine = $"{string.Format(loc["Share_OutputUpTo"], prefs.TargetSizeMb)}  ·  {PlanText(seconds, target, subject)}";
                    outputTip = string.Format(loc["Share_InfoCompressed"], prefs.TargetSizeMb);
                    break;
                case ShareQuality.Compressed:
                    outputLine = string.IsNullOrEmpty(SourceText(subject)) ? Mb(originalBytes) : $"{Mb(originalBytes)}  ·  {SourceText(subject)}";
                    outputTip = loc["Share_InfoAlreadySmall"];
                    break;
                case ShareQuality.Custom:
                    outputLine = $"≈ {Mb(customBytes)}  ·  {CustomText(subject, prefs)}";
                    outputTip = loc["Share_InfoCustom"];
                    break;
                default:
                    outputLine = string.IsNullOrEmpty(SourceText(subject)) ? Mb(originalBytes) : $"{Mb(originalBytes)}  ·  {SourceText(subject)}";
                    outputTip = loc["Share_InfoOriginal"];
                    break;
            }
            outputSpecs.Text = outputLine;
            ToolTipService.SetToolTip(outputInfoHost, outputTip);

            long uploadBytes = quality switch
            {
                ShareQuality.Compressed => Math.Min(target, Math.Max(originalBytes, 1)),
                ShareQuality.Custom => customBytes,
                _ => originalBytes
            };
            var (hostTitle, hostFacts, hostDetail) = DestinationInfo(destination, prefs);
            bool hasPixelDrainKey = !string.IsNullOrWhiteSpace(GameIconCredentials.Unprotect(prefs.ProtectedPixelDrainKey));
            bool tooBig = sequence == null && ShareUploader.MaxBytes(destination) is long hostMax && uploadBytes > hostMax;

            // Dynamic provider status line
            providerStateIcon.Visibility = Visibility.Collapsed;
            providerStateAction.Visibility = Visibility.Collapsed;
            providerStateInfoHost.Visibility = Visibility.Collapsed;
            providerStateText.Foreground = Brush("TextFillColorSecondaryBrush");

            bool blocked = false;
            if (destination == ShareDestination.PixelDrain)
            {
                if (!hasPixelDrainKey)
                {
                    blocked = true;
                    providerStateIcon.Glyph = "\uE7BA";
                    providerStateIcon.Foreground = Brush("SystemFillColorCautionBrush");
                    providerStateIcon.Visibility = Visibility.Visible;
                    providerStateText.Text = loc["Share_AccountNotConnected"];
                    providerStateText.Foreground = Brush("SystemFillColorCautionBrush");
                    providerStateAction.Content = loc["Share_AccountConnect"];
                    providerStateAction.Visibility = Visibility.Visible;
                }
                else
                {
                    providerStateIcon.Glyph = "\uE930";
                    providerStateIcon.Foreground = Brush("SystemFillColorSuccessBrush");
                    providerStateIcon.Visibility = Visibility.Visible;
                    providerStateText.Text = loc["Share_AccountConnected"];
                    providerStateAction.Content = loc["Share_AccountManage"];
                    providerStateAction.Visibility = Visibility.Visible;
                }
            }
            else if (tooBig && ShareUploader.MaxBytes(destination) is long maxLimit)
            {
                blocked = true;
                providerStateIcon.Glyph = "\uE7BA";
                providerStateIcon.Foreground = Brush("SystemFillColorCautionBrush");
                providerStateIcon.Visibility = Visibility.Visible;
                providerStateText.Text = string.Format(loc["Share_TooBigMessage"], ShareUploader.HostName(destination), maxLimit / (1024 * 1024));
                providerStateText.Foreground = Brush("SystemFillColorCautionBrush");
            }
            else if (destination == ShareDestination.FileOnly)
            {
                providerStateText.Text = $"{hostFacts}  ·  {hostTitle}";
                ToolTipService.SetToolTip(providerStateInfoHost, hostDetail);
                providerStateInfoHost.Visibility = Visibility.Visible;
            }
            else
            {
                providerStateText.Text = $"{loc["Share_ProviderAnonymous"]}  ·  {hostTitle}";
                ToolTipService.SetToolTip(providerStateInfoHost, $"{hostFacts}\n{hostDetail}");
                providerStateInfoHost.Visibility = Visibility.Visible;
            }

            notice.Visibility = Visibility.Collapsed;
            if (needsFfmpeg && !hasFfmpeg)
            {
                blocked = true;
                var actions = new System.Collections.Generic.List<(string, Action)>();
                if (FfmpegLocator.IsWingetAvailable) actions.Add((loc["Share_FfmpegInstall"], () => _ = InstallFfmpegAsync(root, theme, dialog)));
                actions.Add((loc["Share_FfmpegLocate"], () => _ = LocateFfmpegAsync()));
                actions.Add((loc["Share_FfmpegDownload"], () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri(FfmpegLocator.DownloadPage))));
                ShowNotice(InfoBarSeverity.Informational, loc["Share_FfmpegTitle"],
                    loc[quality == ShareQuality.Compressed ? "Share_FfmpegMessage" : "Share_FfmpegMessageTrim"], actions.ToArray());
            }
            dialog.IsPrimaryButtonEnabled = !blocked;
        }

        void ShowJob()
        {
            if (job == null) return;
            options.Visibility = Visibility.Collapsed;
            if (editButton != null) editButton.Visibility = Visibility.Collapsed;
            notice.Visibility = Visibility.Collapsed;
            bool running = job.IsRunning;
            bool done = job.Stage == ShareStage.Done;
            progressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            progressRing.IsActive = running;
            resultPanel.Visibility = running ? Visibility.Collapsed : Visibility.Visible;

            bool indeterminate = job.IsIndeterminate || job.Stage == ShareStage.Preparing;
            stageTitleText.Text = string.IsNullOrEmpty(job.StageTitle) ? job.Status : job.StageTitle;
            // Only display genuine non-percent details (e.g., MB uploaded or host wait); never duplicate %
            detailText.Text = job.Detail;
            detailText.Visibility = string.IsNullOrEmpty(job.Detail) || job.Detail == stageTitleText.Text
                ? Visibility.Collapsed
                : Visibility.Visible;
            bar.IsIndeterminate = indeterminate;
            bar.Value = Math.Clamp(job.Progress, 0, 1);
            if (indeterminate)
            {
                percentText.Visibility = Visibility.Collapsed;
            }
            else
            {
                percentText.Text = $"{Math.Clamp((int)Math.Round(job.Progress * 100), 0, 99)}%";
                percentText.Visibility = Visibility.Visible;
            }

            dialog.PrimaryButtonText = string.Empty;
            dialog.SecondaryButtonText = running ? loc["Share_CancelJob"] : string.Empty;
            dialog.CloseButtonText = loc[running ? "Share_Hide" : "Share_Close"];
            if (running) return;

            bool hasLink = !string.IsNullOrEmpty(job.Link);
            linkRow.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;
            if (linkBox.Text != (job.Link ?? string.Empty))
            {
                copyLink.Content = IconLabel("\uE71B", loc["Share_CopyLink"]);
                copyPlayerLink.Content = IconLabel("\uE774", loc["Share_CopyPlayerLink"]);
            }
            linkBox.Text = job.Link ?? string.Empty;
            // The finished share's record carries the expiry the player link needs
            var record = hasLink ? service.History.FirstOrDefault(r => r.Link == job.Link) : null;
            playerLink = record != null ? PlayerLink.For(record) : null;
            copyPlayerLink.Visibility = playerLink != null ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(copyLink, playerLink != null ? 1 : 2);
            bool hasFile = job.OutputPath != null && File.Exists(job.OutputPath);
            fileRow.Visibility = done && hasFile ? Visibility.Visible : Visibility.Collapsed;
            copyFile.Visibility = job.FileCopied ? Visibility.Collapsed : Visibility.Visible;

            bool failed = job.Stage == ShareStage.Failed;
            resultIcon.Glyph = done ? "\uE73E" : job.Stage == ShareStage.Cancelled ? "\uE711" : "\uEA39";
            resultIcon.Foreground = Brush(done ? "AccentTextFillColorPrimaryBrush" : failed ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            resultText.Text = done && job.OutputBytes > 0 && job.Request.Quality != ShareQuality.Original
                ? $"{job.Status}  ·  {Mb(job.OutputBytes)}"
                : job.Status;

            // A failed or cancelled share can be tried again with other choices
            if (!done)
            {
                dialog.PrimaryButtonText = loc["Share_TryAgain"];
            }
        }

        void Attach(ShareJob j)
        {
            job = j;
            j.PropertyChanged += OnJobChanged;
            ShowJob();
        }

        void OnJobChanged(object? sender, PropertyChangedEventArgs e) => dialog.DispatcherQueue.TryEnqueue(ShowJob);

        compressedButton.Click += (s, e) => { quality = ShareQuality.Compressed; Refresh(); };
        originalButton.Click += (s, e) => { quality = ShareQuality.Original; Refresh(); };
        customButton.Click += (s, e) => { quality = ShareQuality.Custom; Refresh(); };
        void SaveCustom()
        {
            prefs.CustomHeight = heights[Math.Max(0, heightBox.SelectedIndex)];
            prefs.CustomFps = frameRates[Math.Max(0, fpsBox.SelectedIndex)];
            if (!double.IsNaN(bitrateBox.Value)) prefs.CustomVideoKbps = (int)Math.Round(Math.Clamp(bitrateBox.Value, 0.3, 100) * 1000);
            _ = storage.SaveSettingsAsync(storage.CurrentSettings);
            Refresh();
        }
        heightBox.SelectionChanged += (s, e) => SaveCustom();
        fpsBox.SelectionChanged += (s, e) => SaveCustom();
        bitrateBox.ValueChanged += (s, e) => SaveCustom();
        destinationBox.SelectionChanged += (s, e) => Refresh();
        if (rangeBox != null) rangeBox.Click += (s, e) => Refresh();
        copyLink.Click += (s, e) =>
        {
            if (job?.Link != null && ShareService.CopyText(job.Link))
            {
                FlashLabeledButton(copyLink, "\uE71B", loc["Share_CopyLink"], loc["Share_Copied"], Brush("AccentTextFillColorPrimaryBrush"));
                copyToast.Show(loc["Share_Toast_LinkCopied"]);
            }
        };
        copyPlayerLink.Click += (s, e) =>
        {
            if (playerLink != null && ShareService.CopyText(playerLink))
            {
                FlashLabeledButton(copyPlayerLink, "\uE774", loc["Share_CopyPlayerLink"], loc["Share_Copied"], Brush("AccentTextFillColorPrimaryBrush"));
                copyToast.Show(loc["Share_Toast_PlayerLinkCopied"]);
            }
        };
        openLink.Click += (s, e) =>
        {
            if (job?.Link != null) _ = Windows.System.Launcher.LaunchUriAsync(new Uri(job.Link));
        };
        copyFile.Click += async (s, e) =>
        {
            if (job?.OutputPath != null && await ShareService.CopyFileAsync(job.OutputPath))
            {
                FlashLabeledButton(copyFile, "\uE8C8", loc["Share_CopyVideo"], loc["Share_VideoCopied"], Brush("AccentTextFillColorPrimaryBrush"));
                copyToast.Show(loc["Share_Toast_VideoCopied"]);
            }
        };
        showFile.Click += (s, e) =>
        {
            if (job?.OutputPath != null)
            {
                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{job.OutputPath}\""); } catch { }
            }
        };

        void OnFfmpegChanged() => dialog.DispatcherQueue.TryEnqueue(Refresh);
        FfmpegLocator.Changed += OnFfmpegChanged;

        dialog.PrimaryButtonClick += (s, e) =>
        {
            // Keep the dialog open: it turns into the progress view
            e.Cancel = true;
            if (job != null && job.IsRunning) return;
            if (job != null)
            {
                // Try again: back to the choices
                job.PropertyChanged -= OnJobChanged;
                job = null;
                progressRing.IsActive = false;
                options.Visibility = Visibility.Visible;
                if (editButton != null) editButton.Visibility = Visibility.Visible;
                progressPanel.Visibility = resultPanel.Visibility = Visibility.Collapsed;
                dialog.PrimaryButtonText = loc["Share_Button"];
                dialog.SecondaryButtonText = string.Empty;
                dialog.CloseButtonText = loc["Common_Cancel"];
                Refresh();
                return;
            }

            if (sequence == null) prefs.Quality = quality;
            prefs.Destination = Destination();
            _ = storage.SaveSettingsAsync(storage.CurrentSettings);
            var request = sequence != null
                ? new ShareRequest(clip, export!.TargetSizeMb > 0 ? ShareQuality.Compressed : ShareQuality.Custom,
                    Destination(), Sequence: sequence, Export: export)
                : UseRange() && range is { } part
                ? new ShareRequest(clip, quality, Destination(), part.Start, part.Length)
                : new ShareRequest(clip, quality, Destination());
            var started = service.Start(request);
            if (sequence != null && editedExported != null)
            {
                void OnFinished(ShareJob completed)
                {
                    if (!ReferenceEquals(completed, started)) return;
                    service.JobFinished -= OnFinished;
                    if (completed.Stage == ShareStage.Done) editedExported();
                }
                if (started.IsRunning) service.JobFinished += OnFinished;
                else if (started.Stage == ShareStage.Done) editedExported();
            }
            Attach(started);
        };
        dialog.SecondaryButtonClick += (s, e) =>
        {
            e.Cancel = true;
            service.Cancel();
        };

        if (job != null) Attach(job);
        else Refresh();

        IsOpen = true;
        try
        {
            await dialog.ShowSafeAsync();
        }
        finally
        {
            IsOpen = false;
            FfmpegLocator.Changed -= OnFfmpegChanged;
            if (job != null) job.PropertyChanged -= OnJobChanged;
        }
        if (openEditor) editBeforeSharing?.Invoke(UseRange() ? range : null, Destination());
    }

    /// <summary>
    /// A clip's shares (the Shared badge and the clip menu open it): each link with its host, date and when it
    /// expires, the compressed copy it made, and what can be done with them. "Share again" opens the Share dialog.
    /// </summary>
    public static async Task ShowHistoryAsync(GameClip clip, XamlRoot? root, ElementTheme theme, Action? play = null)
    {
        if (root == null || IsOpen) return;
        var loc = Loc;
        var service = App.GetService<ShareService>();
        Brush Brush(string key) => ThemeBrushes.Get(key, theme);
        var subtle = (Style)Application.Current.Resources["SubtleButtonStyle"];

        var list = new StackPanel { Spacing = 12 };
        var scroll = new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        // ---- The original clip header (thumbnail always >= right text; action buttons cleanly below) ----
        var thumb = new Border
        {
            Width = 120,
            Height = 68,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brush("ControlFillColorSecondaryBrush")
        };
        if (clip.Thumbnail != null) thumb.Child = new Image { Source = clip.Thumbnail, Stretch = Stretch.UniformToFill };
        else _ = LoadThumbAsync(thumb, clip);
        var name = new TextBlock
        {
            Text = clip.DisplayName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(name, clip.DisplayName);
        var facts = new TextBlock
        {
            FontSize = 12,
            Text = Facts(clip),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = Brush("TextFillColorSecondaryBrush")
        };
        var headerText = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(name);
        headerText.Children.Add(facts);
        var headerRow = new Grid { ColumnSpacing = 12 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.Children.Add(thumb);
        Grid.SetColumn(headerText, 1);
        headerRow.Children.Add(headerText);

        bool originalExists = File.Exists(clip.FilePath);
        var playButton = new Button
        {
            Style = subtle,
            Content = IconLabel("\uE768", loc["Share_History_Play"], fontSize: 12),
            Padding = new Thickness(7, 3, 9, 3),
            MinHeight = 0,
            CornerRadius = new CornerRadius(6),
            IsEnabled = originalExists && play != null
        };
        var revealButton = new Button
        {
            Style = subtle,
            Content = IconLabel("\uEC50", loc["Share_ShowOriginal"], fontSize: 12),
            Padding = new Thickness(7, 3, 9, 3),
            MinHeight = 0,
            CornerRadius = new CornerRadius(6),
            IsEnabled = originalExists
        };
        var originalLinks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(-7, 4, 0, 0) };
        originalLinks.Children.Add(playButton);
        originalLinks.Children.Add(revealButton);

        var header = new StackPanel { Spacing = 0 };
        header.Children.Add(headerRow);
        header.Children.Add(originalLinks);

        var copyToast = new CopyFeedbackBanner(Brush, topMargin: 10);
        var topGroup = new StackPanel { Spacing = 0 };
        topGroup.Children.Add(header);
        topGroup.Children.Add(copyToast.Root);

        var panel = new StackPanel { Spacing = 16, Width = 472, RequestedTheme = theme };
        panel.Children.Add(topGroup);
        panel.Children.Add(scroll);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = loc["Share_History_Title"],
            Content = panel,
            PrimaryButtonText = loc["Share_History_ShareAgain"],
            CloseButtonText = loc["Share_Close"],
            DefaultButton = ContentDialogButton.Close
        };

        Button IconButton(string glyph, string tip, Action click, bool enabled = true)
        {
            var b = new Button
            {
                Style = subtle,
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                IsEnabled = enabled,
                Content = new FontIcon { Glyph = glyph, FontSize = 13 }
            };
            ToolTipService.SetToolTip(b, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip);
            b.Click += (s, e) => click();
            return b;
        }

        void Rebuild()
        {
            list.Children.Clear();
            var shares = service.SharesOf(clip.FilePath);
            if (shares.Count == 0)
            {
                list.Children.Add(new TextBlock { Text = loc["Share_History_Empty"], Foreground = Brush("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) });
                return;
            }
            foreach (var share in shares)
            {
                list.Children.Add(BuildRow(share));
            }
        }

        FrameworkElement BuildRow(SharedLink share)
        {
            bool expired = share.ExpiresUtc is DateTime until && until <= DateTime.UtcNow;
            bool hasCopy = share.CopyPath != null && File.Exists(share.CopyPath);
            bool permanent = share.ExpiresUtc == null && share.Destination == ShareDestination.Catbox;

            var icon = new FontIcon
            {
                Glyph = share.Link != null ? "\uE72D" : "\uE8C8",
                FontSize = 15,
                Width = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush(expired ? "TextFillColorTertiaryBrush" : "AccentTextFillColorPrimaryBrush")
            };
            var title = new TextBlock
            {
                Text = share.Link != null ? ShareUploader.HostName(share.Destination) : loc["Share_History_CopiedOnly"],
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            var when = new TextBlock
            {
                Text = WhenText(share.SharedUtc),
                FontSize = 12,
                Foreground = Brush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 1)
            };
            var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(icon);
            titleLeft.Children.Add(title);
            titleLeft.Children.Add(when);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -4, -7, -4)
            };
            if (share.Link != null)
            {
                Button? copyLink = null;
                copyLink = IconButton("\uE71B", loc["Share_CopyLink"], () =>
                {
                    if (ShareService.CopyText(share.Link) && copyLink != null)
                    {
                        FlashIconButton(copyLink, "\uE71B", loc["Share_CopyLink"], loc["Share_Copied"], Brush("AccentTextFillColorPrimaryBrush"));
                        copyToast.Show(loc["Share_Toast_LinkCopied"]);
                    }
                }, !expired);
                actions.Children.Add(copyLink);
                if (PlayerLink.For(share) is string playerLink)
                {
                    Button? copyPlayer = null;
                    copyPlayer = IconButton("\uE774", loc["Share_CopyPlayerLink"], () =>
                    {
                        if (ShareService.CopyText(playerLink) && copyPlayer != null)
                        {
                            FlashIconButton(copyPlayer, "\uE774", loc["Share_CopyPlayerLink"], loc["Share_Copied"], Brush("AccentTextFillColorPrimaryBrush"));
                            copyToast.Show(loc["Share_Toast_PlayerLinkCopied"]);
                        }
                    }, !expired);
                    actions.Children.Add(copyPlayer);
                }
            }
            Button? copyVideo = null;
            copyVideo = IconButton("\uE8C8", hasCopy ? loc["Share_CopyVideo"] : loc["Share_History_NoCopy"], async () =>
            {
                if (share.CopyPath != null && await ShareService.CopyFileAsync(share.CopyPath) && copyVideo != null)
                {
                    FlashIconButton(copyVideo, "\uE8C8", loc["Share_CopyVideo"], loc["Share_VideoCopied"], Brush("AccentTextFillColorPrimaryBrush"));
                    copyToast.Show(loc["Share_Toast_VideoCopied"]);
                }
            }, hasCopy);
            actions.Children.Add(copyVideo);
            actions.Children.Add(IconButton("\uEC50", loc["Share_ShowFile"], () =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{share.CopyPath}\""); } catch { }
            }, hasCopy));
            actions.Children.Add(IconButton("\uE74D", loc["Share_History_Remove"], () =>
            {
                service.Remove(share);
                Rebuild();
            }));

            var topLine = new Grid { ColumnSpacing = 8 };
            topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topLine.Children.Add(titleLeft);
            Grid.SetColumn(actions, 1);
            topLine.Children.Add(actions);

            var cardBody = new StackPanel { Spacing = 6 };
            cardBody.Children.Add(topLine);

            string detailLine = string.Join("  ·  ", new[] { QualityText(share), RangeText(share) }.Where(t => !string.IsNullOrEmpty(t)));
            if (!string.IsNullOrEmpty(detailLine))
            {
                cardBody.Children.Add(new TextBlock
                {
                    Text = detailLine,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = Brush("TextFillColorSecondaryBrush"),
                    Margin = new Thickness(24, 0, 0, 0)
                });
            }

            if (share.Link != null)
            {
                // Clean link (no box) with retention/expiry text next to it (no icon)
                var linkContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                linkContent.Children.Add(new FontIcon { Glyph = "\uE8A7", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
                linkContent.Children.Add(new TextBlock { Text = share.Link, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var link = new HyperlinkButton
                {
                    Content = linkContent,
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    NavigateUri = expired ? null : new Uri(share.Link),
                    IsEnabled = !expired,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var expiry = new TextBlock
                {
                    Text = ExpiryText(share),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = Brush(expired
                        ? "SystemFillColorCriticalBrush"
                        : permanent
                            ? "SystemFillColorSuccessBrush"
                            : "TextFillColorSecondaryBrush")
                };
                var linkExpiryRow = new Grid { ColumnSpacing = 12, Margin = new Thickness(24, 0, 0, 0) };
                linkExpiryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                linkExpiryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                linkExpiryRow.Children.Add(link);
                Grid.SetColumn(expiry, 1);
                linkExpiryRow.Children.Add(expiry);
                cardBody.Children.Add(linkExpiryRow);
            }

            return new Border
            {
                Child = cardBody,
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(8),
                Background = Brush("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = Brush("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1)
            };
        }

        playButton.Click += (s, e) =>
        {
            dialog.Hide();
            play?.Invoke();
        };
        revealButton.Click += (s, e) =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{clip.FilePath}\""); } catch { }
        };

        Rebuild();
        bool shareAgain = false;
        dialog.PrimaryButtonClick += (s, e) => shareAgain = true;

        IsOpen = true;
        try
        {
            await dialog.ShowSafeAsync();
        }
        finally
        {
            IsOpen = false;
        }
        if (shareAgain && originalExists) await ShowAsync(clip, root, theme,
            editBeforeSharing: (range, destination) => EditorLauncher.Open(clip, range: range, destination: destination));
    }

    private static string WhenText(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var culture = App.GetService<ILocalizationService>().CurrentCulture;
        return local.Date == DateTime.Today
            ? string.Format(Loc["Share_History_Today"], local.ToString("t", culture))
            : local.ToString("d MMM, HH:mm", culture);
    }

    private static string QualityText(SharedLink share)
    {
        string kind = share.Quality switch
        {
            ShareQuality.Original => Loc["Share_QualityOriginal"],
            ShareQuality.Custom => Loc["Share_QualityCustom"],
            _ => Loc["Share_History_Compressed"]
        };
        return share.Bytes > 0 ? $"{kind} {Mb(share.Bytes)}" : kind;
    }

    private static string RangeText(SharedLink share) =>
        share.StartMs is long s && share.LengthMs is long l
            ? $"{FormatTime(TimeSpan.FromMilliseconds(s))} → {FormatTime(TimeSpan.FromMilliseconds(s + l))}"
            : share.EditedTitle != null && share.LengthMs is long duration
                ? string.Format(Loc["Export_Duration"], FormatTime(TimeSpan.FromMilliseconds(duration)))
                : string.Empty;

    /// <summary>"Expires in 2 h 10 min", "Expired", or what the host does with the file.</summary>
    private static string ExpiryText(SharedLink share)
    {
        var loc = Loc;
        if (share.ExpiresUtc is DateTime until)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return loc["Share_History_Expired"];
            string span = left.TotalHours >= 1
                ? string.Format(loc["Share_History_HoursMinutes"], (int)left.TotalHours, left.Minutes)
                : string.Format(loc["Share_History_Minutes"], Math.Max(1, left.Minutes));
            return string.Format(loc["Share_History_ExpiresIn"], span);
        }
        return share.Destination switch
        {
            ShareDestination.GoFile => loc["Share_History_GoFileKeeps"],
            ShareDestination.PixelDrain => loc["Share_History_PixelDrainKeeps"],
            _ => loc["Share_History_Permanent"]
        };
    }

    private static async Task LoadThumbAsync(Border host, GameClip clip)
    {
        try
        {
            var image = await App.GetService<IThumbnailService>().GetThumbnailAsync(clip.FilePath, highPriority: true);
            if (image != null) host.Child = new Image { Source = image, Stretch = Stretch.UniformToFill };
        }
        catch { }
    }

    /// <summary>Asks before running winget (it installs software), then opens PowerShell for it.</summary>
    public static async Task InstallFfmpegAsync(XamlRoot? root, ElementTheme theme, ContentDialog? hostDialog = null)
    {
        var loc = Loc;
        if (hostDialog != null)
        {
            // Two ContentDialogs can't be open at once; the share dialog says enough already
            if (!FfmpegLocator.InstallWithWinget()) await Windows.System.Launcher.LaunchUriAsync(new Uri(FfmpegLocator.DownloadPage));
            return;
        }
        if (root == null) return;
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = loc["Share_FfmpegInstallTitle"],
            Content = new TextBlock { Text = loc["Share_FfmpegInstallMessage"], TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = loc["Share_FfmpegInstall"],
            CloseButtonText = loc["Common_Cancel"],
            DefaultButton = ContentDialogButton.Primary
        };
        if (await confirm.ShowSafeAsync() != ContentDialogResult.Primary) return;
        if (!FfmpegLocator.InstallWithWinget()) await Windows.System.Launcher.LaunchUriAsync(new Uri(FfmpegLocator.DownloadPage));
    }

    /// <summary>Lets the user point at an ffmpeg.exe they already have.</summary>
    public static async Task LocateFfmpegAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file != null && string.Equals(file.Name, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
            {
                FfmpegLocator.SetChosenPath(file.Path);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Share.LocateFfmpeg", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Texts
    // ---------------------------------------------------------------------------------------------

    private static string Mb(long bytes) => $"{(bytes / (1024.0 * 1024.0)).ToString("0.#", Loc.CurrentCulture)} {Loc["Unit_MB"]}";

    private static string FormatTime(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

    private static string Facts(GameClip clip)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (clip.Duration > TimeSpan.Zero) parts.Add(FormatTime(clip.Duration));
        if (clip.FileSizeBytes > 0) parts.Add(Mb(clip.FileSizeBytes));
        if (clip.VideoHeight > 0)
        {
            string res = $"{clip.VideoWidth}×{clip.VideoHeight}";
            if (clip.Framerate > 0) res += $" · {ClipMetadataService.FormatFramerate(clip.Framerate)} fps";
            parts.Add(res);
        }
        return string.Join("  ·  ", parts);
    }

    /// <summary>"720p · 60 fps": what the size limit buys for a clip this long.</summary>
    private static string PlanText(double seconds, long target, GameClip clip)
    {
        var plan = ClipCompressor.PlanFor(TimeSpan.FromSeconds(seconds), target, (int)clip.VideoHeight);
        bool cap = plan.FpsCap > 0 && !(clip.Framerate is > 0 and <= 31);
        int fps = cap ? plan.FpsCap : (int)Math.Round(clip.Framerate > 0 ? clip.Framerate : 60);
        return $"{plan.MaxHeight}p · {fps} fps";
    }

    /// <summary>"1200p · 60 fps": the clip as it is.</summary>
    private static string SourceText(GameClip clip)
    {
        if (clip.VideoHeight <= 0) return string.Empty;
        string text = $"{clip.VideoHeight}p";
        if (clip.Framerate > 0) text += $" · {ClipMetadataService.FormatFramerate(clip.Framerate)} fps";
        return text;
    }

    /// <summary>"1080p · 60 fps · 8 Mbit/s": the custom settings as they apply to this clip (they only scale down).</summary>
    private static string CustomText(GameClip clip, SharePreferences prefs)
    {
        int height = prefs.CustomHeight > 0 && (clip.VideoHeight <= 0 || prefs.CustomHeight < clip.VideoHeight)
            ? prefs.CustomHeight : (int)clip.VideoHeight;
        double fps = prefs.CustomFps > 0 && (clip.Framerate <= 0 || prefs.CustomFps < clip.Framerate)
            ? prefs.CustomFps : clip.Framerate;
        var parts = new System.Collections.Generic.List<string>();
        if (height > 0) parts.Add($"{height}p");
        if (fps > 0) parts.Add($"{ClipMetadataService.FormatFramerate(fps)} fps");
        parts.Add(string.Format(Loc["Share_InfoBitrate"], (CustomKbps(clip, prefs) / 1000.0).ToString("0.#", Loc.CurrentCulture)));
        return string.Join(" · ", parts);
    }

    private static int CustomKbps(GameClip clip, SharePreferences prefs) =>
        ClipCompressor.CustomKbps(clip.VideoWidth, clip.VideoHeight, clip.Framerate, prefs.CustomHeight, prefs.CustomFps, prefs.CustomVideoKbps);

    /// <summary>"72 h" / "72 год": how long Litterbox keeps a file.</summary>
    public static string HoursText(string expiry) => string.Format(Loc["Sharing_Hours"], expiry.TrimEnd('h'));

    public static string DestinationName(ShareDestination destination, SharePreferences prefs) => destination switch
    {
        ShareDestination.Litterbox => Loc["Share_DestLitterbox"],
        ShareDestination.Catbox => Loc["Share_DestCatbox"],
        ShareDestination.GoFile => Loc["Share_DestGoFile"],
        ShareDestination.PixelDrain => Loc["Share_DestPixelDrain"],
        _ => Loc["Share_DestFileOnly"]
    };

    /// <summary>What happens to a clip sent there: the main fact, the limits, and a sentence about the link.</summary>
    public static (string Title, string Facts, string Detail) DestinationInfo(ShareDestination destination, SharePreferences prefs) => destination switch
    {
        ShareDestination.Litterbox => (string.Format(Loc["Share_InfoKeptFor"], HoursText(prefs.LitterboxExpiry)),
            string.Format(Loc["Share_InfoAnonymousUpTo"], $"1 {Loc["Unit_GB"]}"), Loc["Share_InfoLitterbox"]),
        ShareDestination.Catbox => (Loc["Share_InfoPermanent"],
            string.Format(Loc["Share_InfoAnonymousUpTo"], $"200 {Loc["Unit_MB"]}"), Loc["Share_InfoCatbox"]),
        ShareDestination.GoFile => (Loc["Share_InfoGoFileTitle"], Loc["Share_InfoAnonymousNoLimit"], Loc["Share_InfoGoFile"]),
        ShareDestination.PixelDrain => (Loc["Share_InfoPixelDrainTitle"], Loc["Share_InfoPixelDrainFacts"], Loc["Share_InfoPixelDrain"]),
        _ => (Loc["Share_InfoFileOnlyTitle"], Loc["Share_InfoFileOnlyFacts"], Loc["Share_InfoFileOnly"])
    };

    /// <summary>The custom quality's choices, also offered in Settings.</summary>
    public static readonly int[] CustomHeights = { 0, 2160, 1440, 1080, 720, 540, 480 };
    public static readonly int[] CustomFrameRates = { 0, 120, 60, 30 };

    private static StackPanel IconLabel(string glyph, string text, Brush? iconBrush = null, double fontSize = 13)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = fontSize, VerticalAlignment = VerticalAlignment.Center };
        if (iconBrush != null) icon.Foreground = iconBrush;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
        sp.Children.Add(icon);
        sp.Children.Add(new TextBlock { Text = text, FontSize = fontSize, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    private static void FlashLabeledButton(Button button, string originalGlyph, string originalText, string feedbackText, Brush accentBrush)
    {
        var tag = new object();
        button.Tag = tag;
        button.Content = IconLabel("\uE73E", feedbackText, accentBrush);
        var timer = button.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(2000);
        timer.IsRepeating = false;
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            if (ReferenceEquals(button.Tag, tag))
            {
                button.Content = IconLabel(originalGlyph, originalText);
            }
        };
        timer.Start();
    }

    private static void FlashIconButton(Button button, string originalGlyph, string originalTip, string feedbackTip, Brush accentBrush)
    {
        var tag = new object();
        button.Tag = tag;
        button.Content = new FontIcon { Glyph = "\uE73E", FontSize = 13, Foreground = accentBrush };
        ToolTipService.SetToolTip(button, feedbackTip);
        var timer = button.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(2000);
        timer.IsRepeating = false;
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            if (ReferenceEquals(button.Tag, tag))
            {
                button.Content = new FontIcon { Glyph = originalGlyph, FontSize = 13 };
                ToolTipService.SetToolTip(button, originalTip);
            }
        };
        timer.Start();
    }

    /// <summary>Inline confirmation toast banner inside Share dialogs when copying links or video files.</summary>
    private sealed class CopyFeedbackBanner
    {
        private readonly TextBlock _text;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;
        private bool _visible;

        public Border Root { get; }

        public CopyFeedbackBanner(Func<string, Brush> brush, double topMargin = 0)
        {
            var icon = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 13,
                Foreground = brush("AccentTextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            _text = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = brush("TextFillColorPrimaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(icon);
            Grid.SetColumn(_text, 1);
            row.Children.Add(_text);

            var card = new Border
            {
                Child = row,
                Background = brush("SystemFillColorAttentionBackgroundBrush"),
                BorderBrush = brush("AccentFillColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8)
            };

            Root = new Border
            {
                Child = card,
                Padding = new Thickness(0, topMargin, 0, 0),
                Visibility = Visibility.Collapsed
            };
        }

        public void Show(string message)
        {
            _text.Text = message;
            if (!_visible)
            {
                _visible = true;
                Motion.Reveal(Root, true);
            }

            _timer ??= Root.DispatcherQueue.CreateTimer();
            _timer.Stop();
            _timer.Interval = TimeSpan.FromMilliseconds(2400);
            _timer.IsRepeating = false;
            _timer.Tick -= OnTimerTick;
            _timer.Tick += OnTimerTick;
            _timer.Start();
        }

        private void OnTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            if (!_visible) return;
            _visible = false;
            Motion.Reveal(Root, false);
        }
    }
}
