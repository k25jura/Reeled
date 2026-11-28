using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

/// <summary>Window-local playback files. All operations are serialized by the editor's render gate.</summary>
internal sealed class EditPreviewCache(EditRenderer renderer) : IDisposable
{
    private const long CacheBudget = 512L * 1024 * 1024;
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"reeled-editor-{Guid.NewGuid():N}");
    private readonly Dictionary<string, FileInfo> files = new(StringComparer.Ordinal);
    private readonly LinkedList<string> recent = new();

    internal sealed record Plan(string Key, ExportOptions Options, EditSequence Sequence);

    public static Plan Describe(EditSequence sequence, int divisor = 1)
    {
        var options = EditRenderer.PreviewOptions(sequence, divisor);
        bool soloAddedAudio = sequence.HasSoloedAddedAudio;
        var pieces = ImmutableArray.CreateBuilder<EditSegment>();
        foreach (var segment in sequence.Segments)
        {
            bool solo = segment.Tracks.Any(t => !t.IsDetached && t.Solo);
            var audible = segment.Tracks.Where(t => !soloAddedAudio && !t.IsDetached && !t.Muted && (!solo || t.Solo) && t.Gain > 0)
                .OrderBy(t => t.StreamIndex).Select(t => new TrackMix(t.StreamIndex, t.Gain)).ToImmutableArray();
            var normalized = segment with { Tracks = audible, Effects = segment.Effects with { AspectLocked = true },
                VideoEffects = [.. segment.VideoEffects.Where(effect => effect.Enabled)] };
            if (pieces.Count > 0 && pieces[^1] is { } previous && previous.Source.Path == segment.Source.Path &&
                previous.Out == segment.In && previous.Effects == normalized.Effects && previous.Tracks.SequenceEqual(audible) &&
                previous.VideoEffects.SequenceEqual(normalized.VideoEffects))
                pieces[^1] = previous with { Out = segment.Out };
            else pieces.Add(normalized);
        }

        var key = new StringBuilder();
        key.AppendLine($"{options.Width}:{options.Height}:{Number(options.FrameRate)}");
        foreach (var piece in pieces)
        {
            var source = piece.Source;
            var mix = string.Join(",", piece.Tracks.Select(track => $"{track.StreamIndex}={Number(track.Gain)}"));
            key.AppendLine($"{Revision(source.Path)}:{source.VideoStreamIndex}:{source.Width}:{source.Height}:" +
                $"{piece.In.Ticks}:{piece.Out.Ticks}:{piece.Effects}:{mix}");
            foreach (var effect in piece.VideoEffects)
                key.AppendLine($"{effect.Kind}:{Number(effect.Amount)}:{Number(effect.Contrast)}:{Number(effect.Saturation)}");
        }
        var elements = sequence.Elements.Where(item => item.Kind != ElementKind.Audio ||
            (!item.AudioMuted && (!soloAddedAudio || item.AudioSolo) && item.Gain > 0)).ToImmutableArray();
        foreach (var item in elements)
        {
            var asset = item.Kind == ElementKind.Text ? item.Value : Revision(item.Value);
            key.AppendLine($"{item.Kind}:{item.Start.Ticks}:{item.Length.Ticks}:{item.SourceOffset.Ticks}:{item.AudioStreamIndex}:" +
                $"{Number(item.X)}:{Number(item.Y)}:{Number(item.Size)}:{Number(item.Gain)}:" +
                $"{Number(item.ScaleX)}:{Number(item.ScaleY)}:{Number(item.Rotation)}:{item.TextStyle ?? CaptionStyle.Default}:{asset.Length}:{asset}");
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
        return new(hash, options, sequence with { Segments = pieces.ToImmutable(), Elements = elements,
            SoloAddedAudio = soloAddedAudio });
    }

    private static string Revision(string path)
    {
        var file = new FileInfo(path);
        return $"{path}:{(file.Exists ? file.Length : -1)}:{file.LastWriteTimeUtc.Ticks}";
    }

    public async Task<string> PrepareAsync(Plan plan, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Find(plan.Key) is string existing) return existing;
        Directory.CreateDirectory(folder);
        string path = Output(plan.Key);
        await renderer.RenderAsync(plan.Sequence, path, plan.Options, progress, token).ConfigureAwait(false);
        Remember(plan.Key, path);
        return path;
    }

    private string Output(string key) => Path.Combine(folder, key + ".mp4");

    public string? Find(string key)
    {
        if (!files.TryGetValue(key, out var file)) return null;
        if (!File.Exists(file.FullName))
        {
            files.Remove(key);
            recent.Remove(key);
            return null;
        }
        recent.Remove(key);
        recent.AddLast(key);
        return file.FullName;
    }

    private void Remember(string key, string path)
    {
        files.Add(key, new FileInfo(path));
        recent.AddLast(key);
    }

    public void Prune(string keep, string? active = null)
    {
        long bytes = files.Values.Sum(file => file.Length);
        foreach (string key in recent.Where(key => key != keep && key != active).ToArray())
        {
            if (files.Count <= 24 && bytes <= CacheBudget) break;
            var entry = files[key];
            bytes -= entry.Length;
            files.Remove(key);
            recent.Remove(key);
            TryDelete(entry.FullName);
        }
    }

    public void Invalidate(string key)
    {
        if (!files.Remove(key, out var file)) return;
        recent.Remove(key);
        TryDelete(file.FullName);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
