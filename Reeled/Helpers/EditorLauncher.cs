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
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null, string? projectPath = null, string? draftPath = null)
    {
        var open = projectPath != null ? WindowOf(projectPath)
            : draftPath != null ? OpenWindows.FirstOrDefault(item => PathUtil.PathEquals(item.DraftPath, draftPath)) : null;
        if (open != null)
        {
            open.BringToFront();
            return;
        }
        var player = App.GetService<PlayerViewModel>();
        if (player.IsPlaying) player.TogglePlayPause();
        if (App.Window is MainWindow main)
        {
            if (player.IsFullscreen) main.SetFullscreen(false);
            main.SetCursorHidden(false);
            main.SetPlayerGlassSuspended(true);
        }
        var window = new ClipEditorWindow(clip, position, range, destination, projectPath, draftPath);
        OpenWindows.Add(window);
        window.Closed += (_, _) =>
        {
            OpenWindows.Remove(window);
            Services.Editing.EditorProjects.NotifyChanged();
            if (OpenWindows.Count == 0 && App.Window is MainWindow mw)
            {
                mw.SetPlayerGlassSuspended(false);
            }
            if (mainWindowClosed && OpenWindows.Count == 0)
            {
                try { Application.Current?.Exit(); } catch { }
            }
        };
        WindowReveal.ActivateWhenDrawn(window);
    }

    /// <summary>Lets the user choose a project file; null when they changed their mind.</summary>
    internal static async Task<string?> PickProjectAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.FileTypeFilter.Add(ProjectExtension);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private static ClipEditorWindow? WindowOf(string path) =>
        OpenWindows.FirstOrDefault(window => PathUtil.PathEquals(window.ProjectPath, path));

    /// <summary>Drafts that belong to a window: work in progress, not something left behind.</summary>
    internal static string[] OpenDrafts => [.. OpenWindows.Select(window => window.DraftPath).OfType<string>()];

    internal static bool IsProjectOpen(string path) => WindowOf(path) != null;

    /// <summary>Two windows on one project would overwrite each other's work.</summary>
    internal static bool IsOpenElsewhere(string path, ClipEditorWindow window) =>
        WindowOf(path) is { } other && !ReferenceEquals(other, window);
}
