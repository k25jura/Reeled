using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Services;
using Reeled.Services.Editing;
using Reeled.ViewModels;
using Windows.System;

namespace Reeled.Views;

/// <summary>The clip editor's projects, as a section of the library.</summary>
public sealed partial class ProjectsView : UserControl
{
    private const double CardTarget = 280, CardMargin = 12, CardText = 64;
    private readonly ILocalizationService loc = App.GetService<ILocalizationService>();
    private int refreshVersion;
    private bool active, loaded;

    public ObservableCollection<ProjectCard> Cards { get; } = new();

    /// <summary>The number of projects changed.</summary>
    internal event Action<int>? CountChanged;

    /// <summary>Lets the page style a menu the way the library's other menus are.</summary>
    internal event Action<MenuFlyout>? MenuCreated;

    public ProjectsView()
    {
        InitializeComponent();
        EditorProjects.Changed += () => DispatcherQueue.TryEnqueue(Refresh);
        loc.LanguageChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { Localize(); Refresh(); });
        Loaded += OnFirstLoaded;
        Localize();
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        if (App.Window is not { } window) return;
        window.Activated += (_, args) =>
        {
            // Files may have been moved or deleted while another window was in front
            if (args.WindowActivationState != WindowActivationState.Deactivated) Refresh();
        };
    }

    /// <summary>The page reads the disk only while it is on screen.</summary>
    internal bool IsActive
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            if (value) Refresh();
        }
    }

    private void Localize()
    {
        EmptyTitle.Text = loc["Projects_EmptyTitle"];
        EmptySubtitle.Text = loc["Projects_EmptySubtitle"];
        AutomationProperties.SetName(ProjectsGrid, loc["Nav_ClipEditor"]);
    }

    // ---------------------------------------------------------------------------------------------
    // Loading
    // ---------------------------------------------------------------------------------------------

    internal async void Refresh()
    {
        if (!active) return;
        int version = ++refreshVersion;
        try
        {
            var drafts = (await EditorDrafts.ListAsync()).Except(EditorLauncher.OpenDrafts, StringComparer.OrdinalIgnoreCase);
            var reads = drafts.Select(path => EditorProjects.ReadAsync(path, isDraft: true))
                .Concat(EditorProjects.Paths.Select(path => EditorProjects.ReadAsync(path))).ToArray();
            var all = Task.WhenAll(reads);
            // Don't let one project on a sleeping drive hold back the others
            if (!loaded && await Task.WhenAny(all, Task.Delay(1200)) != all && version == refreshVersion)
                Show([.. reads.Where(read => read.IsCompletedSuccessfully).Select(read => read.Result)]);
            // A draft can be saved or discarded between listing and reading it
            var summaries = (await all).Where(item => item.Exists || !item.IsDraft).ToArray();
            if (version == refreshVersion) Show(summaries);
        }
        catch (Exception ex) { Log.Error("ProjectsView.Refresh", ex); }
    }

    /// <summary>Drafts, then projects, newest first; cards that stay are updated in place, so the focus and scroll position survive.</summary>
    private void Show(ProjectSummary[] summaries)
    {
        var ordered = summaries.OrderByDescending(item => item.IsDraft).ThenByDescending(item => item.ModifiedUtc).ToArray();
        for (int i = 0; i < ordered.Length; i++)
        {
            int at = i;
            while (at < Cards.Count && !PathUtil.PathEquals(Cards[at].Path, ordered[i].Path)) at++;
            if (at == Cards.Count) Cards.Insert(i, new ProjectCard { Path = ordered[i].Path, IsDraft = ordered[i].IsDraft });
            else if (at != i) Cards.Move(at, i);
            Update(Cards[i], ordered[i]);
        }
        while (Cards.Count > ordered.Length) Cards.RemoveAt(Cards.Count - 1);

        loaded = true;
        EmptyState.Visibility = Cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountChanged?.Invoke(Cards.Count);
    }

    private void Update(ProjectCard card, ProjectSummary summary)
    {
        card.Name = summary is { IsDraft: true, DraftOf: null } ? loc["Editor_UntitledProject"]
            : Path.GetFileNameWithoutExtension(summary.DraftOf ?? summary.Path);
        card.IsMissing = !summary.Exists;
        card.Detail = !summary.Exists || !summary.Readable ? string.Empty
            : $"{FormatLength(summary.Length)} · {GameClip.FormatDate(summary.ModifiedUtc)}";
        if (summary.IsDraft) card.Detail = card.Detail.Length > 0 ? $"{loc["Projects_Draft"]} · {card.Detail}" : loc["Projects_Draft"];
        card.Warning = !summary.Exists ? loc["Projects_FileMissing"]
            : !summary.Readable ? loc["Editor_InvalidProject"]
            : summary.MissingMedia > 0 ? string.Format(loc["Projects_MediaMissing"], summary.MissingMedia)
            : string.Empty;
        card.LocateLabel = loc["Projects_Locate"];
        card.RemoveLabel = loc["Projects_RemoveFromList"];
        if (!string.Equals(card.ThumbnailSource, summary.ThumbnailSource, StringComparison.OrdinalIgnoreCase))
        {
            card.ThumbnailSource = summary.ThumbnailSource;
            card.Thumbnail = null;
        }
        if (ProjectsGrid.ContainerFromItem(card) is GridViewItem container) Describe(container, card);
    }

    private static string FormatLength(TimeSpan length) =>
        length.TotalHours >= 1 ? $"{(int)length.TotalHours}:{length:mm\\:ss}" : $"{length:m\\:ss}";

    private void OnProjectContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ProjectCard card) return;
        Describe(args.ItemContainer, card);
    }

    private void Describe(SelectorItem container, ProjectCard card)
    {
        AutomationProperties.SetName(container, card.ToString());
        Tip.Set(container, card.IsDraft ? loc["Projects_DraftTip"] : card.Path);
        if (card.Thumbnail == null && card.ThumbnailSource is { } source) _ = LoadThumbnailAsync(card, source);
    }

    private static async Task LoadThumbnailAsync(ProjectCard card, string source)
    {
        try
        {
            var bitmap = await App.GetService<IThumbnailService>().GetThumbnailAsync(source, highPriority: true);
            if (card.ThumbnailSource == source) card.Thumbnail = bitmap;
        }
        catch (Exception ex) { Log.Error("ProjectsView.Thumbnail", ex); }
    }

    private void OnProjectsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ProjectsGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        double width = e.NewSize.Width - ProjectsGrid.Padding.Left - ProjectsGrid.Padding.Right;
        if (width <= CardMargin) return;
        // One less than fits: rounding to whole pixels could otherwise push the last column to the next row
        double card = Math.Floor(width / Math.Max(1, Math.Floor(width / CardTarget))) - 1;
        panel.ItemWidth = card;
        panel.ItemHeight = Math.Round((card - CardMargin) * 9 / 16) + CardText + CardMargin;
    }

    // ---------------------------------------------------------------------------------------------
    // Actions
    // ---------------------------------------------------------------------------------------------

    private void OnProjectClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ProjectCard card) OpenOrLocate(card);
    }

    private void OpenOrLocate(ProjectCard card)
    {
        if (card.IsMissing) _ = LocateAsync(card);
        else Open(card);
    }

    private static void Open(ProjectCard card)
    {
        if (card.IsDraft) EditorLauncher.Open(draftPath: card.Path);
        else EditorLauncher.Open(projectPath: card.Path);
    }

    private static ProjectCard? CardOf(object? source)
    {
        for (var node = source as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is GridViewItem item) return item.Content as ProjectCard;
        }
        return null;
    }

    private void OnLocateClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) _ = LocateAsync(card);
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card) _ = EditorProjects.ForgetAsync(card.Path);
    }

    private void OnProjectKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Delete || e.OriginalSource is not GridViewItem || CardOf(e.OriginalSource) is not { } card) return;
        e.Handled = true;
        // Nothing left on the disk to delete: the key takes it off the list
        if (card.IsDraft) _ = DiscardAsync(card);
        else if (card.IsMissing) _ = EditorProjects.ForgetAsync(card.Path);
        else if (!EditorLauncher.IsProjectOpen(card.Path)) _ = DeleteAsync(card);
    }

    private void OnProjectContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (CardOf(e.OriginalSource) is not { } card || ProjectsGrid.ContainerFromItem(card) is not GridViewItem container) return;
        e.Handled = true;
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action action, bool enabled = true, string? shortcut = null)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            if (shortcut != null) item.KeyboardAcceleratorTextOverride = shortcut;
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (card.IsDraft)
        {
            Add(loc["Projects_Open"], "\uE8E5", () => Open(card));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(loc["Projects_DiscardDraft"], "\uE74D", () => _ = DiscardAsync(card), shortcut: "Del");
            ShowMenu();
            return;
        }
        if (card.IsMissing) Add(loc["Projects_Locate"], "\uE721", () => _ = LocateAsync(card));
        else
        {
            Add(loc["Projects_Open"], "\uE8E5", () => Open(card));
            Add(loc["Tooltip_OpenInExplorer"], "\uE838", () => ShowInFolder(card.Path));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(loc["Projects_RemoveFromList"], "\uE8BB", () => _ = EditorProjects.ForgetAsync(card.Path),
            shortcut: card.IsMissing ? "Del" : null);
        // Deleting a project that is being edited would only bring it back on the next save
        if (!card.IsMissing)
            Add(loc["ContextMenu_DeleteRecycle"], "\uE74D", () => _ = DeleteAsync(card), !EditorLauncher.IsProjectOpen(card.Path), "Del");
        ShowMenu();

        void ShowMenu()
        {
            MenuCreated?.Invoke(menu);
            if (e.TryGetPosition(container, out var point)) menu.ShowAt(container, point);
            else menu.ShowAt(container, new Windows.Foundation.Point(container.ActualWidth / 2, container.ActualHeight / 2));
        }
    }

    private static void ShowInFolder(string path) => Task.Run(() =>
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Log.Error("ProjectsView.ShowInFolder", ex); }
    });

    private async Task LocateAsync(ProjectCard card)
    {
        try
        {
            if (await EditorLauncher.PickProjectAsync() is { } path) await EditorProjects.RelocateAsync(card.Path, path);
        }
        catch (Exception ex) { await ShowErrorAsync(loc["Projects_Locate"], ex.Message); }
    }

    private async Task DiscardAsync(ProjectCard card)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Title = loc["Projects_DiscardTitle"], Content = loc["Projects_DiscardMessage"],
                PrimaryButtonText = loc["Projects_DiscardDraft"], CloseButtonText = loc["Common_Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowSafeAsync() != ContentDialogResult.Primary) return;
            await EditorDrafts.DeleteAsync(card.Path);
            EditorProjects.NotifyChanged();
        }
        catch (Exception ex) { Log.Error("ProjectsView.Discard", ex); }
    }

    private async Task DeleteAsync(ProjectCard card)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Title = loc["Dialog_Delete_Title"], Content = string.Format(loc["Dialog_Delete_Message"], Path.GetFileName(card.Path)),
                PrimaryButtonText = loc["Dialog_Delete_Confirm"], CloseButtonText = loc["Common_Cancel"],
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowSafeAsync() != ContentDialogResult.Primary) return;
            var files = App.GetService<IFileOperationService>();
            if (await files.MoveToRecycleBinAsync([card.Path], App.WindowHandle)) await EditorProjects.ForgetAsync(card.Path);
            else await ShowErrorAsync(loc["Dialog_Delete_Title"], loc["Dialog_Delete_Failed"]);
        }
        catch (Exception ex) { Log.Error("ProjectsView.Delete", ex); }
    }

    private Task ShowErrorAsync(string title, string message) => new ContentDialog
    {
        XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = message, CloseButtonText = loc["Share_Close"]
    }.ShowSafeAsync();
}
