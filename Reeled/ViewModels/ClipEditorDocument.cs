using System.Collections.Immutable;
using Reeled.Models;
using Reeled.Models.Editing;

namespace Reeled.ViewModels;

internal sealed class ClipEditorDocument
{
    private sealed record State(EditSequence Sequence, int Selection, TimeSpan Position);
    private readonly Stack<State> undo = new();
    private readonly Stack<State> redo = new();
    private State state = new(new EditSequence([]), -1, TimeSpan.Zero);
    private EditSequence? durationSequence;
    private TimeSpan duration;

    public EditSequence Sequence => state.Sequence;
    public int Selection => state.Selection;
    public TimeSpan Position => state.Position;
    public TimeSpan Duration
    {
        get
        {
            if (!ReferenceEquals(durationSequence, Sequence))
            {
                durationSequence = Sequence;
                duration = Sequence.Duration;
            }
            return duration;
        }
    }
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public EditSegment? Selected => Selection < 0 ? null : Sequence.Segments[Selection];
    public TimeSpan StartOf(int index) => TimeSpan.FromTicks(Sequence.Segments.Take(index).Sum(s => s.Duration.Ticks));

    public void Seek(TimeSpan time)
    {
        var position = TimeSpan.FromTicks(Math.Clamp(time.Ticks, 0, Duration.Ticks));
        if (state.Position != position) state = state with { Position = position };
    }

    public int At(TimeSpan time)
    {
        var end = TimeSpan.Zero;
        for (int i = 0; i < Sequence.Segments.Length; i++)
        {
            end += Sequence.Segments[i].Duration;
            if (time < end) return i;
        }
        return time == Duration && time == end ? Sequence.Segments.Length - 1 : -1;
    }

    public void Select(int index)
    {
        if (index >= -1 && index < Sequence.Segments.Length && index != Selection)
            state = state with { Selection = index };
    }

    private void Commit(ImmutableArray<EditSegment> segments, int selected, TimeSpan position) =>
        Commit(Sequence with { Segments = segments }, selected, position);

    private void Commit(EditSequence sequence, int selected, TimeSpan position)
    {
        undo.Push(state);
        redo.Clear();
        state = new(sequence, selected, position);
        Seek(position);
    }

    public void Load(EditSequence sequence)
    {
        undo.Clear();
        redo.Clear();
        state = new(sequence, sequence.Segments.IsEmpty ? -1 : 0, TimeSpan.Zero);
    }

    public void SetProjectSettings(EditCanvas canvas, ExportContainer format)
    {
        if (Sequence.Canvas != canvas || Sequence.OutputFormat != format)
            Commit(Sequence with { Canvas = canvas, OutputFormat = format }, Selection, Position);
    }

    public void SetTimelineLength(TimeSpan? length)
    {
        if (Sequence.TimelineLength != length)
            Commit(Sequence with { TimelineLength = length }, Selection, Position);
    }

    public void SetPlayback(double speed, bool interpolate, bool preservePitch)
    {
        if (Selected is not { } segment) return;
        var updated = segment with { PlaybackRate = speed, InterpolateFrames = interpolate, PreservePitch = preservePitch,
            Keyframes = MotionKeyframes.Retime(segment.Keyframes, TimeSpan.Zero, segment.PlaybackRate / speed) };
        if (updated != segment) Commit(Sequence.Segments.SetItem(Selection, updated), Selection, Position);
    }

    public void SetVideoEffects(ImmutableArray<ClipEffect> effects)
    {
        if (Selected is { } segment && !segment.VideoEffects.SequenceEqual(effects))
            Commit(Sequence.Segments.SetItem(Selection, segment with { VideoEffects = effects }), Selection, Position);
    }

    public void SetEffects(VideoAdjustment effects)
    {
        if (Selected is { } current && current.Effects != effects)
            Commit(Sequence.Segments.SetItem(Selection, current with { Effects = effects }), Selection, Position);
    }

    public void PutSegment(int index, EditSegment updated)
    {
        if (index >= 0 && index < Sequence.Segments.Length && Sequence.Segments[index] != updated)
            Commit(Sequence.Segments.SetItem(index, updated), Selection, Position);
    }

    public void PutElement(EditElement element)
    {
        var old = Sequence.Elements.FirstOrDefault(item => item.Id == element.Id);
        if (old == element) return;
        var items = old == null ? Sequence.Elements.Add(element) : Sequence.Elements.Replace(old, element);
        Commit(Sequence with { Elements = items }, Selection, Position);
    }

