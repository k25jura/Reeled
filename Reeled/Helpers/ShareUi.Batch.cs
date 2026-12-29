using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Models;
using Reeled.Services;
using Reeled.Services.Sharing;

namespace Reeled.Helpers;

/// <summary>The Share dialog for several clips: one set of choices, then a queue with a link for each.</summary>
internal static partial class ShareUi
{
    /// <summary>"3 clips" in the current language.</summary>
    public static string ClipCount(int count) => $"{count} {Loc.FormatPlural("Plural_Clip", count)}";

    /// <summary>How a finished batch went, in one line.</summary>
    public static string BatchResult(ShareBatch batch)
    {
        int done = batch.DoneCount;
        if (done == 0) return Loc[batch.Items.Any(i => i.State == ShareItemState.Failed) ? "Share_Notify_FailedTitle" : "Share_Status_Cancelled"];
        if (done < batch.Items.Count) return string.Format(Loc[batch.FilesOnly ? "Share_ManyFilesPartly" : "Share_ManyPartly"], done, batch.Items.Count);
        return string.Format(Loc[batch.FilesOnly
            ? batch.Copied ? "Share_ManyFilesCopied" : "Share_ManyFilesDone"
            : batch.Copied ? "Share_ManyDoneCopied" : "Share_ManyDone"], ClipCount(done));
    }

