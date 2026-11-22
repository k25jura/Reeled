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

    public EditSequence Sequence => state.Sequence;
    public int Selection => state.Selection;
    public TimeSpan Position => state.Position;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public EditSegment? Selected => Selection < 0 ? null : Sequence.Segments[Selection];
    public TimeSpan StartOf(int index) => TimeSpan.FromTicks(Sequence.Segments.Take(index).Sum(s => s.Duration.Ticks));

    public void Seek(TimeSpan time) => state = state with
    {
        Position = TimeSpan.FromTicks(Math.Clamp(time.Ticks, 0, Sequence.Duration.Ticks))
    };

    public int At(TimeSpan time)
    {
        var end = TimeSpan.Zero;
        for (int i = 0; i < Sequence.Segments.Length; i++)
        {
            end += Sequence.Segments[i].Duration;
            if (time < end) return i;
        }
        return Sequence.Segments.Length - 1;
    }

    public void Select(int index)
    {
        if (index >= 0 && index < Sequence.Segments.Length)
            state = state with { Selection = index };
    }

    private void Commit(ImmutableArray<EditSegment> segments, int selected, TimeSpan position)
    {
        undo.Push(state);
        redo.Clear();
        state = new(new EditSequence(segments), selected, position);
        Seek(position);
    }

    public void Append(IEnumerable<EditSegment> incoming)
    {
        var added = incoming.ToImmutableArray();
        if (!added.IsEmpty)
            Commit(Sequence.Segments.AddRange(added), Sequence.Segments.Length, Sequence.Duration);
    }

    public bool Split()
    {
        int i = At(Position);
        if (i < 0) return false;
        var segment = Sequence.Segments[i];
        var cut = segment.In + Position - StartOf(i);
        if (cut <= segment.In || cut >= segment.Out) return false;
        var segments = Sequence.Segments.SetItem(i, segment with { Out = cut })
            .Insert(i + 1, segment with { In = cut });
        Commit(segments, i + 1, Position);
        return true;
    }

    public bool Trim(TimeSpan start, TimeSpan end)
    {
        if (Selected is not { } s || start < TimeSpan.Zero || end > s.Source.Duration || end <= start ||
            (s.In == start && s.Out == end)) return false;
        var offset = StartOf(Selection);
        var position = Position >= offset + s.Duration ? Position + end - start - s.Duration :
            Position < offset ? Position : offset + TimeSpan.FromTicks(Math.Clamp((Position - offset + s.In - start).Ticks, 0, (end - start).Ticks));
        Commit(Sequence.Segments.SetItem(Selection, s with { In = start, Out = end }), Selection, position);
        return true;
    }

    public void Remove()
    {
        if (Selected == null) return;
        var segments = Sequence.Segments.RemoveAt(Selection);
        Commit(segments, Math.Min(Selection, segments.Length - 1), StartOf(Selection));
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
                yield return (bm, offset + start - segment.In, offset + end - segment.In);
            }
            offset += segment.Duration;
        }
    }
}
