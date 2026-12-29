using System.Text.Json;
using Reeled.Helpers;
using Reeled.Models.Editing;

namespace Reeled.Services.Editing;

/// <summary>
/// Unsaved editor work. <paramref name="ProjectModifiedUtc"/> is the version of the project the work was based
/// on, so an old draft can't quietly replace a newer project.
/// </summary>
internal sealed record DraftFile(int Version, string? ProjectPath, DateTime? ProjectModifiedUtc, EditSequence Sequence);

/// <summary>
/// Drafts live in Reeled's own data folder, one file per editor window, and are gone once the work is saved or
/// discarded. One that is still there without a window was left by a crash.
/// </summary>
internal static class EditorDrafts
{
    private const string Extension = ".json";
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reeled", "Drafts");

    internal static string NewPath() => Path.Combine(Folder, Guid.NewGuid().ToString("N") + Extension);

    internal static Task WriteAsync(string path, DraftFile draft) => Task.Run(() =>
    {
        Directory.CreateDirectory(Folder);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(draft));
        File.Move(temporary, path, overwrite: true);
    });

    internal static Task DeleteAsync(string path) => Task.Run(() =>
    {
        try { File.Delete(path); }
        catch (Exception ex) { Log.Error("EditorDrafts.Delete", ex); }
    });

    internal static Task<string[]> ListAsync() => Task.Run(() =>
        Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*" + Extension) : []);

    internal static Task<DraftFile?> ReadAsync(string path) => Task.Run(() =>
        JsonSerializer.Deserialize<DraftFile>(File.ReadAllText(path)));

    /// <summary>When a project was last written, or null when it isn't there.</summary>
    internal static Task<DateTime?> ModifiedAsync(string path) => Task.Run(() =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : (DateTime?)null);
}