    public static async Task ShowManyAsync(IReadOnlyList<GameClip> clips, XamlRoot? root, ElementTheme theme, ShareDestination? initialDestination = null)
    {
        if (root == null || IsOpen || clips.Count == 0) return;
        // One clip has more to choose from (the loop, the editor); a running share is shown as it is there
        if (clips.Count == 1 || App.GetService<ShareService>().IsBusy)
        {
            await ShowAsync(clips[0], root, theme, initialDestination: initialDestination);
            return;
        }
        if (clips.Count > ShareBatch.MaxClips)
        {
            await new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = theme,
                Title = Loc["Share_ManyTitle"],
                Content = new TextBlock { Text = string.Format(Loc["Share_ManyLimit"], ShareBatch.MaxClips, clips.Count), TextWrapping = TextWrapping.Wrap },
                CloseButtonText = Loc["Share_Close"],
                DefaultButton = ContentDialogButton.Close
            }.ShowSafeAsync();
            return;
        }
        await ShowBatchDialogAsync(clips, null, root, theme, initialDestination);
    }

    /// <summary>A batch that is running or finished.</summary>
    public static Task ShowBatchAsync(ShareBatch batch, XamlRoot? root, ElementTheme theme) =>
        root == null || IsOpen ? Task.CompletedTask : ShowBatchDialogAsync(batch.Items.Select(i => i.Clip).ToList(), batch, root, theme, null);

    private static async Task ShowBatchDialogAsync(IReadOnlyList<GameClip> selected, ShareBatch? batch, XamlRoot root, ElementTheme theme, ShareDestination? initialDestination)
    {
        var loc = Loc;
        var service = App.GetService<ShareService>();
        var storage = App.GetService<ILocalStorageService>();
        var prefs = storage.CurrentSettings.Share ??= new SharePreferences();
        var clips = selected.ToList();
        var subtle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        Brush Brush(string key) => ThemeBrushes.Get(key, theme);
        TextBlock Text(double size, string brush, bool strong = false) => new()
        {
            FontSize = size,
            Foreground = Brush(brush),
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid Columns(double spacing, int star, int count)
        {
            var grid = new Grid { ColumnSpacing = spacing };
            for (int i = 0; i < count; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = i == star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            return grid;
        }
        void Put(Grid grid, FrameworkElement child, int column)
        {
            Grid.SetColumn(child, column);
            grid.Children.Add(child);
        }
        Border Thumb(GameClip clip, double width, double height)
        {
            var host = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(4), Background = Brush("ControlFillColorSecondaryBrush") };
            if (clip.Thumbnail != null) host.Child = new Image { Source = clip.Thumbnail, Stretch = Stretch.UniformToFill };
            else _ = LoadThumbAsync(host, clip);
            return host;
        }

        // ---- Header: a stack of previews, what it adds up to, and the list ----
        var stack = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var countText = Text(13.5, "TextFillColorPrimaryBrush", strong: true);
        var totalText = Text(12, "TextFillColorSecondaryBrush");
        var headerText = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(countText);
        headerText.Children.Add(totalText);
        var chevron = new FontIcon { FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        var listLabel = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var listContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        listContent.Children.Add(listLabel);
        listContent.Children.Add(chevron);
        var listButton = new Button { Style = subtle, Content = listContent, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
        var header = Columns(12, 1, 3);
        Put(header, stack, 0);
        Put(header, headerText, 1);
        Put(header, listButton, 2);

        var rows = new StackPanel { Spacing = 2, Padding = new Thickness(0, 0, 12, 0) };
        var listHost = new Border
        {
            Child = new ScrollViewer { Content = rows, MaxHeight = 208, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled },
            Padding = new Thickness(0, 12, 0, 0),
            Visibility = Visibility.Collapsed
        };
        bool listShown = false;
        void ShowList(bool show, bool animate = true)
        {
            listShown = show;
            listLabel.Text = loc[show ? "Share_HideClips" : "Share_ShowClips"];
            AutomationProperties.SetName(listButton, listLabel.Text);
            chevron.Glyph = show ? "\uE70E" : "\uE70D";
            if (animate) Motion.Reveal(listHost, show);
            else listHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        listButton.Click += (_, _) => ShowList(!listShown);
        ShowList(false, animate: false);
        var top = new StackPanel();
        top.Children.Add(header);
        top.Children.Add(listHost);

        // ---- Choices ----
        var choices = new ShareChoices(prefs, theme, initialDestination);
        var sizeText = Text(12.5, "TextFillColorSecondaryBrush");
        sizeText.Margin = new Thickness(2, 7, 0, 0);
        var options = new StackPanel();
        options.Children.Add(choices.QualityHeader);
        options.Children.Add(choices.QualityTrack);
        options.Children.Add(choices.CustomHost);
        options.Children.Add(sizeText);
        options.Children.Add(choices.SectionHeader(loc["Share_Destination"], topMargin: 16));
        options.Children.Add(choices.DestinationBox);
        options.Children.Add(choices.ProviderRow);

        // ---- Progress ----
        var ring = new ProgressRing { Width = 16, Height = 16, IsActive = false };
        var positionText = Text(14, "TextFillColorPrimaryBrush", strong: true);
        AutomationProperties.SetLiveSetting(positionText, AutomationLiveSetting.Polite);
        var progressHead = Columns(10, 1, 2);
        Put(progressHead, ring, 0);
        Put(progressHead, positionText, 1);
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 5, CornerRadius = new CornerRadius(2.5), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(bar, loc["Share_ManyTitle"]);
        var percentText = Text(12, "TextFillColorSecondaryBrush", strong: true);
        var barRow = Columns(10, 0, 2);
        Put(barRow, bar, 0);
        Put(barRow, percentText, 1);
        var stageText = Text(12, "TextFillColorSecondaryBrush");
        var hideHint = Text(12, "TextFillColorTertiaryBrush");
        hideHint.Text = loc["Share_HideHint"];
        hideHint.TextWrapping = TextWrapping.Wrap;
        var progressPanel = new StackPanel { Spacing = 8 };
        foreach (var child in new FrameworkElement[] { progressHead, barRow, stageText, hideHint }) progressPanel.Children.Add(child);

        // ---- Result ----
        var resultIcon = new FontIcon { FontSize = 16 };
        var resultText = Text(13.5, "TextFillColorPrimaryBrush", strong: true);
        resultText.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(resultText, AutomationLiveSetting.Polite);
        var resultHead = Columns(10, 1, 2);
        Put(resultHead, resultIcon, 0);
        Put(resultHead, resultText, 1);
        var copyAll = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7)
        };
        var toast = new CopyFeedbackBanner(Brush, topMargin: 10);
        var resultPanel = new StackPanel();
        resultPanel.Children.Add(resultHead);
        resultPanel.Children.Add(copyAll);
        resultPanel.Children.Add(toast.Root);
        copyAll.Margin = new Thickness(0, 12, 0, 0);

        var panel = new StackPanel { Spacing = 18, Width = 448, RequestedTheme = theme };
        foreach (var child in new FrameworkElement[] { top, options, choices.Notice, progressPanel, resultPanel }) panel.Children.Add(child);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = loc["Share_ManyTitle"],
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, RequestedTheme = theme }
        };

        Button RowButton(string glyph, string tip)
        {
            var button = new Button { Style = subtle, Content = new FontIcon { Glyph = glyph, FontSize = 12 }, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
            Tip.Set(button, tip);
            return button;
        }

        Grid Row(GameClip clip, out TextBlock detail)
        {
            var row = Columns(10, 1, 3);
            row.MinHeight = 40;
            var name = Text(13, "TextFillColorPrimaryBrush");
            name.Text = clip.DisplayName;
            detail = Text(12, "TextFillColorSecondaryBrush");
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(name);
            text.Children.Add(detail);
            Put(row, Thumb(clip, 56, 32), 0);
            Put(row, text, 1);
            return row;
        }

        // ---- Before starting ----
        long Size(GameClip clip)
        {
            long target = prefs.TargetSizeMb * 1024L * 1024L;
            return choices.Quality switch
            {
                ShareQuality.Compressed => Math.Min(target, Math.Max(clip.FileSizeBytes, 1)),
                ShareQuality.Custom => ClipCompressor.EstimateCustomBytes(clip.Duration, CustomKbps(clip, prefs)),
                _ => clip.FileSizeBytes
            };
        }

        void Remove(IReadOnlyCollection<GameClip> gone)
        {
            int index = clips.IndexOf(gone.First());
            clips.RemoveAll(gone.Contains);
            ShowClips();
            Refresh();
            // Keep the keyboard where it was instead of throwing it back to the top
            if (listShown && clips.Count > 1 && rows.Children[Math.Min(index, clips.Count - 1)] is Grid row) (row.Children[^1] as Button)?.Focus(FocusState.Programmatic);
            else listButton.Focus(FocusState.Programmatic);
        }

        void ShowTotals()
        {
            countText.Text = ClipCount(clips.Count);
            var total = TimeSpan.FromTicks(clips.Sum(c => c.Duration.Ticks));
            string size = Mb(clips.Sum(c => c.FileSizeBytes));
            totalText.Text = total > TimeSpan.Zero ? $"{FormatTime(total)}  ·  {size}" : size;
        }

        void ShowClips()
        {
            ShowTotals();
            stack.Children.Clear();
            int shown = Math.Min(3, clips.Count);
            for (int i = shown - 1; i >= 0; i--)
            {
                var thumb = Thumb(clips[i], 80, 45);
                thumb.HorizontalAlignment = HorizontalAlignment.Left;
                thumb.VerticalAlignment = VerticalAlignment.Top;
                thumb.Margin = new Thickness(i * 8, (shown - 1 - i) * 6, 0, 0);
                thumb.BorderBrush = Brush("SolidBackgroundFillColorBaseBrush");
                thumb.BorderThickness = new Thickness(1);
                stack.Children.Add(thumb);
            }
            if (batch != null) return;
            rows.Children.Clear();
            foreach (var clip in clips)
            {
                var row = Row(clip, out var detail);
                detail.Text = Facts(clip);
                if (clips.Count > 1)
                {
                    var remove = RowButton("\uE711", string.Format(loc["Share_RemoveClip"], clip.DisplayName));
                    remove.Click += (_, _) => Remove([clip]);
                    Put(row, remove, 2);
                }
                rows.Children.Add(row);
            }
        }

        bool noticeShown = false;
        void Refresh()
        {
            if (batch != null) return;
            choices.RefreshQuality();
            var quality = choices.Quality;
            var destination = choices.Destination;
            sizeText.Text = quality == ShareQuality.Compressed
                ? string.Format(loc["Share_ManyUpTo"], prefs.TargetSizeMb)
                : string.Format(loc["Share_ManyTotal"], (quality == ShareQuality.Custom ? "≈ " : "") + Mb(clips.Sum(Size)));

            bool blocked = choices.RefreshProvider(null);
            choices.Notice.Visibility = Visibility.Collapsed;
            long target = prefs.TargetSizeMb * 1024L * 1024L;
            bool needsFfmpeg = ShareService.NeedsFfmpeg(quality, false) && !(quality == ShareQuality.Compressed && clips.All(c => c.FileSizeBytes > 0 && c.FileSizeBytes <= target));
            var tooBig = ShareUploader.MaxBytes(destination) is long max ? clips.Where(c => Size(c) > max).ToList() : [];
            if (needsFfmpeg && !FfmpegLocator.IsAvailable)
            {
                blocked = true;
                choices.ShowFfmpegNotice(root, dialog, loc[quality == ShareQuality.Compressed ? "Share_FfmpegMessage" : "Share_FfmpegMessageTrim"]);
            }
            else if (tooBig.Count > 0)
            {
                blocked = true;
                string names = string.Join(", ", tooBig.Take(3).Select(c => c.DisplayName)) + (tooBig.Count > 3 ? "…" : "");
                choices.ShowNotice(true, string.Format(loc["Share_ManyTooBigTitle"], ShareUploader.HostName(destination), ClipCount(tooBig.Count)),
                    $"{names}\n{string.Format(loc["Share_TooBigMessage"], ShareUploader.HostName(destination), ShareUploader.MaxBytes(destination)!.Value / (1024 * 1024))}",
                    tooBig.Count < clips.Count ? [(loc["Share_ManySkip"], () => Remove(tooBig))] : []);
            }
            dialog.IsPrimaryButtonEnabled = !blocked;
            // With the list open the notice and its buttons can end up below the fold
            bool notice = choices.Notice.Visibility == Visibility.Visible;
            if (notice && !noticeShown)
                dialog.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    panel.UpdateLayout();
                    choices.Notice.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !Motion.IsReduced });
                });
            noticeShown = notice;
        }

        // ---- While it runs and after ----
        var watched = new List<ShareBatchItem>();
        void ShowItems()
        {
            foreach (var item in watched) item.PropertyChanged -= OnItemChanged;
            watched.Clear();
            rows.Children.Clear();
            foreach (var item in batch!.Items)
            {
                item.PropertyChanged += OnItemChanged;
                watched.Add(item);
                rows.Children.Add(ItemRow(item));
            }
        }

        Grid ItemRow(ShareBatchItem item)
        {
            var row = Row(item.Clip, out var detail);
            detail.Text = item.State switch
            {
                ShareItemState.Waiting => loc["Share_ManyWaiting"],
                ShareItemState.Running => loc["Share_ManyRunning"],
                ShareItemState.Cancelled => loc["Share_Status_Cancelled"],
                ShareItemState.Failed => item.Job?.Error ?? loc["Share_Notify_FailedTitle"],
                _ => item.Link ?? loc["Share_Status_FileReady"]
            };
            if (item.State == ShareItemState.Failed)
            {
                detail.Foreground = Brush("SystemFillColorCriticalBrush");
                detail.TextWrapping = TextWrapping.Wrap;
            }
            if (item.State == ShareItemState.Done)
            {
                bool link = item.Link != null;
                string glyph = link ? "\uE71B" : "\uE8C8";
                string tip = $"{loc[link ? "Share_CopyLink" : "Share_CopyVideo"]}: {item.Clip.DisplayName}";
                var copy = RowButton(glyph, tip);
                copy.Click += async (_, _) =>
                {
                    bool ok = link ? ShareService.CopyText(item.Link!) : item.Job?.OutputPath is { } path && await ShareService.CopyFileAsync(path);
                    if (ok) FlashIconButton(copy, glyph, tip, loc[link ? "Share_Copied" : "Share_VideoCopied"], Brush("AccentTextFillColorPrimaryBrush"));
                };
                Put(row, copy, 2);
            }
            return row;
        }

        void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            int index = watched.IndexOf((ShareBatchItem)sender!);
            if (index >= 0 && index < rows.Children.Count) rows.Children[index] = ItemRow(watched[index]);
        }

        bool? shownRunning = null;
        void ShowBatch()
        {
            if (batch == null) return;
            bool running = batch.IsRunning;
            if (running)
            {
                string position = string.Format(loc["Share_ManyProgress"], Math.Max(1, batch.Position), batch.RunCount);
                if (batch.Current is { } current)
                {
                    position += $"  ·  {current.Clip.DisplayName}";
                    stageText.Text = current.Job?.StageTitle ?? loc["Share_Status_Preparing"];
                }
                if (positionText.Text != position) positionText.Text = position;
                bar.Value = batch.Progress;
                percentText.Text = $"{Math.Clamp((int)(batch.Progress * 100), 0, 99)}%";
            }
            if (shownRunning == running) return;
            shownRunning = running;

            options.Visibility = choices.Notice.Visibility = Visibility.Collapsed;
            progressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            resultPanel.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            ring.IsActive = running;
            bool retry = !running && batch.HasUnfinished;
            dialog.IsPrimaryButtonEnabled = true;
            dialog.PrimaryButtonText = retry ? loc["Share_TryAgain"] : string.Empty;
            dialog.SecondaryButtonText = running ? loc["Share_CancelJob"] : string.Empty;
            dialog.CloseButtonText = loc[running ? "Share_Hide" : "Share_Close"];
            dialog.DefaultButton = retry && batch.DoneCount == 0 ? ContentDialogButton.Primary : ContentDialogButton.None;
            if (running) return;

            bool all = !batch.HasUnfinished;
            bool failed = batch.Items.Any(i => i.State == ShareItemState.Failed);
            resultIcon.Glyph = all ? "\uE73E" : failed ? "\uEA39" : "\uE711";
            resultIcon.Foreground = Brush(all ? "AccentTextFillColorPrimaryBrush" : failed ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            resultText.Text = BatchResult(batch);
            copyAll.Visibility = batch.DoneCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            copyAll.Content = IconLabel(CopyGlyph(), CopyLabel());
            AutomationProperties.SetName(copyAll, CopyLabel());
            // What went wrong is in the list
            if (failed && !listShown) ShowList(true, animate: panel.IsLoaded);
        }
        string CopyGlyph() => batch!.FilesOnly ? "\uE8C8" : "\uE71B";
        string CopyLabel() => loc[batch!.FilesOnly ? "Share_CopyAllVideos" : "Share_CopyAllLinks"];

        void OnBatchChanged(object? sender, PropertyChangedEventArgs e) => ShowBatch();
        void Attach(ShareBatch started)
        {
            batch = started;
            ShowItems();
            batch.PropertyChanged += OnBatchChanged;
            ShowBatch();
        }

        copyAll.Click += async (_, _) =>
        {
            if (batch == null || !(batch.FilesOnly ? await batch.CopyFilesAsync() : batch.CopyLinks())) return;
            FlashLabeledButton(copyAll, CopyGlyph(), CopyLabel(), loc["Share_Copied"], Brush("TextOnAccentFillColorPrimaryBrush"));
            toast.Show(loc[batch.FilesOnly ? "Share_Toast_VideosCopied" : "Share_Toast_LinksCopied"]);
        };

        choices.Changed += Refresh;
        choices.ManageAccount += () =>
        {
            var resume = choices.Destination;
            prefs.Quality = choices.Quality;
            prefs.Destination = resume;
            _ = storage.SaveSettingsAsync(storage.CurrentSettings);
            dialog.Hide();
            OpenSettingsRequested?.Invoke((r, t) => ShowManyAsync(clips, r, t, resume));
        };
        void OnFfmpegChanged() => dialog.DispatcherQueue.TryEnqueue(Refresh);

        dialog.PrimaryButtonClick += (sender, e) =>
        {
            e.Cancel = true; // the dialog turns into the progress view
            if (service.IsBusy) return;
            if (batch != null)
            {
                service.Start(batch);
                return;
            }
            prefs.Quality = choices.Quality;
            prefs.Destination = choices.Destination;
            _ = storage.SaveSettingsAsync(storage.CurrentSettings);
            var next = new ShareBatch(clips.Select(c => new ShareRequest(c, choices.Quality, choices.Destination)));
            service.Start(next);
            Attach(next);
        };
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            service.Cancel();
        };

        bool closed = false;
        async Task ReadMissingAsync()
        {
            // Clips that were never on screen have no length yet, and sizes are worked out from it
            var metadata = App.GetService<IClipMetadataService>();
            foreach (var clip in clips.Where(c => c.Duration <= TimeSpan.Zero).ToList())
            {
                if (closed || batch != null) return;
                try { await metadata.PopulateMetadataAsync(clip); }
                catch (Exception ex) { Log.Error("Share.ReadClip", ex); }
                if (closed || batch != null) return;
                ShowTotals();
                Refresh();
            }
        }

        ShowClips();
        if (batch != null)
        {
            Attach(batch);
        }
        else
        {
            progressPanel.Visibility = resultPanel.Visibility = Visibility.Collapsed;
            dialog.PrimaryButtonText = loc["Share_Button"];
            dialog.CloseButtonText = loc["Common_Cancel"];
            dialog.DefaultButton = ContentDialogButton.Primary;
            Refresh();
            _ = ReadMissingAsync();
        }

        FfmpegLocator.Changed += OnFfmpegChanged;
        IsOpen = true;
        try
        {
            await dialog.ShowSafeAsync();
        }
        finally
        {
            closed = true;
            IsOpen = false;
            FfmpegLocator.Changed -= OnFfmpegChanged;
            if (batch != null) batch.PropertyChanged -= OnBatchChanged;
            foreach (var item in watched) item.PropertyChanged -= OnItemChanged;
        }
    }
}
