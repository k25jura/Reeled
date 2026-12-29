using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Reeled.Helpers;
using Reeled.Services;
using Reeled.ViewModels;

namespace Reeled.Views;

/// <summary>The clip editor section: the projects take the place of the clips, and the header offers new and open.</summary>
public sealed partial class HomePage
{
    private void WireProjects()
    {
        ProjectsPanel.MenuCreated += menu =>
        {
            menu.Opening += OnFlyoutOpening;
            menu.Opened += OnFlyoutOpened;
        };
        ProjectsPanel.CountChanged += count => ProjectsCountText.Text = $"{count} {LayoutLoc.FormatPlural("Plural_Project", count)}";
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(HomeViewModel.CurrentSection)) return;
            if (ViewModel.IsProjectsSelected && IsSelecting) ClearSelection();
            ProjectsPanel.IsActive = ViewModel.IsProjectsSelected;
        };
        ProjectsPanel.IsActive = ViewModel.IsProjectsSelected;
    }

    private void LocalizeProjects(ILocalizationService loc)
    {
        NewProjectText.Text = loc["Editor_NewProject"];
        OpenProjectText.Text = loc["Editor_OpenProject"];
        Tip.Set(OpenProjectButton, loc["Editor_OpenProject"] + " (Ctrl+O)");
    }

    private async void OnProjectsTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button && IsCtrlDown())
        {
            OpenSectionInNewTab(NavigationSection.Projects);
            return;
        }
        DirectoriesTreeView.SelectedItem = null;
        await ViewModel.SelectProjectsAsync();
        UpdateActiveIndicator(animate: true);
    }

    private void OnNewProjectClick(object sender, RoutedEventArgs e) => EditorLauncher.Open();

    private async void OnOpenProjectClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await EditorLauncher.PickProjectAsync() is { } path) EditorLauncher.Open(projectPath: path);
        }
        catch (Exception ex)
        {
            await new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = LayoutLoc["Editor_OpenProject"],
                Content = ex.Message, CloseButtonText = LayoutLoc["Share_Close"] }.ShowSafeAsync();
        }
    }

    /// <summary>The projects come in the way the clips do when the section changes.</summary>
    private void PlayProjectsTransition()
    {
        if (!ViewModel.IsProjectsSelected || Motion.IsReduced) return;
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(Motion.Spline(ProjectsPanel, "Opacity", 1, Motion.Medium, from: 0));
        sb.Children.Add(Motion.Spline(ProjectsTranslate, "Y", 0, Motion.Medium, from: 14));
        Motion.Begin(sb);
    }
}