    public void RemoveElement(Guid id)
    {
        var old = Sequence.Elements.FirstOrDefault(item => item.Id == id);
        if (old != null) Commit(Sequence with { Elements = Sequence.Elements.Remove(old) }, Selection, Position);
    }

    public void MoveVisualLayer(Guid id, bool toFront)
    {
        var layers = Sequence.Elements;
        var item = layers.FirstOrDefault(layer => layer.Id == id && layer.Kind != ElementKind.Audio);
        if (item == null) return;
        int current = layers.IndexOf(item);
        var target = toFront ? layers.Last(layer => layer.Kind != ElementKind.Audio) : layers.First(layer => layer.Kind != ElementKind.Audio);
        var updated = item with { BehindVideo = !toFront };
        if (updated != item || item != target)
            Commit(Sequence with { Elements = layers.RemoveAt(current).Insert(layers.IndexOf(target), updated) }, Selection, Position);
    }

    public bool MoveElementLayer(Guid id, int delta)
    {
        var item = Sequence.Elements.FirstOrDefault(item => item.Id == id);
        if (item == null || delta == 0) return false;
        bool audio = item.Kind == ElementKind.Audio;
        // A null slot represents the main video track. Crossing it changes the render order as well.
        var order = audio ? Sequence.Elements.Where(item => item.Kind == ElementKind.Audio).Cast<EditElement?>().ToList() :
            [.. Sequence.Elements.Where(item => item.Kind != ElementKind.Audio && !item.BehindVideo).Reverse(), null,
             .. Sequence.Elements.Where(item => item.Kind != ElementKind.Audio && item.BehindVideo).Reverse()];
        int index = order.IndexOf(item);
        int target = Math.Clamp(index + delta, 0, order.Count - 1);
        if (target == index) return false;
        order.RemoveAt(index);
        order.Insert(target, item);

        int main = order.IndexOf(null);
        var replacement = audio ? order.OfType<EditElement>().ToArray() : order.Select((layer, i) =>
            layer == null ? null : layer with { BehindVideo = i > main }).OfType<EditElement>().Reverse().ToArray();
        int next = 0;
        Commit(Sequence with { Elements = [.. Sequence.Elements.Select(existing =>
            (existing.Kind == ElementKind.Audio) == audio ? replacement[next++] : existing)] }, Selection, Position);
        return true;
    }

    public EditElement EmbeddedAudio(int segmentIndex, int trackIndex)
    {
        var segment = Sequence.Segments[segmentIndex];
        var mix = segment.Tracks[trackIndex];
        bool audible = !mix.Muted && (mix.Solo || !segment.Tracks.Any(track => !track.IsDetached && track.Solo));
        return new(Guid.NewGuid(), ElementKind.Audio, segment.Source.Path, StartOf(segmentIndex), segment.Duration,
            Gain: mix.Gain)
        {
            AudioMuted = !audible,
            LayerEffects = mix.AudioEffects,
            PlaybackRate = segment.PlaybackRate,
            PreservePitch = segment.PreservePitch,
            SourceOffset = segment.In,
            AudioStreamIndex = mix.StreamIndex,
            AudioSourceDuration = segment.Source.Duration
        };
    }

    public bool DetachAudio(int segmentIndex, int trackIndex, EditElement edited)
    {
        var segment = Sequence.Segments[segmentIndex];
        var mix = segment.Tracks[trackIndex];
        if (mix.IsDetached || edited.Kind != ElementKind.Audio || edited.AudioStreamIndex != mix.StreamIndex ||
            edited.Value != segment.Source.Path) return false;

        var tracks = segment.Tracks.SetItem(trackIndex, mix with { IsDetached = true, Solo = false });
        // Preserve the mix when the last soloed stream leaves the linked clip.
        if (mix.Solo && !tracks.Any(track => !track.IsDetached && track.Solo))
            tracks = tracks.Select(track => track with { Muted = true }).ToImmutableArray();
        Commit(Sequence with { Segments = Sequence.Segments.SetItem(segmentIndex, segment with { Tracks = tracks }),
            Elements = Sequence.Elements.Add(edited) }, -1, Position);
        return true;
    }

    public void Append(IEnumerable<EditSegment> incoming)
    {
        var added = incoming.ToImmutableArray();
        if (!added.IsEmpty)
            Commit(Sequence.Segments.AddRange(added), Sequence.Segments.Length, Sequence.VideoDuration);
    }

