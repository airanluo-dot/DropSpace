using System.Runtime.CompilerServices;

namespace DropSpace.Core.Lyrics;

// All displays use the same sequence of foreground cues, including when an earlier
// singer resumes after an overlapping line. Index once per immutable list, then binary-search.
internal sealed class LyricsPlaybackTimeline
{
    private static readonly ConditionalWeakTable<IReadOnlyList<LyricsLine>, LyricsPlaybackTimeline> Cache = new();
    private readonly List<Cue> _cues = [];
    private int _lastCue;
    internal readonly record struct Cue(TimeSpan Start, int Active, int Anchor, int Next);

    internal static LyricsPlaybackTimeline For(IReadOnlyList<LyricsLine> lines) =>
        Cache.GetValue(lines, static list => new(list));

    // The caller has verified the full ordered text, timing, role and word
    // references. Cues contain indices only, never the old display strings.
    internal static void ShareIfPrepared(IReadOnlyList<LyricsLine> source, IReadOnlyList<LyricsLine> display)
    {
        if (!ReferenceEquals(source, display) && Cache.TryGetValue(source, out var timeline))
            Cache.TryAdd(display, timeline);
    }

    private LyricsPlaybackTimeline(IReadOnlyList<LyricsLine> lines)
    {
        if (TryBuildSequential(lines, out var hasBacking)) return;

        var edges = new List<(TimeSpan At, int Index, bool Begins, bool Vocal)>(lines.Count * 2);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            edges.Add((line.Start, i, true, false));
            if (line.End > line.Start) edges.Add((line.End, i, false, false));
            if (hasBacking) AppendVocalEdges(edges, line, i);
        }
        edges.Sort();
        var main = new SortedSet<int>();
        var backing = new SortedSet<int>();
        var singingMain = new SortedSet<int>();
        var singingBacking = new SortedSet<int>();
        var vocalCounts = hasBacking ? new int[lines.Count] : [];
        var active = -1;
        var anchor = -1;
        for (var i = 0; i < edges.Count;)
        {
            var at = edges[i].At;
            do
            {
                var edge = edges[i++];
                var background = lines[edge.Index].IsBackground;
                if (edge.Vocal)
                {
                    var singing = background ? singingBacking : singingMain;
                    vocalCounts[edge.Index] += edge.Begins ? 1 : -1;
                    if (vocalCounts[edge.Index] > 0) singing.Add(edge.Index); else singing.Remove(edge.Index);
                }
                else
                {
                    var voices = background ? backing : main;
                    if (edge.Begins) voices.Add(edge.Index); else voices.Remove(edge.Index);
                }
            } while (i < edges.Count && edges[i].At == at);
            // At identical starts the last eligible row wins. A backing vocal takes
            // the foreground when the lead is between words or has finished singing.
            var foreground = singingMain.Count > 0 ? singingMain.Max : singingBacking.Count > 0 ? singingBacking.Max
                : main.Count > 0 ? main.Max : backing.Count > 0 ? backing.Max : -1;
            if (foreground == active) continue;
            active = foreground;
            if (active >= 0) anchor = active;
            _cues.Add(new(at, active, anchor, -1));
        }

        var next = -1;
        for (var i = _cues.Count - 1; i >= 0; i--)
        {
            var cue = _cues[i];
            _cues[i] = cue with { Next = next };
            if (cue.Active >= 0) next = cue.Active;
        }
    }

    private static void AppendVocalEdges(List<(TimeSpan At, int Index, bool Begins, bool Vocal)> edges,
        LyricsLine line, int i)
    {
        // A line remains on display between words. When another voice is singing
        // during that gap, distinguish the vocal intervals from the enclosing line.
        if (line.Words.Count == 0)
        {
            edges.Add((line.Start, i, true, true));
            if (line.End > line.Start) edges.Add((line.End, i, false, true));
            return;
        }
        // The voice stays active across contiguous or overlapping words.
        // Combine those intervals before sorting. Disordered fragments can
        // still overlap a previously emitted interval, so keep vocalCounts.
        var vocalStart = TimeSpan.Zero;
        var vocalEnd = TimeSpan.Zero;
        for (var j = 0; j < line.Words.Count; j++)
        {
            var word = line.Words[j];
            var start = word.Start > line.Start ? word.Start : line.Start;
            var end = word.End < line.End ? word.End : line.End;
            if (end <= start) continue;
            if (vocalEnd > vocalStart)
            {
                if (start <= vocalEnd && end >= vocalStart)
                {
                    if (start < vocalStart) vocalStart = start;
                    if (end > vocalEnd) vocalEnd = end;
                    continue;
                }
                edges.Add((vocalStart, i, true, true));
                edges.Add((vocalEnd, i, false, true));
            }
            vocalStart = start;
            vocalEnd = end;
        }
        if (vocalEnd > vocalStart)
        {
            edges.Add((vocalStart, i, true, true));
            edges.Add((vocalEnd, i, false, true));
        }
    }

    private bool TryBuildSequential(IReadOnlyList<LyricsLine> lines, out bool hasBacking)
    {
        // When starts strictly increase and ends never retreat, the next line
        // replaces the previous one for good. With backing vocals this only
        // holds for disjoint rows, since word gaps can change the lead voice.
        hasBacking = false;
        var overlaps = false;
        LyricsLine? previous = null;
        var cueCount = 0;
        var sequential = true;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            hasBacking |= line.IsBackground;
            if (hasBacking && (!sequential || overlaps)) return false;
            if (!sequential || string.IsNullOrWhiteSpace(line.Text)) continue;
            if (line.End <= line.Start || previous is not null &&
                (line.Start <= previous.Start || line.End < previous.End))
            {
                sequential = false;
                continue;
            }
            if (previous is not null)
            {
                overlaps |= line.Start < previous.End;
                if (line.Start > previous.End) cueCount++;
            }
            cueCount++;
            previous = line;
        }
        if (!sequential || (hasBacking && overlaps)) return false;
        if (cueCount == 0) return true;

        _cues.EnsureCapacity(cueCount + 1);
        var current = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            if (current >= 0)
            {
                previous = lines[current];
                _cues.Add(new(previous.Start, current, current, i));
                // A shared boundary or an overlap goes directly to the next row.
                if (previous.End < line.Start) _cues.Add(new(previous.End, -1, current, i));
            }
            current = i;
        }
        var last = lines[current];
        _cues.Add(new(last.Start, current, current, -1));
        _cues.Add(new(last.End, -1, current, -1));
        return true;
    }

    internal Cue At(TimeSpan time)
    {
        var low = 0;
        var high = _cues.Count;
        if (high == 0) return new(TimeSpan.Zero, -1, -1, -1);
        // Highlighting, preview and waiting text usually query the same
        // interval. The shared cursor is only a hint: check both bounds,
        // including after a seek or a read by another surface.
        var index = Volatile.Read(ref _lastCue);
        var last = _cues[index];
        if (last.Start <= time)
        {
            low = index + 1;
            if (low == high || time < _cues[low].Start) return last;
        }
        else high = index;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_cues[middle].Start <= time) low = middle + 1; else high = middle;
        }
        if (low > 0)
        {
            Volatile.Write(ref _lastCue, low - 1);
            return _cues[low - 1];
        }
        // Pre-roll previews the first foreground row and its successor.
        return new(TimeSpan.Zero, -1, _cues[0].Active, _cues[0].Next);
    }
}
