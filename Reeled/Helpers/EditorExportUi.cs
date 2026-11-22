using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Reeled.Models;
using Reeled.Models.Editing;
using Reeled.Services;
using Reeled.Services.Editing;

namespace Reeled.Helpers;

internal static class EditorExportUi
{
    public static async Task ShowAsync(Window owner, GameClip clip, EditSequence sequence, ElementTheme theme,
        ShareDestination? destination = null)
    {
        if (sequence.Segments.IsDefaultOrEmpty || owner.Content.XamlRoot is not { } root) return;
        var loc = App.GetService<ILocalizationService>();
        var prefs = App.GetService<ILocalStorageService>().CurrentSettings.Share ?? new SharePreferences();
        var renderer = new EditRenderer();
        var container = Choices(loc["Export_Format"], ["MP4 · H.264 / AAC", "WebM · VP9 / Opus"]);
        var encoder = Choices(loc["Export_Encoder"], [loc["Export_Auto"]]);
        var resolution = Choices(loc["Share_CustomResolution"], ShareUi.CustomHeights.Select(h =>
            h == 0 ? loc["Share_CustomSameAsClip"] : $"{h}p"));
        var fps = Choices(loc["Share_CustomFps"], ShareUi.CustomFrameRates.Select(f =>
            f == 0 ? loc["Share_CustomSameAsClip"] : $"{f} fps"));
        var mode = Choices(loc["Export_RateControl"], [loc["Share_Quality"], loc["Share_CustomBitrate"], loc["Export_TargetSize"]]);
        if (destination.HasValue && prefs.Quality != ShareQuality.Original)
            mode.SelectedIndex = prefs.Quality == ShareQuality.Compressed ? 2 : 1;
        if (destination.HasValue && prefs.Quality == ShareQuality.Custom)
        {
            resolution.SelectedIndex = Math.Max(0, Array.IndexOf(ShareUi.CustomHeights, prefs.CustomHeight));
            fps.SelectedIndex = Math.Max(0, Array.IndexOf(ShareUi.CustomFrameRates, prefs.CustomFps));
        }
        var quality = Number(loc["Export_Quality"], 0, 51, 23, 1);
        var bitrate = Number(loc["Share_CustomBitrate"], .03, 500, Math.Clamp(prefs.CustomVideoKbps / 1000d, .03, 500), .5);
        var size = Number(loc["Export_TargetSize"], .1, 100000, Math.Clamp(prefs.TargetSizeMb, 1, 100000), 1);
        var audio = Number(loc["Export_AudioBitrate"], 8, 512, 160, 16);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var rows = new StackPanel { Width = 420, Spacing = 12 };
        rows.Children.Add(Pair(container, encoder));
        rows.Children.Add(Pair(resolution, fps));
        var values = new Grid();
        values.Children.Add(quality);
        values.Children.Add(bitrate);
        values.Children.Add(size);
        rows.Children.Add(Pair(mode, values));
        rows.Children.Add(audio);
        rows.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = theme, Title = loc["Export_Title"],
            Content = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = loc[destination.HasValue ? "Share_Button" : "Export_Save"],
            SecondaryButtonText = loc[destination.HasValue ? "Export_Save" : "Share_Button"],
            CloseButtonText = loc["Common_Cancel"]
        };
        void UpdateMode()
        {
            quality.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            bitrate.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            size.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        mode.SelectionChanged += (_, _) => UpdateMode();
        UpdateMode();
        using var lifetime = new CancellationTokenSource();
        void OnClosed(object sender, WindowEventArgs args) => lifetime.Cancel();
        owner.Closed += OnClosed;
        int probe = 0;
        VideoEncoder[] encoders = [];
        async Task RefreshEncodersAsync()
        {
            int revision = ++probe;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = encoder.IsEnabled = false;
            try
            {
                var found = await renderer.GetEncodersAsync((ExportContainer)container.SelectedIndex, lifetime.Token);
                if (revision != probe || lifetime.IsCancellationRequested) return;
                encoders = found.Prepend(VideoEncoder.Auto).ToArray();
                encoder.Items.Clear();
                foreach (var value in encoders)
                    encoder.Items.Add(value switch
                    {
                        VideoEncoder.Auto => loc["Export_Auto"], VideoEncoder.Software => loc["Export_Software"],
                        VideoEncoder.Nvenc => "NVIDIA NVENC", VideoEncoder.Amf => "AMD AMF", _ => "Intel Quick Sync"
                    });
                encoder.SelectedIndex = !prefs.UseHardwareEncoder && found.Contains(VideoEncoder.Software)
                    ? Array.IndexOf(encoders, VideoEncoder.Software) : 0;
                error.Text = found.IsEmpty ? loc["Export_NoEncoder"] : string.Empty;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = encoder.IsEnabled = !found.IsEmpty;
            }
            catch (Exception ex) when (revision == probe && !lifetime.IsCancellationRequested)
            {
                error.Text = ex.Message;
            }
            catch (Exception) when (revision != probe || lifetime.IsCancellationRequested) { }
        }
        container.SelectionChanged += async (_, _) => await RefreshEncodersAsync();
        try
        {
            _ = RefreshEncodersAsync();
            while (!lifetime.IsCancellationRequested)
            {
                var result = await dialog.ShowSafeAsync();
                if (result == ContentDialogResult.None || lifetime.IsCancellationRequested) return;
                var rateBox = mode.SelectedIndex switch { 0 => quality, 1 => bitrate, _ => size };
                if (!double.IsFinite(rateBox.Value) || !double.IsFinite(audio.Value))
                {
                    error.Text = loc["Export_NumberRequired"];
                    continue;
                }
                var options = new ExportOptions
                {
                    Container = (ExportContainer)container.SelectedIndex, Encoder = encoders[encoder.SelectedIndex],
                    Height = ShareUi.CustomHeights[resolution.SelectedIndex], FrameRate = ShareUi.CustomFrameRates[fps.SelectedIndex],
                    VideoKbps = mode.SelectedIndex == 1 ? (int)Math.Round(bitrate.Value * 1000) : 0,
                    Quality = mode.SelectedIndex == 0 ? (int)quality.Value : 23,
                    TargetSizeMb = mode.SelectedIndex == 2 ? size.Value : 0,
                    AudioKbps = (int)audio.Value
                };
                bool share = (result == ContentDialogResult.Primary) == destination.HasValue;
                if (share)
                {
                    await ShareUi.ShowAsync(clip, root, theme, sequence: sequence, export: options, initialDestination: destination);
                    return;
                }
                try
                {
                    var extension = options.Container == ExportContainer.Mp4 ? ".mp4" : ".webm";
                    var picker = new FileSavePicker(owner.AppWindow.Id)
                    {
                        SuggestedFileName = Path.GetFileNameWithoutExtension(clip.FileName) + "-edited",
                        DefaultFileExtension = extension
                    };
                    picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), new List<string> { extension });
                    var file = await picker.PickSaveFileAsync();
                    if (file == null || lifetime.IsCancellationRequested) continue;
                    await RenderLocalAsync(renderer, sequence, options, file.Path, root, theme, loc, lifetime.Token);
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { error.Text = ex.Message; }
            }
        }
        finally
        {
            owner.Closed -= OnClosed;
            lifetime.Cancel();
        }
    }

    private static async Task RenderLocalAsync(EditRenderer renderer, EditSequence sequence, ExportOptions options,
        string path, XamlRoot root, ElementTheme theme, ILocalizationService loc, CancellationToken token)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var bar = new ProgressBar { Width = 320, Minimum = 0, Maximum = 1, IsIndeterminate = true };
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = theme, Title = loc["Export_Rendering"],
            Content = bar, CloseButtonText = loc["Common_Cancel"] };
        var progress = new Progress<double>(p => { bar.IsIndeterminate = false; bar.Value = p; });
        Task? render = null;
        async Task RunAsync()
        {
            try { await renderer.RenderAsync(sequence, path, options, progress, cancellation.Token); }
            finally { dialog.Hide(); }
        }
        dialog.Opened += (_, _) => render = RunAsync();
        dialog.CloseButtonClick += (_, _) => cancellation.Cancel();
        await dialog.ShowSafeAsync();
        if (render == null) return;
        cancellation.Cancel();
        await render;
        if (!token.IsCancellationRequested)
            await new ContentDialog { XamlRoot = root, RequestedTheme = theme, Title = loc["Export_Saved"],
                Content = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                CloseButtonText = loc["Share_Close"] }.ShowSafeAsync();
    }

    private static ComboBox Choices(string header, IEnumerable<string> items)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var item in items) box.Items.Add(item);
        box.SelectedIndex = 0;
        return box;
    }

    private static NumberBox Number(string header, double min, double max, double value, double step) =>
        new() { Header = header, Minimum = min, Maximum = max, Value = value, SmallChange = step,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };

    private static Grid Pair(FrameworkElement left, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }
}