    public bool Split()
    {
        int i = At(Position);
        if (i < 0) return false;
        var segment = Sequence.Segments[i];
        var cut = segment.SourceAt(Position - StartOf(i));
        if (cut <= segment.In || cut >= segment.Out) return false;
        var at = (cut - segment.In) / segment.PlaybackRate;
        var segments = Sequence.Segments.SetItem(i, segment with { Out = cut,
                Keyframes = MotionKeyframes.ForRange(segment.Keyframes, TimeSpan.Zero, at) })
            .Insert(i + 1, segment with { In = cut,
                Keyframes = MotionKeyframes.Retime(MotionKeyframes.ForRange(segment.Keyframes, at, segment.Duration), at) });
        Commit(segments, i + 1, Position);
        return true;
    }

    public bool Trim(TimeSpan start, TimeSpan end)
    {
        if (Selected is not { } s || start < TimeSpan.Zero || end > s.Source.Duration || end <= start ||
            (s.In == start && s.Out == end)) return false;
        var offset = StartOf(Selection);
        var updated = s with { In = start, Out = end, Keyframes = MotionKeyframes.Retime(s.Keyframes, (start - s.In) / s.PlaybackRate) };
        var position = Position >= offset + s.Duration ? Position + updated.Duration - s.Duration :
            Position < offset ? Position : offset + TimeSpan.FromTicks(Math.Clamp(
                ((s.SourceAt(Position - offset) - start) / s.PlaybackRate).Ticks, 0, updated.Duration.Ticks));
        Commit(Sequence.Segments.SetItem(Selection, updated), Selection, position);
        return true;
    }

    public void Remove()
    {
        if (Selected == null) return;
        var segments = Sequence.Segments.RemoveAt(Selection);
        Commit(segments, Math.Min(Selection, segments.Length - 1), StartOf(Selection));
    }

    public void RemoveMediaPart(int? audioTrack)
    {
        if (Selected is not { } segment) return;
        if (audioTrack is int track)
        {
            var mix = segment.Tracks[track];
            var tracks = segment.Tracks.SetItem(track, mix with { IsDetached = true, Solo = false });
            if (mix.Solo && !tracks.Any(item => !item.IsDetached && item.Solo))
                tracks = [.. tracks.Select(item => item with { Muted = true })];
            segment = segment with { Tracks = tracks };
        }
        else segment = segment with { VideoRemoved = true };

        if (segment.VideoRemoved && segment.Tracks.All(track => track.IsDetached)) Remove();
        else Commit(Sequence.Segments.SetItem(Selection, segment), Selection, Position);
    }

    public void Move(int delta)
    {
        if (Selected is not { } s) return;
        int target = Selection + delta;
        if (target < 0 || target >= Sequence.Segments.Length) return;
        var segments = Sequence.Segments.RemoveAt(Selection).Insert(target, s);
        var start = TimeSpan.FromTicks(segments.Take(target).Sum(segment => segment.Duration.Ticks));
        Commit(segments, target, start);
    }

    public void Mix(int index, TrackMix mix)
    {
        if (Selected is not { } s || s.Tracks[index] == mix) return;
        Commit(Sequence.Segments.SetItem(Selection, s with { Tracks = s.Tracks.SetItem(index, mix) }), Selection, Position);
    }

    public void Undo()
    {
        if (!undo.TryPop(out var previous)) return;
        redo.Push(state);
        state = previous;
    }

    public void Redo()
    {
        if (!redo.TryPop(out var next)) return;
        undo.Push(state);
        state = next;
    }

    // Bookmarks belong to the original file. Intersect each occurrence with its
    // source interval, then translate into sequence time without changing the library.
    public IEnumerable<(ClipBookmark Bookmark, TimeSpan Start, TimeSpan End)> Moments(
        Func<string, IEnumerable<ClipBookmark>> bookmarks)
    {
        var offset = TimeSpan.Zero;
        foreach (var segment in Sequence.Segments)
        {
            foreach (var bm in bookmarks(segment.Source.Path))
            {
                var start = bm.Timestamp > segment.In ? bm.Timestamp : segment.In;
                var end = bm.IsRange && bm.EndTimestamp is { } until ? until : bm.Timestamp;
                if (end > segment.Out) end = segment.Out;
                if (bm.IsRange ? end <= start : bm.Timestamp < segment.In || bm.Timestamp >= segment.Out) continue;
                yield return (bm, offset + (start - segment.In) / segment.PlaybackRate,
                    offset + (end - segment.In) / segment.PlaybackRate);
            }
            offset += segment.Duration;
        }
    }
}
