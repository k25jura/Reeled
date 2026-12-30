using System.Collections.Concurrent;
using System.Text.Json;
using Reeled.Helpers;
using Reeled.Models.Editing;

namespace Reeled.Services.Editing;

internal sealed record ProjectFile(int Version, EditSequence Sequence);

/// <summary>What the projects page shows about a project without opening it. For a draft, <paramref name="Path"/> is the draft.</summary>
internal sealed record ProjectSummary(string Path, bool Exists, bool Readable, DateTime ModifiedUtc, TimeSpan Length,
    string? ThumbnailSource, int MissingMedia)
{
    public bool IsDraft { get; init; }

    /// <summary>The project a draft was made from, if it had been saved before.</summary>
    public string? DraftOf { get; init; }
}

/// <summary>
/// The projects the editor remembers: the list of paths lives in the settings, everything else is read from
/// the files. Reading touches the disk, so <see cref="ReadAsync"/> does it off the UI thread.
/// </summary>
internal static class EditorProjects
{
    internal const int MaximumRemembered = 100;

    private sealed record Parsed(DateTime ModifiedUtc, long Size, bool Readable, TimeSpan Length, string[] Media, string[] Videos, string? DraftOf = null);
    private static readonly ConcurrentDictionary<string, Parsed> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Readers = new(4);

    /// <summary>The list changed, or something in it was saved. Raised on the UI thread.</summary>
    internal static event Action? Changed;

    internal static void NotifyChanged() => Changed?.Invoke();

    private static ILocalStorageService Storage => App.GetService<ILocalStorageService>();
    private static List<string> Remembered => Storage.CurrentSettings.RecentEditorProjects ??= new();

    internal static string[] Paths => [.. Remembered];

    internal static Task RememberAsync(string path)
    {
        var recent = Remembered;
        recent.RemoveAll(item => PathUtil.PathEquals(item, path));
        recent.Insert(0, path);
        if (recent.Count > MaximumRemembered) recent.RemoveRange(MaximumRemembered, recent.Count - MaximumRemembered);
        return SaveAsync();
    }

    internal static Task ForgetAsync(string path)
    {
        Remembered.RemoveAll(item => PathUtil.PathEquals(item, path));
        return SaveAsync();
    }

    /// <summary>A project that was moved or renamed outside Reeled keeps its place in the list.</summary>
    internal static Task RelocateAsync(string oldPath, string newPath)
    {
        var recent = Remembered;
        recent.RemoveAll(item => PathUtil.PathEquals(item, newPath) && !PathUtil.PathEquals(item, oldPath));
        int index = recent.FindIndex(item => PathUtil.PathEquals(item, oldPath));
        if (index >= 0) recent[index] = newPath;
        else recent.Insert(0, newPath);
        return SaveAsync();
    }

    private static Task SaveAsync()
    {
        NotifyChanged();
        return Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }

    internal static async Task<ProjectSummary> ReadAsync(string path, bool isDraft = false)
    {
        // An unplugged network drive can take many seconds to answer; a few at a time keeps the rest moving
        await Readers.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => Read(path, isDraft)).ConfigureAwait(false); }
        finally { Readers.Release(); }
    }

    private static ProjectSummary Read(string path, bool isDraft)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new(path, false, true, DateTime.MinValue, TimeSpan.Zero, null, 0);
            if (!Cache.TryGetValue(path, out var parsed) || parsed.ModifiedUtc != file.LastWriteTimeUtc || parsed.Size != file.Length)
                Cache[path] = parsed = Parse(file, isDraft);
            return Summarize(path, parsed) with { IsDraft = isDraft, DraftOf = parsed.DraftOf };
        }
        catch (Exception ex)
        {
            Log.Error("EditorProjects.Read", ex);
            return new(path, true, false, DateTime.MinValue, TimeSpan.Zero, null, 0) { IsDraft = isDraft };
        }
    }

    private static Parsed Parse(FileInfo file, bool isDraft)
    {
        try
        {
            using var stream = file.OpenRead();
            if (isDraft)
            {
                if (JsonSerializer.Deserialize<DraftFile>(stream) is { Version: 1, Sequence: { } work } draft)
                    return Describe(work, file.LastWriteTimeUtc, file.Length) with { DraftOf = draft.ProjectPath };
            }
            else if (JsonSerializer.Deserialize<ProjectFile>(stream) is { Version: 1, Sequence: { } sequence })
                return Describe(sequence, file.LastWriteTimeUtc, file.Length);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
        return new(file.LastWriteTimeUtc, file.Length, false, TimeSpan.Zero, [], []);
    }

    private static Parsed Describe(EditSequence sequence, DateTime modifiedUtc, long size)
    {
        var videos = sequence.Segments.Select(part => part.Source.Path)
            .Concat(sequence.Elements.Where(item => item.Kind == ElementKind.Video).Select(item => item.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var media = videos.Concat(sequence.Elements.Where(item => item.Kind is ElementKind.Audio or ElementKind.Image).Select(item => item.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(modifiedUtc, size, true, sequence.Duration, media, videos);
    }

    private static ProjectSummary Summarize(string path, Parsed parsed)
    {
        // Clips come and go without the project changing, so this part is looked up every time
        var missing = parsed.Media.Where(item => !File.Exists(item)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(path, true, parsed.Readable, parsed.ModifiedUtc, parsed.Length,
            parsed.Videos.FirstOrDefault(item => !missing.Contains(item)), missing.Count);
    }
}
