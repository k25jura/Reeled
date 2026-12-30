using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Models;
using Reeled.Services;
using Reeled.Services.Sharing;

namespace Reeled.Helpers;

internal static partial class ShareUi
{
    /// <summary>Quality, host and what's wrong with them: the part the dialogs for one and for several clips share.</summary>
    private sealed class ShareChoices
    {
        public readonly FrameworkElement QualityHeader, QualityTrack, CustomHost, ProviderRow, Notice;
        public readonly ComboBox DestinationBox;
        public ShareQuality Quality;

        /// <summary>The user picked something else.</summary>
        public event Action? Changed;
        public event Action? ManageAccount;

        private readonly ILocalizationService loc = Loc;
        private readonly SharePreferences prefs;
        private readonly ElementTheme theme;
        private readonly ShareDestination[] destinations;
        private readonly Action refreshQuality;
        private readonly Func<string?, bool> refreshProvider;
        private readonly Action<bool, string, string, (string Text, Action Click)[]> showNotice;

        private Brush Brush(string key) => ThemeBrushes.Get(key, theme);
        public ShareDestination Destination => destinations[Math.Max(0, DestinationBox.SelectedIndex)];
        public void RefreshQuality() => refreshQuality();
        /// <summary>Says what the host does with files, or <paramref name="tooBig"/>. True when sharing there can't start.</summary>
        public bool RefreshProvider(string? tooBig) => refreshProvider(tooBig);
        public void ShowNotice(bool warning, string title, string message, params (string Text, Action Click)[] actions) => showNotice(warning, title, message, actions);

        public void ShowFfmpegNotice(XamlRoot root, ContentDialog dialog, string message)
        {
            var actions = new List<(string, Action)>();
            if (FfmpegLocator.IsWingetAvailable) actions.Add((loc["Share_FfmpegInstall"], () => _ = InstallFfmpegAsync(root, theme, dialog)));
            actions.Add((loc["Share_FfmpegLocate"], () => _ = LocateFfmpegAsync()));
            actions.Add((loc["Share_FfmpegDownload"], () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri(FfmpegLocator.DownloadPage))));
            ShowNotice(false, loc["Share_FfmpegTitle"], message, actions.ToArray());
        }

        public TextBlock SectionHeader(string text, double topMargin = 0) => new()
        {
            Text = text,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("TextFillColorPrimaryBrush"),
            Margin = new Thickness(0, topMargin, 0, 8)
        };

        public ShareChoices(SharePreferences prefs, ElementTheme theme, ShareDestination? initialDestination)
        {
            this.prefs = prefs;
            this.theme = theme;
            Quality = prefs.Quality;

            // ---- Quality ----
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
            Helpers.Tip.Set(qualityHelpHost, loc["Share_QualityHelpTip"]);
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
            destinations = new[] { ShareDestination.Litterbox, ShareDestination.Catbox, ShareDestination.GoFile, ShareDestination.PixelDrain, ShareDestination.FileOnly };
            var destinationBox = DestinationBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(destinationBox, loc["Share_Destination"]);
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
                var item = new ComboBoxItem { Content = itemRow };
                // Its content is a panel, which has no name of its own to read out
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, DestinationName(d, prefs));
                destinationBox.Items.Add(item);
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

            QualityHeader = qualityHeaderRow;
            QualityTrack = qualityTrack;
            CustomHost = customHost;
            ProviderRow = providerStateRow;
            Notice = notice;

            bool optionsInitialized = false;
            bool customShown = false;
            refreshQuality = () =>
            {
                SegmentedButtons.Select(Quality switch
                {
                    ShareQuality.Original => originalButton,
                    ShareQuality.Custom => customButton,
                    _ => compressedButton
                }, compressedButton, originalButton, customButton);

                bool wantCustom = Quality == ShareQuality.Custom;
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
            };

            refreshProvider = tooBig =>
            {
                var destination = Destination;
                var (hostTitle, hostFacts, hostDetail) = DestinationInfo(destination, prefs);
                bool hasPixelDrainKey = !string.IsNullOrWhiteSpace(GameIconCredentials.Unprotect(prefs.ProtectedPixelDrainKey));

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
                else if (tooBig != null)
                {
                    blocked = true;
                    providerStateIcon.Glyph = "\uE7BA";
                    providerStateIcon.Foreground = Brush("SystemFillColorCautionBrush");
                    providerStateIcon.Visibility = Visibility.Visible;
                    providerStateText.Text = tooBig;
                    providerStateText.Foreground = Brush("SystemFillColorCautionBrush");
                }
                else if (destination == ShareDestination.FileOnly)
                {
                    providerStateText.Text = $"{hostFacts}  ·  {hostTitle}";
                    Helpers.Tip.Set(providerStateInfoHost, hostDetail);
                    providerStateInfoHost.Visibility = Visibility.Visible;
                }
                else
                {
                    providerStateText.Text = $"{loc["Share_ProviderAnonymous"]}  ·  {hostTitle}";
                    Helpers.Tip.Set(providerStateInfoHost, $"{hostFacts}\n{hostDetail}");
                    providerStateInfoHost.Visibility = Visibility.Visible;
                }
                return blocked;
            };

            showNotice = (warning, title, message, actions) =>
            {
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
            };

            void Pick(ShareQuality quality)
            {
                Quality = quality;
                Changed?.Invoke();
            }
            compressedButton.Click += (_, _) => Pick(ShareQuality.Compressed);
            originalButton.Click += (_, _) => Pick(ShareQuality.Original);
            customButton.Click += (_, _) => Pick(ShareQuality.Custom);
            destinationBox.SelectionChanged += (_, _) => Changed?.Invoke();
            providerStateAction.Click += (_, _) => ManageAccount?.Invoke();
            void SaveCustom()
            {
                prefs.CustomHeight = heights[Math.Max(0, heightBox.SelectedIndex)];
                prefs.CustomFps = frameRates[Math.Max(0, fpsBox.SelectedIndex)];
                if (!double.IsNaN(bitrateBox.Value)) prefs.CustomVideoKbps = (int)Math.Round(Math.Clamp(bitrateBox.Value, 0.3, 100) * 1000);
                var storage = App.GetService<ILocalStorageService>();
                _ = storage.SaveSettingsAsync(storage.CurrentSettings);
                Changed?.Invoke();
            }
            heightBox.SelectionChanged += (s, e) => SaveCustom();
            fpsBox.SelectionChanged += (s, e) => SaveCustom();
            bitrateBox.ValueChanged += (s, e) => SaveCustom();
        }
    }
}
