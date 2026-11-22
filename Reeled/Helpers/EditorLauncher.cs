using System;
using Reeled.Models;
using Reeled.ViewModels;
using Reeled.Views;

namespace Reeled.Helpers;

internal static class EditorLauncher
{
    public static void Open(GameClip? clip = null, TimeSpan? position = null,
        (TimeSpan Start, TimeSpan Length)? range = null, ShareDestination? destination = null)
    {
        var player = App.GetService<PlayerViewModel>();
        if (player.IsPlaying) player.TogglePlayPause();
        new ClipEditorWindow(clip, position, range, destination).Activate();
    }
}
