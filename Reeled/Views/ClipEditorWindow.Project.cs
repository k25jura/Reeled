using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Reeled.ViewModels;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private sealed record ProjectFile(int Version, EditSequence Sequence);
    private EditSequence? cleanSequence;
    private string? projectPath;
    private int activeProjectTab = 2;
    private Guid? selectedElement;
    private bool projectPanelOpen, closeApproved, projectDialogOpen;
    private (EditSequence Sequence, int Tab, int Selection, int? Audio, Guid? Element, bool Linked)? shownProjectPanel;
    private static readonly string[] AudioExtensions = [".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma", ".aiff"];
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    private void LocalizeProjectPanel()
    {
        Describe(PanelToggle, ShortcutTip("ProjectPanel", "Ctrl+B"));
        shownProjectPanel = null;
        shownSettingsPage = -1;
        BuildProjectTabs();
        BuildSettingsTabs();
        UpdateProjectTitle();
    }

    private void UpdateProjectTitle()
    {
        var name = projectPath == null ? L("UntitledProject") : Path.GetFileNameWithoutExtension(projectPath);
        Title = $"Reeled · {name}";
        Heading.Text = $"{L("Title")} · {name}";
    }

    private void BuildProjectTabs() => BuildEditorTabs(ProjectTabs, [L("Properties"), L("Effects"), L("LibraryTab")],
        activeProjectTab, SelectProjectTab);

    private void BuildEditorTabs(Grid tabs, string[] labels, int selected, Action<int> select)
    {
        tabs.Children.Clear();
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var caption = new TextBlock { Text = labels[i], FontSize = 13, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
            var underline = new Border { Height = 2, Width = 16, CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Center, Background = Brush("AccentFillColorDefaultBrush") };
            var tab = new Button { Padding = new Thickness(4, 4, 4, 3), MinHeight = 38, MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = new StackPanel { Spacing = 4, Children = { caption, underline } } };
            Describe(tab, labels[i]);
            tab.Click += (_, _) => select(index);
            Grid.SetColumn(tab, index);
            tabs.Children.Add(tab);
        }
        UpdateEditorTabs(tabs, selected);
    }

    private void UpdateEditorTabs(Grid tabs, int selected)
    {
        for (int i = 0; i < tabs.Children.Count; i++)
        {
            var content = (StackPanel)((Button)tabs.Children[i]).Content;
            var caption = (TextBlock)content.Children[0];
            var underline = (Border)content.Children[1];
            bool active = i == selected;
            caption.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            caption.Foreground = Brush(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
            underline.Opacity = active ? 1 : 0;
        }
    }

    private void ToggleProjectPanel(object sender, RoutedEventArgs e) => ShowProjectPanel(!projectPanelOpen);

    private double ProjectPanelWidth => Math.Clamp(Root.ActualWidth * .27, 205, 330);

    private void ProjectSidebarResized(object sender, SizeChangedEventArgs e) =>
        ProjectSidebarClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);

    private void ShowProjectPanel(bool show)
    {
        if (show && settingsOpen && Root.ActualWidth < 900) ShowSettingsPanel(false, settingsPage);
        if (projectPanelOpen == show) return;
        projectPanelOpen = show;
        AnimateSidebar(project: true, show);
        if (show) RefreshProjectPanel();
    }

    private void SelectProjectTab(int index)
    {
        if (index == activeProjectTab) return;
        activeProjectTab = index;
        UpdateEditorTabs(ProjectTabs, index);
        ProjectScroll.ChangeView(null, 0, null, true);
        RefreshProjectPanel();
    }

    private void RefreshProjectPanel()
    {
        if (!projectPanelOpen || ProjectContent == null) return;
        var state = (document.Sequence, activeProjectTab, document.Selection, selectedAudio, selectedElement, linkedSelection);
        if (shownProjectPanel == state) return;
        shownProjectPanel = state;
        ProjectContent.Children.Clear();
        switch (activeProjectTab)
        {
            case 1: BuildEffectsPanel(); break;
            case 2: BuildLibraryPanel(); break;
            default: BuildPropertiesPanel(); break;
        }
    }

    private void PanelHeading(string key) => ProjectContent.Children.Add(new TextBlock
        { Text = L(key), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

    private void PanelAction(string key, Action action) => ProjectContent.Children.Add(ActionButton(L(key), action));

    private EditElement? SelectedElement() => document.Sequence.Elements.FirstOrDefault(item => item.Id == selectedElement);

    private void BuildLibraryPanel()
    {
        if (document.Sequence.Segments.IsEmpty && document.Sequence.Elements.IsEmpty)
        {
            ProjectContent.Children.Add(new TextBlock { Text = L("LibraryEmpty"), TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("TextFillColorSecondaryBrush") });
            return;
        }

        PanelHeading("VideoTrack");
        for (int i = 0; i < document.Sequence.Segments.Length; i++)
        {
            int index = i;
            var segment = document.Sequence.Segments[index];
            ProjectContent.Children.Add(LibraryRow("\uE714", Path.GetFileName(segment.Source.Path),
                TimeLabel(document.StartOf(index)), selectedElement == null && index == document.Selection, () =>
                {
                    selectedElement = null;
                    selectedAudio = null;
                    document.Select(index);
                    transformSegment = index;
                    SeekTo(document.StartOf(index));
                    SelectProjectTab(0);
                    RefreshView();
                    PrepareLiveSelection();
                }));
        }
        AddElements("AddedAudioTrack", ElementKind.Audio);
        AddElements("OverlayTrack", ElementKind.Text, ElementKind.Image, ElementKind.Video);

        void AddElements(string group, params ElementKind[] kinds)
        {
            var entries = document.Sequence.Elements.Where(item => kinds.Contains(item.Kind)).OrderBy(item => item.Start).ToArray();
            if (entries.Length == 0) return;
            PanelHeading(group);
            foreach (var item in entries)
                ProjectContent.Children.Add(LibraryRow(item.Kind switch
                {
                    ElementKind.Audio => "\uE189", ElementKind.Image => "\uEB9F", ElementKind.Video => "\uE8B2", _ => "\uE8D2"
                }, ElementTitle(item), TimeLabel(item.Start), selectedElement == item.Id, () => SelectElement(item)));
        }
    }

    private Button LibraryRow(string glyph, string title, string time, bool selected, Action action)
    {
        var row = new Grid { ColumnSpacing = 7 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = glyph, FontSize = 13,
            Foreground = Brush(selected ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") };
        var name = Label(title, 13);
        var stamp = Label(time, 11);
        stamp.Foreground = Brush("TextFillColorSecondaryBrush");
        Grid.SetColumn(name, 1);
        Grid.SetColumn(stamp, 2);
        row.Children.Add(icon);
        row.Children.Add(name);
        row.Children.Add(stamp);
        var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(6, 5, 6, 5),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        Describe(button, title + " · " + time);
        button.Click += (_, _) => action();
        return button;
    }

    private string ElementLabel(ElementKind kind) => kind switch
    {
        ElementKind.Text => "Text", ElementKind.Image => "Image", ElementKind.Video => "VideoOverlay", _ => "Audio"
    };

    private string ElementTitle(EditElement item) => item.Kind == ElementKind.Text
        ? item.Value.Split('\n')[0].Trim() : Path.GetFileName(item.Value);

    private FileOpenPicker ProjectPicker(IEnumerable<string> extensions)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private async Task ShowAddMediaAsync()
    {
        if (loading || projectDialogOpen || Root.XamlRoot == null) return;
        projectDialogOpen = true;
        try
        {
            var choices = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
            for (int i = 0; i < 2; i++)
            {
                choices.ColumnDefinitions.Add(new ColumnDefinition());
                choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var content = new StackPanel { Spacing = 10, Children = { choices } };
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = L("AddMedia"), Content = content, CloseButtonText = loc["Common_Cancel"] };
            Func<Task>? chosen = null;
            void AddChoice(int index, string key, string glyph, bool enabled, Func<Task> action)
            {
                var button = new Button { Content = new StackPanel
                    {
                        Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { new FontIcon { Glyph = glyph, FontSize = 20 },
                            new TextBlock { Text = L(key), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap } }
                    }, IsEnabled = enabled, MinHeight = 74, Padding = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, L(key));
                Grid.SetRow(button, index / 2);
                Grid.SetColumn(button, index % 2);
                if (index == 4) Grid.SetColumnSpan(button, 2);
                button.Click += (_, _) => { chosen = action; dialog.Hide(); };
                choices.Children.Add(button);
            }
            AddChoice(0, "VideoTrack", "\uE714", true,
                async () => await AppendFiles(await ProjectPicker(PathUtil.VideoExtensions).PickMultipleFilesAsync()));
            AddChoice(1, "Audio", "\uE189", true, () => AddElementFilesAsync(ElementKind.Audio));
            AddChoice(2, "Image", "\uEB9F", true, () => AddElementFilesAsync(ElementKind.Image));
            AddChoice(3, "Text", "\uE8D2", true, () =>
            {
                AddElement(ElementKind.Text, L("DefaultText"), TimeSpan.FromSeconds(4));
                return Task.CompletedTask;
            });
            AddChoice(4, "VideoOverlay", "\uE8B2", true, () => AddElementFilesAsync(ElementKind.Video));
            await dialog.ShowSafeAsync();
            if (chosen != null && !closed) await chosen();
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
        finally { projectDialogOpen = false; }
    }

    private async Task AddElementFilesAsync(ElementKind kind)
    {
        try
        {
            var extensions = kind switch
            {
                ElementKind.Audio => AudioExtensions,
                ElementKind.Video => [.. PathUtil.VideoExtensions, ".gif"],
                _ => ImageExtensions
            };
            var files = await ProjectPicker(extensions).PickMultipleFilesAsync();
            foreach (var file in files)
            {
                if (closed) return;
                var media = kind == ElementKind.Video ? await renderer.ProbeAsync(file.Path, lifetime.Token) : null;
                var duration = kind == ElementKind.Audio ? await renderer.ProbeAudioDurationAsync(file.Path, lifetime.Token)
                    : media?.Duration ?? TimeSpan.FromSeconds(4);
                if (!closed) AddElement(kind, file.Path, duration, media);
            }
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
    }

    private void AddElement(ElementKind kind, string value, TimeSpan duration, SourceMedia? media = null)
    {
        var start = document.Sequence.TimelineLength is { } fixedLength && document.Position >= fixedLength ? TimeSpan.Zero : document.Position;
        var item = new EditElement(Guid.NewGuid(), kind, value, start, duration, Size: kind == ElementKind.Text ? .065 : .25)
        {
            AudioSourceDuration = kind == ElementKind.Audio ? duration : null,
            VisualMedia = media
        };
        document.PutElement(item);
        SelectElement(item);
        RefreshEdit();
    }

    private readonly Dictionary<string, Task<TimeSpan?>> audioDurations = new(StringComparer.OrdinalIgnoreCase);

    private Task<TimeSpan?> AudioDurationAsync(EditElement item)
    {
        if (item.AudioSourceDuration.HasValue) return Task.FromResult(item.AudioSourceDuration);
        if (!audioDurations.TryGetValue(item.Value, out var duration))
            audioDurations[item.Value] = duration = ProbeAsync(item.Value, lifetime.Token);
        return duration;

        async Task<TimeSpan?> ProbeAsync(string path, CancellationToken token)
        {
            try { return await Task.Run(() => renderer.ProbeAudioDurationAsync(path, token), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            catch (Exception ex) { Log.Error("Editor audio duration", ex); return null; }
        }
    }

    private void SelectElement(EditElement item, bool showPanel = true, bool scrollTrack = true, bool seekToElement = true)
    {
        if (selectedElement != item.Id) ClearLivePreview(preservePicture: true);
        selectedElement = item.Id;
        selectedAudio = null;
        transformSegment = null;
        document.Select(-1);
        if (seekToElement && (document.Position < item.Start || document.Position >= item.End)) SeekTo(item.Start);
        if (item.Kind == ElementKind.Audio) _ = AudioDurationAsync(item);
        if (showPanel) ShowProjectPanel(true);
        if (projectPanelOpen) SelectProjectTab(0);
        RefreshTimelineSelection();
        PrepareLiveSelection();
        if (scrollTrack) ScrollElementIntoView(item);
    }

    private Guid? pendingElementScroll;

    private void ScrollElementIntoView(EditElement item)
    {
        pendingElementScroll = item.Id;
        ScheduleTimelineDraw();
    }

    private void ApplyElementScroll()
    {
        if (pendingElementScroll == null || closed || previewFullscreen || timelineDrawTimer.IsEnabled) return;
        var item = SelectedElement();
        if (item?.Id != pendingElementScroll || !elementLanes.ContainsKey(item.Id)) { pendingElementScroll = null; return; }
        double viewport = TimelineScroll.ViewportHeight;
        double maximum = Math.Max(0, TimelineContentHeight - viewport);
        if (TimelineScroll.ScrollableHeight + 1 < maximum) return;
        pendingElementScroll = null;
        double top = ElementLaneTop(item);
        double offset = TimelineScroll.VerticalOffset;
        if (top < offset || top + AudioHeight > offset + viewport)
        {
            double target = top < offset ? top : top + AudioHeight - viewport;
            TimelineScroll.ChangeView(null, Math.Clamp(target, 0, TimelineScroll.ScrollableHeight), null, true);
        }
    }

    private bool HasUnsavedProject => !ReferenceEquals(document.Sequence, cleanSequence) &&
        (document.Duration > TimeSpan.Zero || cleanSequence != null);

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!HasUnsavedProject) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = L("LeaveProject"), Content = L("UnsavedProject"),
            PrimaryButtonText = L("SaveProject"), SecondaryButtonText = L("DiscardProject"),
            CloseButtonText = loc["Common_Cancel"], DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowSafeAsync() switch
        {
            ContentDialogResult.Primary => await SaveProjectAsync(),
            ContentDialogResult.Secondary => true,
            _ => false
        };
    }

    private void OnEditorClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (closeApproved || (!HasUnsavedProject && !exportDialogOpen && !projectDialogOpen && !loading)) return;
        e.Cancel = true;
        if (exportDialogOpen || projectDialogOpen || loading)
        {
            DispatcherQueue.TryEnqueue(ActivateForClose);
            return;
        }
        projectDialogOpen = true;
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                ActivateForClose();
                if (!await ConfirmDiscardAsync()) return;
                closeApproved = true;
                Close();
            }
            finally { projectDialogOpen = false; }
        })) projectDialogOpen = false;
    }

    private void ActivateForClose()
    {
        if (closed) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show(true);
        Activate();
    }

    private async void SaveProjectClick(object sender, RoutedEventArgs e) => await SaveFromToolbarAsync(false);

    private async void SaveProjectAsClick(object sender, RoutedEventArgs e) => await SaveFromToolbarAsync(true);

    private async Task SaveFromToolbarAsync(bool choosePath)
    {
        if (projectDialogOpen || exportDialogOpen || loading) return;
        if (FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox { Tag: Action commit }) commit();
        projectDialogOpen = true;
        try { await SaveProjectAsync(choosePath); }
        finally { projectDialogOpen = false; }
    }

    private async Task<bool> SaveProjectAsync(bool choosePath = false)
    {
        try
        {
            string? path = projectPath;
            if (path == null || choosePath)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
                {
                    SuggestedFileName = path == null ? L("UntitledProject") : Path.GetFileNameWithoutExtension(path),
                    DefaultFileExtension = EditorLauncher.ProjectExtension
                };
                picker.FileTypeChoices.Add(L("ProjectFile"), [EditorLauncher.ProjectExtension]);
                var file = await picker.PickSaveFileAsync();
                if (file == null || closed) return false;
                path = file.Path;
            }
            var sequence = document.Sequence;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new ProjectFile(1, sequence)), lifetime.Token);
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            projectPath = path;
            cleanSequence = sequence;
            UpdateProjectTitle();
            Status.Text = L("ProjectSaved");
            SettingsMessage.Text = L("ProjectSaved");
            await EditorLauncher.RememberProjectAsync(path);
            return true;
        }
        catch (Exception ex) { if (!closed) SettingsMessage.Text = Status.Text = ex.Message; return false; }
    }

    private async Task ReadProjectAsync(string path)
    {
        projectDialogOpen = true;
        try
        {
            var project = JsonSerializer.Deserialize<ProjectFile>(await File.ReadAllTextAsync(path, lifetime.Token));
            if (project is not { Version: 1, Sequence: { } sequence } || !Enum.IsDefined(sequence.OutputFormat))
                throw new InvalidDataException(L("InvalidProject"));
            if (sequence.Duration > TimeSpan.Zero) EditRenderer.ValidateProject(sequence);
            var frame = sequence.Canvas;
            if (!frame.CustomResolution && frame.Width * 9 == frame.Height * 16 && PresetHeights.Contains(frame.Height))
                sequence = sequence with { Canvas = frame with { Width = 0 } };
            sequence = sequence with { Segments = [.. sequence.Segments.Select(MigrateClipEffects)] };
            var library = App.GetService<HomeViewModel>();
            foreach (var part in sequence.Segments)
                sources[part.Source.Path] = library.ResolveOrCreateClip(new FileInfo(part.Source.Path));
            LoadProject(sequence, path);
            await EditorLauncher.RememberProjectAsync(path);
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
        finally { projectDialogOpen = false; }
    }

    private static EditSegment MigrateClipEffects(EditSegment segment)
    {
        var fx = segment.Effects;
        if (fx.Brightness == 0 && fx.Contrast == 1 && fx.Saturation == 1) return segment;
        return segment with { Effects = fx with { Brightness = 0, Contrast = 1, Saturation = 1 },
            VideoEffects = segment.VideoEffects.Insert(0, new ClipEffect(ClipEffectKind.Color, fx.Brightness, fx.Contrast, fx.Saturation)) };
    }

    private void LoadProject(EditSequence sequence, string? path)
    {
        ClearProxy();
        CancelStill();
        ClearLivePreview();
        numericHistory.Clear();
        Still.Source = null;
        selectedElement = null;
        selectedAudio = null;
        playWhenReady = false;
        transformSegment = null;
        projectPath = path;
        cleanSequence = sequence;
        document.Load(sequence);
        hasTimelineScale = false;
        UpdateProjectTitle();
        RefreshEdit();
    }
}
