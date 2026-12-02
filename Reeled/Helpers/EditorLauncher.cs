using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Reeled.Models;
using Reeled.Services;
using Reeled.ViewModels;
using Reeled.Views;

namespace Reeled.Helpers;

internal static class EditorLauncher
{
    internal const string ProjectExtension = ".reeledproject";
    private static readonly HashSet<ClipEditorWindow> OpenWindows = new();
    private static bool mainWindowClosed;

    internal static bool HasOpenWindows => OpenWindows.Count > 0;

    internal static void NotifyMainWindowClosed()
    {
        mainWindowClosed = true;
    }

    internal static bool IsProjectFilePath(string path) =>
        Path.GetExtension(path).Equals(ProjectExtension, StringComparison.OrdinalIgnoreCase);

    public static void Open(GameClip? clip = null, TimeSpan? position = null,
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null, string? projectPath = null)
    {
        var player = App.GetService<PlayerViewModel>();
        if (player.IsPlaying) player.TogglePlayPause();
        if (App.Window is MainWindow main) main.SetCursorHidden(false);
        var window = new ClipEditorWindow(clip, position, range, destination, projectPath);
        OpenWindows.Add(window);
        window.Closed += (_, _) =>
        {
            OpenWindows.Remove(window);
            if (mainWindowClosed && OpenWindows.Count == 0)
            {
                try { Application.Current?.Exit(); } catch { }
            }
        };
        window.Activate();
    }

    public static void ShowProjects(FrameworkElement anchor)
    {
        var loc = App.GetService<ILocalizationService>();
        var storage = App.GetService<ILocalStorageService>();
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void Add(string label, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(loc["Editor_NewProject"], "\uE710", () => Open());
        Add(loc["Editor_OpenProject"], "\uE838", async () =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
                picker.FileTypeFilter.Add(ProjectExtension);
                var file = await picker.PickSingleFileAsync();
                if (file != null) Open(projectPath: file.Path);
            }
            catch (Exception ex)
            {
                if (anchor.XamlRoot != null)
                    await new ContentDialog { XamlRoot = anchor.XamlRoot, Title = loc["Editor_OpenProject"],
                        Content = ex.Message, CloseButtonText = loc["Share_Close"] }.ShowSafeAsync();
            }
        });
        var recent = storage.CurrentSettings.RecentEditorProjects ??= new();
        var available = recent.Where(File.Exists).Take(8).ToArray();
        if (available.Length > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var heading = new MenuFlyoutItem { Text = loc["Editor_RecentProjects"], IsEnabled = false };
            menu.Items.Add(heading);
            foreach (string path in available)
                Add(Path.GetFileNameWithoutExtension(path), "\uE8A5", () => Open(projectPath: path));
        }
        if (recent.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(loc["Editor_ClearRecent"], "\uE8BB", async () =>
            {
                recent.Clear();
                await storage.SaveSettingsAsync(storage.CurrentSettings);
            });
        }
        menu.ShowAt(anchor);
    }

    internal static Task RememberProjectAsync(string path)
    {
        var storage = App.GetService<ILocalStorageService>();
        var settings = storage.CurrentSettings;
        var recent = settings.RecentEditorProjects ??= new();
        recent.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, path);
        if (recent.Count > 12) recent.RemoveRange(12, recent.Count - 12);
        return storage.SaveSettingsAsync(settings);
    }
}
