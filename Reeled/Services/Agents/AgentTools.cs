using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Reeled.Services.Sharing;
using Reeled.ViewModels;
using Reeled.Views;

namespace Reeled.Services.Agents;

/// <summary>
/// The tools themselves, one instance per call, on the UI thread. They only take clips that are in the library
/// and folders inside the watched ones, and go through the same code as the app's own menus.
/// </summary>
internal sealed class AgentTools(string client, CancellationToken token)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // names in other alphabets stay readable (and short)
    };

    private readonly HomeViewModel _library = App.GetService<HomeViewModel>();
    private readonly AppSettings _settings = App.GetService<ILocalStorageService>().CurrentSettings;
    private readonly ILocalizationService _loc = App.GetService<ILocalizationService>();
    private JsonElement _args;

    public async Task<string> RunAsync(AgentTool tool, JsonElement arguments)
    {
        _args = arguments;
        // Right after Reeled starts the library is still being read
        if (_library.AllClips.Count == 0 && _library.LibraryScan is { } scan)
            await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(20), token));
        token.ThrowIfCancellationRequested();

        object result = tool.Name switch
        {
            AgentCatalog.ListLibrary => ListLibrary(),
            AgentCatalog.FindClips => FindClips(),
            AgentCatalog.GetClip => await GetClipAsync(),
            AgentCatalog.TagClips => await TagClipsAsync(),
            AgentCatalog.SetFavorite => await SetFavoriteAsync(),
            AgentCatalog.AddMoment => await AddMomentAsync(),
            AgentCatalog.RenameClip => RenameClip(),
            AgentCatalog.MoveClips => await MoveClipsAsync(),
            AgentCatalog.TrimClip => await TrimClipAsync(),
            AgentCatalog.CreateDraft => await CreateDraftAsync(),
            AgentCatalog.ShareClip => await ShareClipAsync(),
            AgentCatalog.DeleteClips => await DeleteClipsAsync(),
            _ => throw new AgentException($"Unknown tool: {tool.Name}")
        };
        return JsonSerializer.Serialize(result, Json);
    }

    // ---- Find and read ----------------------------------------------------------------------------

    private object ListLibrary()
    {
        var folders = new List<object>();
        void Visit(IEnumerable<DirectoryNode> nodes)
        {
            foreach (var node in nodes)
            {
                folders.Add(new { path = node.FullPath, clips = node.ClipCount });
                Visit(node.SubDirectories);
            }
        }
        Visit(_library.Directories);
        var allowed = _settings.Agents;
        return new
        {
            clips = _library.AllClips.Count,
            size_mb = Megabytes(_library.AllClips.Sum(c => c.FileSizeBytes)),
            favorites = _library.FavoritesCount,
            folders,
            tags = _library.TagLibrary.Select(t => new { name = t, clips = _library.CountWithTag(t) }),
            local_time = Local(DateTime.UtcNow),
            allowed = new { read = allowed.Read, organize = allowed.Organize, create = allowed.Create, share_and_delete = allowed.ShareAndDelete }
        };
    }

    private object FindClips()
    {
        IEnumerable<GameClip> clips = _library.AllClips;
        if (Text("query") is { } query)
        {
            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            clips = clips.Where(c => words.All(w => Has(c.DisplayName, w) || Has(c.FileName, w) || Has(c.FolderName, w)));
        }
        if (Text("folder") is { } folder)
        {
            clips = Path.IsPathFullyQualified(folder)
                ? clips.Where(c => PathUtil.IsUnder(c.FilePath, FullPath(folder)))
                : clips.Where(c => c.DirectoryPath.Split('\\', '/').Contains(folder, StringComparer.CurrentCultureIgnoreCase));
        }
        foreach (var tag in Texts("tags")) clips = clips.Where(c => c.Tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase));
        if (Flag("favorite") is { } favorite) clips = clips.Where(c => c.IsFavorite == favorite);
        if (Flag("has_moments") is { } moments) clips = clips.Where(c => c.HasBookmarks == moments);
        if (Flag("shared") is { } shared) clips = clips.Where(c => c.IsShared == shared);
        if (Date("from", endOfDay: false) is { } from) clips = clips.Where(c => c.EffectiveDate.ToLocalTime() >= from);
        if (Date("to", endOfDay: true) is { } to) clips = clips.Where(c => c.EffectiveDate.ToLocalTime() < to);
        clips = Text("sort") switch
        {
            null or "newest" => clips.OrderByDescending(c => c.EffectiveDate),
            "oldest" => clips.OrderBy(c => c.EffectiveDate),
            "name" => clips.OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            "longest" => clips.OrderByDescending(c => c.Duration),
            "largest" => clips.OrderByDescending(c => c.FileSizeBytes),
            var other => throw new AgentException($"Unknown sort: {other}")
        };
        var all = clips.ToList();
        int offset = (int)Math.Clamp(Number("offset") ?? 0, 0, int.MaxValue), limit = (int)Math.Clamp(Number("limit") ?? 50, 1, 200);
        return new { total = all.Count, offset, clips = all.Skip(offset).Take(limit).Select(c => Describe(c)) };

        static bool Has(string text, string word) => text.Contains(word, StringComparison.CurrentCultureIgnoreCase);
    }

    private async Task<object> GetClipAsync()
    {
        var clip = Clip();
        await ReadLengthAsync(clip);
        return Describe(clip, detailed: true);
    }

    private object Describe(GameClip clip, bool detailed = false) => new
    {
        path = clip.FilePath,
        title = string.IsNullOrWhiteSpace(clip.CustomTitle) ? null : clip.CustomTitle,
        folder = clip.FolderName,
        date = Local(clip.EffectiveDate),
        // Lengths are read in the background; get_clip reads one right away
        length_seconds = clip.Duration > TimeSpan.Zero ? Math.Round(clip.Duration.TotalSeconds, 1) : (double?)null,
        size_mb = Megabytes(clip.FileSizeBytes),
        resolution = clip.VideoWidth > 0 ? $"{clip.VideoWidth}x{clip.VideoHeight}" : null,
        fps = clip.Framerate > 0 ? Math.Round(clip.Framerate, 2) : (double?)null,
        tags = clip.HasTags ? clip.Tags : null,
        favorite = clip.IsFavorite ? true : (bool?)null,
        moment_count = clip.HasBookmarks && !detailed ? clip.BookmarkCount : (int?)null,
        share_count = clip.IsShared && !detailed ? clip.ShareCount : (int?)null,
        moments = !detailed ? null : clip.Bookmarks.OrderBy(b => b.Timestamp).Select(b => new
        {
            start_seconds = Math.Round(b.Timestamp.TotalSeconds, 2),
            end_seconds = b.EndTimestamp is { } end ? Math.Round(end.TotalSeconds, 2) : (double?)null,
            label = b.Label
        }),
        shares = !detailed ? null : App.GetService<ShareService>().SharesOf(clip.FilePath).Where(s => s.Link != null).Select(s => new
        {
            link = s.Link,
            shared = Local(s.SharedUtc),
            expires = s.ExpiresUtc is { } expires ? Local(expires) : null
        })
    };

    // ---- Organize ---------------------------------------------------------------------------------

    private async Task<object> TagClipsAsync()
    {
        var clips = Clips();
        var add = Texts("add").Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var remove = Texts("remove").Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        if (add.Count + remove.Count == 0) throw new AgentException("Give at least one tag to add or remove.");
        if (add.Any(t => t.Length > 40 || t.Any(char.IsControl))) throw new AgentException("A tag can have up to 40 characters.");
        add = add.Select(_library.CreateTag).ToList();
        await ForEachAsync(clips, clip =>
        {
            foreach (var tag in add) _library.SetClipTag(clip, tag, true);
            foreach (var tag in remove) _library.SetClipTag(clip, tag, false);
            return Task.CompletedTask;
        });
        return new { clips = clips.Select(c => new { path = c.FilePath, tags = c.Tags }) };
    }

    private async Task<object> SetFavoriteAsync()
    {
        var clips = Clips();
        bool favorite = Flag("favorite") ?? throw Missing("favorite");
        await ForEachAsync(clips, clip => clip.IsFavorite == favorite ? Task.CompletedTask : _library.ToggleFavoriteAsync(clip));
        return new { changed = true, clips = clips.Count, favorite };
    }

    private async Task<object> AddMomentAsync()
    {
        var clip = Clip();
        await ReadLengthAsync(clip);
        var (start, end) = Range(clip, required: false);
        string label = Text("label")?.Trim() ?? string.Empty;
        if (label.Length > 100) throw new AgentException("A label can have up to 100 characters.");
        double length = clip.Duration.TotalSeconds;
        var moment = new ClipBookmark
        {
            Timestamp = start,
            EndTimestamp = end,
            PositionPercentage = length > 0 ? start.TotalSeconds / length * 100 : 0,
            EndPositionPercentage = end is { } e && length > 0 ? e.TotalSeconds / length * 100 : null
        };
        moment.Label = label.Length > 0 ? label
            : end != null ? string.Format(_loc["Player_DefaultRangeLabel"], moment.FormattedTimestamp, moment.FormattedEndTimestamp)
            : string.Format(_loc["Player_DefaultMarkLabel"], moment.FormattedTimestamp);
        await _library.AddMomentAsync(clip, moment);
        return Describe(clip, detailed: true);
    }

    private object RenameClip()
    {
        var clip = Clip();
        string name = FileNamePart(Text("new_name") ?? throw Missing("new_name"));
        if (!_library.RenameClipInternal(clip, name))
            throw new AgentException("The clip couldn't be renamed: the name is taken, or the file is in use.");
        return new { path = clip.FilePath };
    }

    private async Task<object> MoveClipsAsync()
    {
        var clips = Clips();
        string folder = FullPath(Text("folder") ?? throw Missing("folder"));
        if (!_settings.WatchDirectories.Any(root => PathUtil.IsUnder(folder, root)) || !Directory.Exists(folder))
            throw new AgentException("That folder isn't in the library. Use a folder path from list_library.");
        var skipped = new List<string>();
        var result = await _library.TransferClipsAsync(clips.Select(c => c.FilePath).ToList(), folder, FileTransferKind.Move, conflict =>
        {
            skipped.Add(conflict.SourcePath);
            return Task.FromResult(new ConflictDecision(ConflictChoice.Skip, false));
        }, null, token);
        return new
        {
            moved = result.Done.Select(d => new { from = d.Source, to = d.Destination }),
            name_taken = skipped.Count > 0 ? skipped : null,
            failed = result.Failed.Count > 0 ? result.Failed.Select(f => new { path = f.Path, reason = f.Error.Message }) : null
        };
    }

    // ---- Make clips -------------------------------------------------------------------------------

    private async Task<object> TrimClipAsync()
    {
        var clip = Clip();
        NeedFfmpeg();
        await ReadLengthAsync(clip);
        var (start, end) = Range(clip, required: true);
        string extension = Path.GetExtension(clip.FilePath);
        string name = Text("name") is { } wanted ? FileNamePart(wanted) : Path.GetFileNameWithoutExtension(clip.FilePath) + " (trim)";
        if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length];

        // Written elsewhere first, so a failed or half-made file never shows up in the library
        Directory.CreateDirectory(ShareService.WorkFolder);
        string working = Path.Combine(ShareService.WorkFolder, $"trim-{Guid.NewGuid():N}{extension}");
        string folder = clip.DirectoryPath;
        try
        {
            await ClipCompressor.TrimAsync(clip.FilePath, working, start, end!.Value - start, new Progress<double>(), token);
            string made = await Task.Run(() =>
            {
                if (!File.Exists(working) || new FileInfo(working).Length == 0) throw new AgentException("The trim produced no video.");
                for (int i = 1; ; i++)
                {
                    string target = Path.Combine(folder, (i == 1 ? name : $"{name} ({i})") + extension);
                    if (File.Exists(target)) continue;
                    try { File.Move(working, target); return target; }
                    catch (IOException) when (File.Exists(target) && File.Exists(working)) { } // taken a moment ago
                }
            });
            _library.AddCreatedClip(made);
            return new { path = made };
        }
        finally
        {
            _ = Task.Run(() => { try { File.Delete(working); } catch { } });
        }
    }

    private async Task<object> CreateDraftAsync()
    {
        if (!_args.TryGetProperty("clips", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 50)
            throw new AgentException("Give 1 to 50 clips.");
        NeedFfmpeg();
        var renderer = new EditRenderer();
        var segments = new List<EditSegment>();
        foreach (var item in list.EnumerateArray())
        {
            _args = item; // each entry is read like a call of its own
            var clip = Clip();
            SourceMedia media;
            try { media = await renderer.ProbeAsync(clip.FilePath, token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw new AgentException($"{clip.FileName} couldn't be read: {ex.Message}"); }
            var start = Seconds("start_seconds") ?? TimeSpan.Zero;
            var end = Seconds("end_seconds") ?? media.Duration;
            if (end > media.Duration) end = media.Duration;
            if (start >= end) throw new AgentException($"The part of {clip.FileName} is empty or starts after its end ({Math.Round(media.Duration.TotalSeconds, 1)} s).");
            segments.Add(EditSegment.FromSource(media) with { In = start, Out = end });
        }
        var sequence = new EditSequence([.. segments]);
        await EditorDrafts.WriteAsync(EditorDrafts.NewPath(), new DraftFile(1, null, null, sequence));
        EditorProjects.NotifyChanged();
        return new { created = true, length_seconds = Math.Round(sequence.Duration.TotalSeconds, 1), where = "First in the list under \"Clip editor\" in Reeled, as an unsaved draft" };
    }

    // ---- Share and delete: the user confirms each one ----------------------------------------------

    private async Task<object> ShareClipAsync()
    {
        var clip = Clip();
        await ReadLengthAsync(clip);
        bool part = Number("start_seconds") != null || Number("end_seconds") != null;
        TimeSpan start = TimeSpan.Zero;
        TimeSpan? end = null;
        if (part) (start, end) = Range(clip, required: true);

        var prefs = _settings.Share;
        if (prefs.Destination == ShareDestination.FileOnly)
            throw new AgentException("The user's sharing settings don't upload anything. They can pick a host under Sharing in Reeled's settings.");
        if (ShareService.NeedsFfmpeg(prefs.Quality, part)) NeedFfmpeg();
        var service = App.GetService<ShareService>();
        if (service.Current?.IsRunning == true) throw new AgentException("Reeled is already sharing a clip. Try again when it's done.");

        // The very thing the user agreed to is what runs: nothing is read again from the settings afterwards
        var request = new ShareRequest(clip, prefs.Quality, prefs.Destination, part ? start : null, part ? end - start : null);
        string? range = part ? $"{Clock(start)} - {Clock(end!.Value)}" : null;
        await ConfirmAsync(new AgentQuestion(client, false, [clip], range, ShareUploader.HostName(prefs.Destination)), _settings.Agents.AskBeforeSharing);
        if (service.Current?.IsRunning == true) throw new AgentException("Reeled started sharing another clip meanwhile. Try again when it's done.");

        var job = service.Start(request);
        // Long uploads go on in Reeled; the agent can look the link up later
        for (int i = 0; i < 450 && job.IsRunning; i++) await Task.Delay(200, token);
        return job.Stage switch
        {
            ShareStage.Done => new { link = job.Link, size_mb = Megabytes(job.OutputBytes) },
            ShareStage.Failed => throw new AgentException(job.Error ?? "Sharing failed."),
            ShareStage.Cancelled => throw new AgentException("The user cancelled the upload."),
            _ => new { still_uploading = true, next = "Reeled goes on with it. Call get_clip in a while; the link will be under shares." }
        };
    }

    private async Task<object> DeleteClipsAsync()
    {
        var clips = Clips();
        await ConfirmAsync(new AgentQuestion(client, true, clips, null, null),
            _settings.Agents.AskBeforeDeleting || clips.Count > AgentCatalog.MaxUnaskedDeletes);
        int failed = await _library.DeleteClipsAsync(clips);
        return new { deleted = clips.Count - failed, failed, where = "Recycle Bin" };
    }

    private async Task ConfirmAsync(AgentQuestion question, bool ask)
    {
        string names = string.Join(", ", question.Clips.Select(c => c.FilePath));
        string action = question.Delete ? "delete" : "share";
        if (!ask)
        {
            AgentLog.Add(client, "confirmation", $"not asked, {action}: {names}");
            return;
        }
        var (answer, remember) = await AgentConfirmWindow.AskAsync(question, token);
        token.ThrowIfCancellationRequested();
        switch (answer)
        {
            case AgentAnswer.Busy: throw new AgentException("Reeled is already asking the user about something else. Wait for their answer.");
            case AgentAnswer.TimedOut: throw new AgentException("The user didn't answer in Reeled in time, so nothing was done.");
            case AgentAnswer.No: throw new AgentException("The user said no in Reeled. Nothing was done.");
        }
        AgentServer.Require(AgentPermission.ShareAndDelete);
        AgentLog.Add(client, "confirmation", $"the user allowed it, {action}: {names}{(remember ? " (and turned the question off)" : "")}");
        if (!remember) return;
        if (question.Delete) _settings.Agents.AskBeforeDeleting = false;
        else _settings.Agents.AskBeforeSharing = false;
        await App.GetService<ILocalStorageService>().SaveSettingsAsync(_settings);
        AgentServer.NotifyPreferencesChanged();
    }

    // ---- Arguments --------------------------------------------------------------------------------

    private static AgentException Missing(string name) => new($"\"{name}\" is missing.");

    private bool Has(string name, out JsonElement value)
    {
        value = default;
        return _args.ValueKind == JsonValueKind.Object && _args.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }

    private string? Text(string name) => !Has(name, out var v) ? null
        : v.ValueKind == JsonValueKind.String ? (v.GetString() is { } s && !string.IsNullOrWhiteSpace(s) ? s : null)
        : throw new AgentException($"\"{name}\" has to be text.");

    private bool? Flag(string name) => !Has(name, out var v) ? null
        : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean()
        : throw new AgentException($"\"{name}\" has to be true or false.");

    private double? Number(string name) => !Has(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d) ? d
        : throw new AgentException($"\"{name}\" has to be a number.");

    private TimeSpan? Seconds(string name) => Number(name) is not { } n ? null
        : n is >= 0 and < 1_000_000 ? TimeSpan.FromSeconds(n) : throw new AgentException($"\"{name}\" is out of range.");

    private List<string> Texts(string name)
    {
        if (!Has(name, out var v)) return [];
        if (v.ValueKind != JsonValueKind.Array || v.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            throw new AgentException($"\"{name}\" has to be a list of texts.");
        return v.EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    private DateTime? Date(string name, bool endOfDay)
    {
        if (Text(name) is not { } text) return null;
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            throw new AgentException($"\"{name}\" isn't a date like 2026-12-28 or 2026-12-28T20:00.");
        return endOfDay && !text.Contains(':') ? date.Date.AddDays(1) : date;
    }

    private GameClip Clip() => Clip(Text("path") ?? throw Missing("path"));

    /// <summary>Only what the library knows: this is also what keeps agents inside the watched folders.</summary>
    private GameClip Clip(string path) => _library.FindLibraryClip(FullPath(path))
        ?? throw new AgentException($"Not in the library: {path}. Use a path from find_clips.");

    private List<GameClip> Clips()
    {
        var paths = Texts("paths");
        if (paths.Count == 0) throw Missing("paths");
        if (paths.Count > AgentCatalog.MaxClipsPerCall) throw new AgentException($"At most {AgentCatalog.MaxClipsPerCall} clips at a time.");
        return paths.Select(Clip).Distinct().ToList();
    }

    private static string FullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { throw new AgentException($"Not a valid path: {path}"); }
    }

    private static string FileNamePart(string name)
    {
        name = name.Trim().TrimEnd('.');
        if (name.Length is 0 or > 150 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new AgentException("That can't be a file name. Leave out folders and characters like \\ / : * ? \" < > |");
        return name;
    }

    private (TimeSpan Start, TimeSpan? End) Range(GameClip clip, bool required)
    {
        var start = Seconds("start_seconds") ?? (required ? TimeSpan.Zero : throw Missing("start_seconds"));
        var end = Seconds("end_seconds");
        if (required && end == null) end = clip.Duration > TimeSpan.Zero ? clip.Duration : throw Missing("end_seconds");
        if (clip.Duration > TimeSpan.Zero)
        {
            if (start >= clip.Duration) throw new AgentException($"The clip is only {Math.Round(clip.Duration.TotalSeconds, 1)} seconds long.");
            if (end > clip.Duration) end = clip.Duration;
        }
        if (end <= start) throw new AgentException("The end has to come after the start.");
        return (start, end);
    }

    // ---- Small helpers ----------------------------------------------------------------------------

    private static void NeedFfmpeg()
    {
        if (!FfmpegLocator.IsAvailable) throw new AgentException("This needs FFmpeg. The user can install it under Sharing in Reeled's settings.");
    }

    private static async Task ReadLengthAsync(GameClip clip)
    {
        if (clip.Duration <= TimeSpan.Zero) await App.GetService<IClipMetadataService>().PopulateMetadataAsync(clip);
    }

    /// <summary>Each change saves and re-sorts the library, so long lists leave the window time to breathe.</summary>
    private async Task ForEachAsync(IReadOnlyList<GameClip> clips, Func<GameClip, Task> change)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            await change(clips[i]);
            if (i % 5 == 4) await Task.Delay(1, CancellationToken.None);
        }
    }

    private static double Megabytes(long bytes) => Math.Round(bytes / 1048576.0, 1);
    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    private static string Clock(TimeSpan t) => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
}
