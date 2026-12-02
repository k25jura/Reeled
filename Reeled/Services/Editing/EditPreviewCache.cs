using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

/// <summary>Window-local playback files, shared by successive preview streams.</summary>
internal sealed class EditPreviewCache(EditRenderer renderer) : IAsyncDisposable
{
    private const long CacheBudget = 512L * 1024 * 1024;
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"reeled-editor-{Guid.NewGuid():N}");
    private readonly Dictionary<string, FileInfo> files = new(StringComparer.Ordinal);
    private readonly LinkedList<string> recent = new();
    private readonly SemaphoreSlim renderGate = new(1);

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
                .OrderBy(t => t.StreamIndex).Select(t => new TrackMix(t.StreamIndex, t.Gain)
                    { AudioEffects = [.. t.AudioEffects.Where(effect => effect.Enabled)] }).ToImmutableArray();
            var normalized = segment with { Tracks = audible, Effects = segment.Effects with { AspectLocked = true },
                VideoEffects = [.. segment.VideoEffects.Where(effect => effect.Enabled)] };
            if (pieces.Count > 0 && pieces[^1] is { } previous && segment.Keyframes.IsEmpty && previous.Keyframes.IsEmpty &&
                previous.Appearance == normalized.Appearance && previous.Source.Path == segment.Source.Path &&
                previous.Out == segment.In && previous.Effects == normalized.Effects && SameMix(previous.Tracks, audible) &&
                previous.VideoRemoved == normalized.VideoRemoved && previous.PlaybackRate == normalized.PlaybackRate &&
                previous.PreservePitch == normalized.PreservePitch && previous.InterpolateFrames == normalized.InterpolateFrames &&
                previous.VideoEffects.SequenceEqual(normalized.VideoEffects))
                pieces[^1] = previous with { Out = segment.Out };
            else pieces.Add(normalized);
        }

        var key = new StringBuilder();
        key.AppendLine($"{options.Width}:{options.Height}:{Number(options.FrameRate)}:{sequence.Duration.Ticks}:{sequence.PreviewPreroll.Ticks}");
        foreach (var piece in pieces)
        {
            var source = piece.Source;
            var mix = string.Join(",", piece.Tracks.Select(track =>
                $"{track.StreamIndex}={Number(track.Gain)}:{EffectSignature(track.AudioEffects)}"));
            key.AppendLine($"{Revision(source.Path)}:{source.VideoStreamIndex}:{source.Width}:{source.Height}:" +
                $"{piece.In.Ticks}:{piece.Out.Ticks}:{piece.VideoRemoved}:{Number(piece.PlaybackRate)}:" +
                $"{piece.PreservePitch}:{piece.InterpolateFrames}:{piece.Effects}:{mix}");
            key.AppendLine(EffectSignature(piece.VideoEffects));
            key.AppendLine(MotionSignature(piece.Appearance, piece.Keyframes, piece.MotionOffset));
        }
        var elements = sequence.Elements.Where(item => item.Kind != ElementKind.Audio ||
            (!item.AudioMuted && (!soloAddedAudio || item.AudioSolo) && item.Gain > 0)).ToImmutableArray();
        foreach (var item in elements)
        {
            var asset = item.Kind == ElementKind.Text ? item.Value : Revision(item.Value);
            key.AppendLine($"{item.Kind}:{item.Start.Ticks}:{item.Length.Ticks}:{item.SourceOffset.Ticks}:{item.AudioStreamIndex}:" +
                $"{Number(item.X)}:{Number(item.Y)}:{Number(item.Size)}:{Number(item.Gain)}:" +
                $"{Number(item.ScaleX)}:{Number(item.ScaleY)}:{Number(item.Rotation)}:{item.TextStyle ?? CaptionStyle.Default}:" +
                $"{item.VisualMedia?.VideoStreamIndex}:{Number(item.PlaybackRate)}:{item.InterpolateFrames}:{item.PreservePitch}:{item.BehindVideo}:{item.FlipX}:{item.FlipY}:" +
                $"{EffectSignature(item.LayerEffects)}:{asset.Length}:{asset}");
            key.AppendLine(MotionSignature(item.Appearance, item.Keyframes, item.MotionOffset));
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
        return new(hash, options, sequence with { Segments = pieces.ToImmutable(), Elements = elements,
            SoloAddedAudio = soloAddedAudio });
    }

    private static bool SameMix(ImmutableArray<TrackMix> left, ImmutableArray<TrackMix> right) => left.Length == right.Length &&
        left.Zip(right).All(pair => pair.First.StreamIndex == pair.Second.StreamIndex && pair.First.Gain == pair.Second.Gain &&
            pair.First.AudioEffects.SequenceEqual(pair.Second.AudioEffects));

    private static string MotionSignature(LayerAppearance appearance, ImmutableArray<MotionKeyframe> keys, TimeSpan offset) =>
        $"{System.Text.Json.JsonSerializer.Serialize(appearance)}:{(keys.IsEmpty ? "" : $"{offset.Ticks}:{string.Join("|", keys)}")}";

    private static string EffectSignature(IEnumerable<ClipEffect> effects) => string.Join(";", effects.Where(effect => effect.Enabled)
        .Select(effect => $"{effect.Kind}:{Number(effect.Amount)}:{Number(effect.Contrast)}:{Number(effect.Saturation)}:{effect.ExpandBounds}"));

    private static string Revision(string path)
    {
        var file = new FileInfo(path);
        return $"{path}:{(file.Exists ? file.Length : -1)}:{file.LastWriteTimeUtc.Ticks}";
    }

    public async Task<PreviewSamples> LoadAsync(Plan plan, CancellationToken token)
    {
        await renderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Find(plan.Key) is string existing)
            {
                try { return await ReadAsync(existing).ConfigureAwait(false); }
                catch (IOException) { Invalidate(plan.Key); }
                catch (InvalidDataException) { Invalidate(plan.Key); }
            }
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, plan.Key + ".avi");
            await renderer.RenderPreviewBufferAsync(plan.Sequence, path, plan.Options, token).ConfigureAwait(false);
            files.Add(plan.Key, new FileInfo(path));
            recent.AddLast(plan.Key);
            Prune(plan.Key);
            try { return await ReadAsync(path).ConfigureAwait(false); }
            catch (InvalidDataException) { Invalidate(plan.Key); throw; }
        }
        finally { renderGate.Release(); }

        async Task<PreviewSamples> ReadAsync(string path) =>
            new(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false), plan.Sequence.Duration - plan.Sequence.PreviewPreroll);
    }

    private string? Find(string key)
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

    private void Prune(string keep)
    {
        long bytes = files.Values.Sum(file => file.Length);
        foreach (string key in recent.Where(key => key != keep).ToArray())
        {
            if (files.Count <= 24 && bytes <= CacheBudget) break;
            var entry = files[key];
            bytes -= entry.Length;
            files.Remove(key);
            recent.Remove(key);
            TryDelete(entry.FullName);
        }
    }

    private void Invalidate(string key)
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

    public async ValueTask DisposeAsync()
    {
        await renderGate.WaitAsync().ConfigureAwait(false);
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { renderGate.Release(); }
    }
}
