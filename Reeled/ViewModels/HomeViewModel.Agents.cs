using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Reeled.Models;

namespace Reeled.ViewModels;

/// <summary>What the agent tools need from the library beyond what its own UI uses.</summary>
public partial class HomeViewModel
{
    /// <summary>The scan in progress, if any.</summary>
    internal Task? LibraryScan => _syncTask;

    /// <summary>Shows a clip Reeled just made without waiting for the folder watcher.</summary>
    internal void AddCreatedClip(string path) => AddClipFromDisk(path);

    internal async Task AddMomentAsync(GameClip clip, ClipBookmark moment)
    {
        var settings = _storageService.CurrentSettings;
        if (!settings.Bookmarks.TryGetValue(clip.FilePath, out var saved)) settings.Bookmarks[clip.FilePath] = saved = new List<ClipBookmark>();
        saved.Add(moment);
        InsertByTime(clip.Bookmarks, moment);

        var player = App.GetService<PlayerViewModel>();
        if (player.CurrentClip is { } playing && string.Equals(playing.FilePath, clip.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            InsertByTime(player.Bookmarks, moment);
            if (!ReferenceEquals(playing, clip)) InsertByTime(playing.Bookmarks, moment);
        }
        await _storageService.SaveSettingsAsync(settings);
        UpdateBookmarkCounts();
    }

    private static void InsertByTime(IList<ClipBookmark> list, ClipBookmark moment) =>
        list.Insert(list.Count(b => b.Timestamp <= moment.Timestamp), moment);
}
