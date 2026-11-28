using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private bool panelClosing;
    private Storyboard? panelAnimation;
    private Guid? selectedElement;
    private bool projectPanelOpen, closeApproved, projectDialogOpen;
    private static readonly string[] AudioExtensions = [".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma", ".aiff"];
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    private void LocalizeProjectPanel()
    {
        Describe(PanelToggle, ShortcutTip("ProjectPanel", "Ctrl+B"));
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

    private void BuildProjectTabs()
    {
        ProjectTabs.Children.Clear();
        string[] labels = ["Properties", "Effects", "LibraryTab"];
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            bool selected = index == activeProjectTab;
            var caption = new TextBlock { Text = L(labels[i]), FontSize = 13,
                FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = Brush(selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") };
            var underline = new Border { Height = 2, Width = 16, CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Center, Background = Brush("AccentFillColorDefaultBrush"),
                Opacity = selected ? 1 : 0 };
            var tab = new Button { Padding = new Thickness(6, 5, 6, 3), MinHeight = 0, MinWidth = 0,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = new StackPanel { Children = { caption, underline }, Spacing = 3 } };
            Describe(tab, caption.Text);
            tab.Click += (_, _) => SelectProjectTab(index);
            ProjectTabs.Children.Add(tab);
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
        double width = ProjectPanelWidth;
        double fromSidebar = ProjectSidebar.Visibility == Visibility.Visible ? ProjectSlide.X : -width;
        double fromWidth = ProjectSpacer.Width;
        panelAnimation?.Stop();
        panelAnimation = null;
        projectPanelOpen = show;
        if (show) RefreshProjectPanel();
        if (Motion.IsReduced || previewFullscreen)
        {
            panelClosing = false;
            ProjectSlide.X = 0;
            ApplyLayout();
            return;
        }
        var animation = new Storyboard();
        panelAnimation = animation;
        panelClosing = !show;
        ProjectSpacer.Width = fromWidth;
        ProjectSlide.X = fromSidebar;
        ApplyLayout();
        var duration = show ? Motion.Medium : Motion.Short;
        animation.Children.Add(Motion.Spline(ProjectSlide, "X", show ? 0 : -width, duration, from: fromSidebar));
        animation.Children.Add(Motion.Spline(ProjectSpacer, "Width", show ? width : 0, duration, from: fromWidth, dependent: true));
        animation.Completed += (_, _) =>
        {
            if (!ReferenceEquals(panelAnimation, animation)) return;
            panelAnimation = null;
            panelClosing = false;
            animation.Stop();
            ProjectSlide.X = 0;
            ApplyLayout();
        };
        Motion.BeginExact(animation);
    }

    private void SelectProjectTab(int index)
    {
        if (index == activeProjectTab) return;
        activeProjectTab = index;
        BuildProjectTabs();
        ProjectScroll.ChangeView(null, 0, null, true);
        RefreshProjectPanel();
    }

    private void RefreshProjectPanel()
    {
        if (!projectPanelOpen || ProjectContent == null) return;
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
        if (document.Sequence.Segments.IsEmpty)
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
        AddElements("OverlayTrack", ElementKind.Text, ElementKind.Image);

        void AddElements(string group, params ElementKind[] kinds)
        {
            var entries = document.Sequence.Elements.Where(item => kinds.Contains(item.Kind)).OrderBy(item => item.Start).ToArray();
            if (entries.Length == 0) return;
            PanelHeading(group);
            foreach (var item in entries)
                ProjectContent.Children.Add(LibraryRow(item.Kind switch
                {
                    ElementKind.Audio => "\uE189", ElementKind.Image => "\uEB9F", _ => "\uE8D2"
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

    private string ElementLabel(ElementKind kind) => kind == ElementKind.Text ? "Text" : kind == ElementKind.Image ? "Image" : "Audio";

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
            bool hasVideo = !document.Sequence.Segments.IsEmpty;
            var choices = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            for (int i = 0; i < 2; i++)
            {
                choices.ColumnDefinitions.Add(new ColumnDefinition());
                choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var content = new StackPanel { Spacing = 10, Children = { choices } };
            if (!hasVideo) content.Children.Add(new TextBlock { Text = L("AddVideoFirst"), TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("TextFillColorSecondaryBrush") });
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = L("AddMedia"), Content = content, CloseButtonText = loc["Common_Cancel"] };
            Func<Task>? chosen = null;
            void AddChoice(int index, string key, string glyph, bool enabled, Func<Task> action)
            {
                var button = new Button { Content = new StackPanel
                    {
                        Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { new FontIcon { Glyph = glyph, FontSize = 20 },
                            new TextBlock { Text = L(key), TextAlignment = TextAlignment.Center } }
                    }, IsEnabled = enabled, Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, L(key));
                Grid.SetRow(button, index / 2);
                Grid.SetColumn(button, index % 2);
                button.Click += (_, _) => { chosen = action; dialog.Hide(); };
                choices.Children.Add(button);
            }
            AddChoice(0, "VideoTrack", "\uE714", true,
                async () => await AppendFiles(await ProjectPicker(PathUtil.VideoExtensions).PickMultipleFilesAsync()));
            AddChoice(1, "Audio", "\uE189", hasVideo, () => AddElementFilesAsync(ElementKind.Audio));
            AddChoice(2, "Image", "\uEB9F", hasVideo, () => AddElementFilesAsync(ElementKind.Image));
            AddChoice(3, "Text", "\uE8D2", hasVideo, () =>
            {
                AddElement(ElementKind.Text, L("DefaultText"), TimeSpan.FromSeconds(4));
                return Task.CompletedTask;
            });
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
            var files = await ProjectPicker(kind == ElementKind.Audio ? AudioExtensions : ImageExtensions).PickMultipleFilesAsync();
            foreach (var file in files)
            {
                if (closed) return;
                var duration = kind == ElementKind.Audio ? await renderer.ProbeAudioDurationAsync(file.Path, lifetime.Token)
                    : TimeSpan.FromSeconds(4);
                if (!closed) AddElement(kind, file.Path, duration);
            }
        }
        catch (Exception ex) { if (!closed) Status.Text = ex.Message; }
    }

    private void AddElement(ElementKind kind, string value, TimeSpan duration)
    {
        if (document.Sequence.Duration <= TimeSpan.Zero) return;
        var start = document.Position >= document.Sequence.Duration ? TimeSpan.Zero : document.Position;
        var length = duration > document.Sequence.Duration - start ? document.Sequence.Duration - start : duration;
        var item = new EditElement(Guid.NewGuid(), kind, value, start, length, Size: kind == ElementKind.Text ? .065 : .25)
        {
            AudioSourceDuration = kind == ElementKind.Audio ? duration : null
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
        (!document.Sequence.Segments.IsEmpty || cleanSequence != null);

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
            if (!sequence.Segments.IsEmpty) EditRenderer.ValidateProject(sequence);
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
        Still.Source = null;
        desiredPreview = null;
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
