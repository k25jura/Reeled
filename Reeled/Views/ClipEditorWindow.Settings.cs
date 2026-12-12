using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Models.Editing;
using Reeled.Services;
using Reeled.Services.Editing;
using Reeled.ViewModels;
using Windows.Foundation;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private static readonly int[] PresetHeights = [0, 720, 1080, 1440, 2160];
    private bool settingsOpen;
    private int settingsPage;
    private EditCanvas? shownCanvas;
    private ExportContainer? shownFormat;
    private bool shownHasMedia;
    private TimeSpan shownTimelineDuration;
    private TimeSpan? shownTimelineLength;
    private int shownSettingsPage = -1;
    private SourceMedia? shownSettingsSource;
    private CancellationTokenSource? localExport;
    private int encoderProbe;

    private double SettingsPanelWidth => Math.Clamp(Root.ActualWidth * .29, 230, 350);

    private void ProjectSettingsClick(object sender, RoutedEventArgs e) => ShowSettingsPanel(!settingsOpen || settingsPage != 0, 0);

    private void BuildSettingsTabs()
    {

        SettingsSave.Content = L("SaveProjectShort");
        SettingsSaveAs.Content = L("SaveProjectAsShort");
        Describe(SettingsSave, ShortcutTip("SaveProject", "Ctrl+S"));
        Describe(SettingsSaveAs, ShortcutTip("SaveProjectAs", "Ctrl+Shift+S"));
        BuildEditorTabs(SettingsTabs, [L("ProjectSettings"), loc["Export_Title"]], settingsPage,
            page => ShowSettingsPanel(true, page));
    }

    private void ApplySettingsLayout()
    {
        double width = SettingsPanelWidth;
        SettingsHost.Width = width;
        SettingsSidebar.Visibility = !previewFullscreen && (settingsOpen || settingsClosing) ? Visibility.Visible : Visibility.Collapsed;
        SettingsClip.Rect = new Rect(0, 0, width, Math.Max(0, SettingsHost.ActualHeight));
        SettingsSpacer.Width = !previewFullscreen && settingsOpen ? width : 0;
    }

    private void SettingsHostResized(object sender, SizeChangedEventArgs e) =>
        SettingsClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);

    private void ShowSettingsPanel(bool show, int page)
    {
        if (exportDialogOpen && page != settingsPage) return;
        if (show && !settingsOpen && Root.ActualWidth < 900 && projectPanelOpen) ShowProjectPanel(false);
        bool pageChanged = settingsPage != page;
        settingsPage = page;
        if (show && (pageChanged || !settingsOpen))
        {
            SettingsScroll.ChangeView(null, 0, null, true);
            if (!exportDialogOpen) SettingsMessage.Text = "";
        }
        if (settingsOpen == show)
        {
            if (pageChanged) RefreshSettings(force: true);
            return;
        }
        settingsOpen = show;
        AnimateSidebar(project: false, show);
        if (show) RefreshSettings();
    }

    private void RefreshSettings(bool force = false)
    {
        if (!settingsOpen || exportDialogOpen) return;
        var sequence = document.Sequence;
        bool hasMedia = sequence.Duration > TimeSpan.Zero;
        var source = sequence.PrimarySource;
        if (!force && shownSettingsPage == settingsPage && shownCanvas == sequence.Canvas && shownFormat == sequence.OutputFormat &&
            shownHasMedia == hasMedia && shownSettingsSource == source &&
            shownTimelineDuration == sequence.Duration && shownTimelineLength == sequence.TimelineLength) return;
        shownSettingsPage = settingsPage;
        shownCanvas = sequence.Canvas;
        shownFormat = sequence.OutputFormat;
        shownHasMedia = hasMedia;
        shownTimelineDuration = sequence.Duration;
        shownTimelineLength = sequence.TimelineLength;
        shownSettingsSource = source;
        encoderProbe++;
        SettingsContent.Children.Clear();
        SettingsExportActions.Children.Clear();
        SettingsExportActions.Visibility = Visibility.Collapsed;
        BuildSettingsTabs();
        SettingsSaveActions.Visibility = settingsPage == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (settingsPage == 0) BuildProjectSettings(sequence);
        else if (hasMedia) BuildExportSettings(sequence);
        else SettingsContent.Children.Add(Label(L("TimelineEmpty")));
    }

    private void BuildProjectSettings(EditSequence sequence)
    {
        var viewport = InspectorSection(SettingsContent, L("Canvas"), "\uE7F4", key: "project-frame");
        var fields = viewport.Fields;
        var canvas = sequence.Canvas;
        var source = sequence.PrimarySource;
        var (effectiveWidth, effectiveHeight, effectiveFps) = EffectiveFrame(canvas, source);
        var heights = PresetHeights;
        int preset = Array.IndexOf(heights, canvas.Height);
        var resolution = SettingsChoice(loc["Share_CustomSameAsClip"], "720p", "1080p", "1440p", "2160p", L("CustomFrame"));
        resolution.SelectedIndex = !canvas.CustomResolution && preset >= 0 && (canvas.Width == 0 || canvas.Width * 9 == canvas.Height * 16)
            ? preset : heights.Length;
        var frameBlock = new StackPanel { Spacing = 0, Tag = fields.Tag };
        AddParameter(frameBlock, loc["Share_CustomResolution"], resolution, 124);
        bool custom = resolution.SelectedIndex == heights.Length;
        var frameInfo = Label($"{effectiveWidth} × {effectiveHeight}", 12);
        frameInfo.Foreground = Brush("TextFillColorSecondaryBrush");
        frameInfo.Margin = new Thickness(0, 6, 0, 0);
        frameInfo.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        frameBlock.Children.Add(frameInfo);
        var dimensions = new StackPanel { Spacing = 8, Padding = new Thickness(0, 8, 0, 0), Tag = fields.Tag,
            Visibility = custom ? Visibility.Visible : Visibility.Collapsed, Opacity = custom ? 1 : 0 };
        ClipAnimatedBody(dimensions);
        frameBlock.Children.Add(dimensions);
        fields.Children.Add(frameBlock);
        int customWidth = Math.Clamp(2 * (effectiveWidth / 2), 2, 7680);
        int customHeight = Math.Clamp(2 * (effectiveHeight / 2), 2, 4320);
        Parameter(dimensions, "CanvasWidth", customWidth, 2, 7680, value =>
        {
            if (!EvenDimension(value)) return null;
            customWidth = (int)value;
            Apply(document.Sequence.Canvas with { Width = customWidth }, document.Sequence.OutputFormat);
            return value;
        });
        Parameter(dimensions, "CanvasHeight", customHeight, 2, 4320, value =>
        {
            if (!EvenDimension(value)) return null;
            customHeight = (int)value;
            Apply(document.Sequence.Canvas with { Height = customHeight }, document.Sequence.OutputFormat);
            return value;
        });
        resolution.SelectionChanged += (_, _) =>
        {
            int index = resolution.SelectedIndex;
            if (index < 0) return;
            bool show = index == heights.Length;
            if (show != custom)
            {
                custom = show;
                Motion.Reveal(dimensions, show);
            }
            frameInfo.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            var frame = document.Sequence.Canvas with { Width = show ? customWidth : 0,
                Height = show ? customHeight : heights[index], CustomResolution = show };
            if (!show)
            {
                var (width, height, _) = EffectiveFrame(frame, source);
                frameInfo.Text = $"{width} × {height}";
            }
            Apply(frame, document.Sequence.OutputFormat);
        };
        var frameRate = Parameter(fields, "CanvasFps", effectiveFps, 1, 240, value =>
        {
            Apply(document.Sequence.Canvas with { FrameRate = value }, document.Sequence.OutputFormat);
            return value;
        });
        viewport.Actions.Children.Add(InspectorButton("MatchSourceFps", "\uE777", () =>
        {
            Apply(document.Sequence.Canvas with { FrameRate = 0 }, document.Sequence.OutputFormat);
            frameRate.Set(source?.FrameRate ?? 30);
        }));
        InspectorHeading(fields, loc["Export_Output"]);
        var format = SettingsChoice(ExportFormats);
        format.SelectedIndex = (int)sequence.OutputFormat;
        AddParameter(fields, loc["Export_Format"], format, 124);
        format.SelectionChanged += (_, _) =>
        {
            if (format.SelectedIndex >= 0) Apply(document.Sequence.Canvas, (ExportContainer)format.SelectedIndex);
        };

        var time = InspectorSection(SettingsContent, L("TimelineLength"), "\uE823", key: "timeline-length");
        var length = Parameter(time.Fields, "TimelineSeconds", sequence.Duration.TotalSeconds, .1, TimeSpan.MaxValue.TotalSeconds - 1, value =>
        {
            document.SetTimelineLength(TimeSpan.FromSeconds(value));
            shownTimelineDuration = document.Duration;
            shownTimelineLength = document.Sequence.TimelineLength;
            RefreshEdit();
            return document.Duration.TotalSeconds;
        });
        time.Actions.Children.Add(InspectorButton("AutoTimelineLength", "\uE777", () =>
        {
            document.SetTimelineLength(null);
            shownTimelineDuration = document.Duration;
            shownTimelineLength = null;
            length.Set(document.Duration.TotalSeconds);
            RefreshEdit();
        }));

        var preview = InspectorSection(SettingsContent, L("PreviewResolution"), "\uE7F4", key: "project-preview");
        int[] divisors = [1, 2, 4, 8];
        var quality = SettingsChoice(divisors.Select(PreviewResolutionLabel).ToArray());
        quality.SelectedIndex = Math.Max(0, Array.IndexOf(divisors, previewDivisor));
        AddParameter(preview.Fields, L("PreviewResolution"), quality, 110);
        quality.SelectionChanged += async (_, _) =>
        {
            if (quality.SelectedIndex >= 0) await ChangePreviewResolutionAsync(divisors[quality.SelectedIndex]);
        };

        void Apply(EditCanvas frame, ExportContainer container)
        {
            if (document.Sequence.Canvas == frame && document.Sequence.OutputFormat == container) return;
            document.SetProjectSettings(frame, container);
            shownCanvas = frame;
            shownFormat = container;
            RefreshEdit(refreshInspector: false);
        }
    }

    private static readonly string[] ExportFormats = ["MP4 · H.264", "WebM · VP9"];
    private static DataTemplate? settingsChoiceItemTemplate;

    private static ComboBox SettingsChoice(params string[] items)
    {
        settingsChoiceItemTemplate ??= (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <TextBlock Text="{Binding}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" />
            </DataTemplate>
            """);
        var choice = new ComboBox { MinWidth = 0, MinHeight = 32, Padding = new Thickness(9, 3, 8, 3),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
            ItemTemplate = settingsChoiceItemTemplate };
        choice.ItemsSource = items;
        choice.SelectionChanged += (_, _) => ToolTipService.SetToolTip(choice, choice.SelectedItem?.ToString());
        if (items.Length > 0) choice.SelectedIndex = 0;
        return choice;
    }

    private static bool EvenDimension(double value) => value % 2 == 0;

    private static (int Width, int Height, double FrameRate) EffectiveFrame(EditCanvas canvas, SourceMedia? source) =>
        EditRenderer.FrameSize(source, canvas.Width, canvas.Height, canvas.FrameRate);

    private sealed class EditorExportDraft
    {
        public ExportContainer? Format { get; set; }
        public VideoEncoder? Encoder { get; set; }
        public bool CustomFrame { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
        public double? FrameRate { get; set; }
        public int? RateMode { get; set; }
        public double? Quality { get; set; }
        public double? VideoBitrate { get; set; }
        public double? TargetSize { get; set; }
        public double? AudioBitrate { get; set; }
        public bool BesideSource { get; set; }
    }

    private readonly EditorExportDraft exportDraft = new();

    private void BuildExportSettings(EditSequence sequence)
    {
        string? firstSource = sequence.Segments.FirstOrDefault()?.Source.Path;
        var (width, height, fps) = EffectiveFrame(sequence.Canvas, sequence.PrimarySource);
        var prefs = LayoutStorage.CurrentSettings.Share ?? new SharePreferences();
        var output = InspectorSection(SettingsContent, loc["Export_Output"], "\uE72D", key: "export-output").Fields;
        var format = SettingsChoice(ExportFormats);
        format.SelectedIndex = (int)(exportDraft.Format ?? sequence.OutputFormat);
        AddParameter(output, loc["Export_Format"], format, 124);
        var encoder = SettingsChoice();
        AddParameter(output, loc["Export_Encoder"], encoder, 124);
        VideoEncoder[] encoders = [];
        bool selectingEncoder = false;
        encoder.SelectionChanged += (_, _) =>
        {
            if (!selectingEncoder && encoder.SelectedIndex >= 0) exportDraft.Encoder = encoders[encoder.SelectedIndex];
        };
        format.SelectionChanged += (_, _) =>
        {
            if (format.SelectedIndex < 0) return;
            exportDraft.Format = (ExportContainer)format.SelectedIndex;
            _ = GetEncodersAsync(exportDraft.Format.Value);
        };
        _ = GetEncodersAsync((ExportContainer)format.SelectedIndex);

        var frame = SettingsChoice(L("MatchProjectFrame"), L("CustomFrame"));
        frame.SelectedIndex = exportDraft.CustomFrame ? 1 : 0;
        var exportFrameBlock = new StackPanel { Spacing = 0, Tag = output.Tag };
        AddParameter(exportFrameBlock, L("Canvas"), frame, 124);
        var projectFrame = Label($"{width} × {height} · {fps:0.###} {L("FpsUnit")}", 12);
        projectFrame.Foreground = Brush("TextFillColorSecondaryBrush");
        projectFrame.Margin = new Thickness(0, 6, 0, 0);
        projectFrame.Visibility = exportDraft.CustomFrame ? Visibility.Collapsed : Visibility.Visible;
        exportFrameBlock.Children.Add(projectFrame);
        var custom = new StackPanel { Spacing = 8, Padding = new Thickness(0, 8, 0, 0), Tag = output.Tag,
            Visibility = exportDraft.CustomFrame ? Visibility.Visible : Visibility.Collapsed,
            Opacity = exportDraft.CustomFrame ? 1 : 0 };
        ClipAnimatedBody(custom);
        exportFrameBlock.Children.Add(custom);
        output.Children.Add(exportFrameBlock);
        var customWidth = Parameter(custom, "CanvasWidth", exportDraft.Width ?? Math.Clamp(width / 2 * 2, 2, 7680),
            2, 7680, value => EvenDimension(value) ? exportDraft.Width = value : null);
        var customHeight = Parameter(custom, "CanvasHeight", exportDraft.Height ?? Math.Clamp(height / 2 * 2, 2, 4320),
            2, 4320, value => EvenDimension(value) ? exportDraft.Height = value : null);
        var customFps = Parameter(custom, "CanvasFps", exportDraft.FrameRate ?? fps, 1, 240, value => exportDraft.FrameRate = value);
        frame.SelectionChanged += (_, _) =>
        {
            if (frame.SelectedIndex < 0) return;
            exportDraft.CustomFrame = frame.SelectedIndex == 1;
            projectFrame.Visibility = exportDraft.CustomFrame ? Visibility.Collapsed : Visibility.Visible;
            Motion.Reveal(custom, exportDraft.CustomFrame);
        };

        var encoding = InspectorSection(SettingsContent, L("Encoding"), "\uE713", key: "export-encoding").Fields;
        var mode = SettingsChoice(loc["Share_Quality"], L("BitrateMode"), L("TargetSizeMode"));
        mode.SelectedIndex = exportDraft.RateMode ?? (destination.HasValue ? prefs.Quality switch
        {
            ShareQuality.Compressed => 2,
            ShareQuality.Custom => 1,
            _ => 0
        } : 0);
        AddParameter(encoding, loc["Export_RateControl"], mode, 124);
        var rateRows = Enumerable.Range(0, 3).Select(_ => new StackPanel { Spacing = 6, Tag = encoding.Tag }).ToArray();
        foreach (var row in rateRows) encoding.Children.Add(row);
        var quality = Parameter(rateRows[0], "ExportQuality", exportDraft.Quality ?? 23, 0, 51,
            value => exportDraft.Quality = Math.Round(value), increment: 1);
        var bitrate = Parameter(rateRows[1], "ExportVideoBitrate", exportDraft.VideoBitrate ?? Math.Clamp(prefs.CustomVideoKbps / 1000d, .03, 500),
            .03, 500, value => exportDraft.VideoBitrate = value);
        var size = Parameter(rateRows[2], "ExportSize", exportDraft.TargetSize ?? Math.Clamp(prefs.TargetSizeMb, .1, 100000),
            .1, 100000, value => exportDraft.TargetSize = value);
        var audio = Parameter(encoding, "ExportAudioBitrate", exportDraft.AudioBitrate ?? 160, 8, 512,
            value => exportDraft.AudioBitrate = Math.Round(value), increment: 1);
        Hint(rateRows[0], "QualityHint");
        Hint(rateRows[1], "BitrateHint");
        Hint(rateRows[2], "SizeHint");
        Hint(encoding, "AudioBitrateHint");
        mode.SelectionChanged += (_, _) => UpdateRate();
        UpdateRate();

        var besideSource = new CheckBox { Content = new TextBlock { Text = loc["Export_BesideSource"], TextWrapping = TextWrapping.Wrap },
            IsChecked = firstSource != null && exportDraft.BesideSource, IsEnabled = firstSource != null };
        besideSource.Click += (_, _) => exportDraft.BesideSource = besideSource.IsChecked == true;
        SettingsContent.Children.Add(besideSource);

        var progress = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(progress, L("ExportProgress"));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var save = new Button { Content = L("ExportClip"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var share = new Button { Content = loc["Share_Button"], HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = firstSource != null };
        var cancel = ActionButton(loc["Common_Cancel"], () => localExport?.Cancel());
        cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancel.Visibility = Visibility.Collapsed;
        SettingsExportActions.Children.Add(status);
        SettingsExportActions.Children.Add(progress);
        SettingsExportActions.Children.Add(save);
        SettingsExportActions.Children.Add(share);
        SettingsExportActions.Children.Add(cancel);
        SettingsExportActions.Visibility = Visibility.Visible;
        save.Click += async (_, _) => await RunAsync(shareToDestination: false);
        share.Click += async (_, _) => await RunAsync(shareToDestination: true);

        void UpdateRate()
        {
            exportDraft.RateMode = mode.SelectedIndex;
            for (int i = 0; i < rateRows.Length; i++)
                rateRows[i].Visibility = mode.SelectedIndex == i ? Visibility.Visible : Visibility.Collapsed;
        }

        void Hint(StackPanel panel, string key)
        {
            var hint = Label(L(key), 12);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Foreground = Brush("TextFillColorSecondaryBrush");
            panel.Children.Add(hint);
        }

        void ShowEncoders(VideoEncoder[] available, VideoEncoder selected)
        {
            selectingEncoder = true;
            encoders = available;
            encoder.ItemsSource = available.Select(value => value switch
            {
                VideoEncoder.Auto => loc["Export_Auto"], VideoEncoder.Software => loc["Export_Software"],
                VideoEncoder.Nvenc => "NVIDIA NVENC", VideoEncoder.Amf => "AMD AMF", _ => "Intel Quick Sync"
            }).ToArray();
            encoder.SelectedIndex = Math.Max(0, Array.IndexOf(available, selected));
            selectingEncoder = false;
        }

        async Task GetEncodersAsync(ExportContainer container)
        {
            int revision = ++encoderProbe;
            bool preferHw = LayoutStorage.CurrentSettings.EditorPreferHardwareEncoder;
            var preferred = exportDraft.Encoder ?? (preferHw ? VideoEncoder.Auto : VideoEncoder.Software);
            ShowEncoders([VideoEncoder.Auto, VideoEncoder.Software], preferred);
            try
            {
                var available = await Task.Run(() => renderer.GetEncodersAsync(container, lifetime.Token), lifetime.Token);
                if (closed || revision != encoderProbe) return;
                ShowEncoders([VideoEncoder.Auto, VideoEncoder.Software, .. available.Where(value => value != VideoEncoder.Software)],
                    exportDraft.Encoder ?? preferred);
            }
            catch (OperationCanceledException) when (closed) { }
            catch (Exception ex) { if (!closed && revision == encoderProbe) Log.Error("Checking editor export encoders", ex); }
        }

        async Task RunAsync(bool shareToDestination)
        {
            if (exportDialogOpen || projectDialogOpen || loading || encoder.SelectedIndex < 0 || format.SelectedIndex < 0) return;
            var rate = mode.SelectedIndex switch { 0 => quality, 1 => bitrate, _ => size };
            double outputWidth = 0, outputHeight = 0, outputFps = 0;
            if (!rate.TryCommit(out double value) || !audio.TryCommit(out double audioValue) ||
                (exportDraft.CustomFrame && (!customWidth.TryCommit(out outputWidth) ||
                    !customHeight.TryCommit(out outputHeight) || !customFps.TryCommit(out outputFps))))
            {
                SetStatus(loc["Export_NumberRequired"]);
                return;
            }
            var current = document.Sequence;
            if (current.Duration <= TimeSpan.Zero) return;
            string? sourcePath = current.Segments.FirstOrDefault()?.Source.Path;
            var options = new ExportOptions
            {
                Container = (ExportContainer)format.SelectedIndex, Encoder = encoders[encoder.SelectedIndex],
                Width = exportDraft.CustomFrame ? (int)outputWidth : current.Canvas.Width,
                Height = exportDraft.CustomFrame ? (int)outputHeight : current.Canvas.Height,
                FrameRate = exportDraft.CustomFrame ? outputFps : current.Canvas.FrameRate,
                Quality = mode.SelectedIndex == 0 ? (int)value : 23,
                VideoKbps = mode.SelectedIndex == 1 ? (int)Math.Round(value * 1000) : 0,
                TargetSizeMb = mode.SelectedIndex == 2 ? value : 0,
                AudioKbps = (int)audioValue
            };
            exportDialogOpen = true;
            save.IsEnabled = share.IsEnabled = SettingsContent.IsHitTestVisible = false;
            PausePlayback();
            SetStatus("");
            string? reservation = null;
            try
            {
                if (shareToDestination && sourcePath != null)
                {
                    var clip = sources.TryGetValue(sourcePath, out var sourceClip) ? sourceClip :
                        App.GetService<HomeViewModel>().ResolveOrCreateClip(new FileInfo(sourcePath));
                    await ShareUi.ShowAsync(clip, Root.XamlRoot, Root.ActualTheme, sequence: current,
                        export: options, initialDestination: destination);
                    return;
                }
                string extension = options.Container == ExportContainer.Mp4 ? ".mp4" : ".webm";
                string? path;
                if (exportDraft.BesideSource && sourcePath != null)
                    path = reservation = EditorExportUi.ReserveBesideSource(sourcePath, extension);
                else
                {
                    var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = sourcePath == null
                            ? Path.GetFileNameWithoutExtension(projectPath) ?? L("UntitledProject") : Path.GetFileNameWithoutExtension(sourcePath) + "-edited",
                        DefaultFileExtension = extension };
                    picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), [extension]);
                    path = (await picker.PickSaveFileAsync())?.Path;
                }
                if (path == null || closed) return;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                localExport = request;
                progress.Value = 0;
                progress.IsIndeterminate = true;
                progress.Visibility = cancel.Visibility = Visibility.Visible;
                save.Visibility = share.Visibility = Visibility.Collapsed;
                SetStatus(loc["Export_Rendering"]);
                var report = new Progress<double>(fraction =>
                {
                    if (!ReferenceEquals(localExport, request)) return;
                    progress.IsIndeterminate = false;
                    progress.Value = fraction;
                    SetStatus($"{loc["Export_Rendering"]} {fraction:P0}");
                });
                await Task.Run(() => renderer.RenderAsync(current, path, options, report, request.Token), request.Token);
                reservation = null;
                SetStatus($"{loc["Export_Saved"]}\n{path}");
            }
            catch (OperationCanceledException) { if (!closed) SetStatus(L("ExportCancelled")); }
            catch (Exception ex) { if (!closed) SetStatus(ex.Message); }
            finally
            {
                localExport = null;
                exportDialogOpen = false;
                progress.Visibility = cancel.Visibility = Visibility.Collapsed;
                save.Visibility = share.Visibility = Visibility.Visible;
                save.IsEnabled = SettingsContent.IsHitTestVisible = true;
                share.IsEnabled = firstSource != null;
                if (reservation != null)
                {
                    try { if (new FileInfo(reservation) is { Exists: true, Length: 0 }) File.Delete(reservation); }
                    catch (IOException ex) { Log.Error("Removing an empty export reservation", ex); }
                    catch (UnauthorizedAccessException ex) { Log.Error("Removing an empty export reservation", ex); }
                }
                if (!closed) { UpdateTransport(); RefreshSettings(); }
            }
        }

        void SetStatus(string message)
        {
            status.Text = message;
            status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(status, message);
        }
    }
}
