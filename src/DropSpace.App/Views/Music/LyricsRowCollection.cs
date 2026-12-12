using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;

namespace DropSpace.App.Views.Music;

internal readonly record struct LyricsRowOptions(LyricsTranslationTarget Target, bool Enabled,
    bool SecondaryLyrics, bool ShowAiLabel, double OriginalSize, double TranslationSize)
{
    public static LyricsRowOptions From(AppSettings settings)
    {
        var lyrics = settings.Lyrics;
        return new(settings.LyricsTranslationTarget, lyrics.Enabled, lyrics.SecondaryLyrics,
            lyrics.ShowAiLyricsLabel, lyrics.OriginalFontSize, lyrics.TranslationFontSize);
    }
}

/// <summary>Keeps visual rows at stable original-line indices across progressive translations.</summary>
internal sealed class LyricsRowCollection<TRow>(int maximumRows, Func<LyricsLine, TRow> create,
    Action<TRow, LyricsLine> update) where TRow : class
{
    private readonly List<Entry> _rows = [];
    private IReadOnlyList<LyricsLine>? _lines;
    private string _trackIdentity = string.Empty;
    private LyricsRowOptions _options;
    private int _firstLine;
    public int Count => _rows.Count;
    public TRow this[int index] => _rows[index].Row;

    // A changed translation/origin/word frame does not change original-line identity.
    internal static bool SameOriginal(LyricsLine left, LyricsLine right) =>
        left.Start == right.Start && left.End == right.End && left.Text == right.Text;

    public bool Update(IReadOnlyList<LyricsLine> lines, string trackIdentity, LyricsRowOptions options, int firstLine = 0)
    {
        var trackChanged = !string.Equals(_trackIdentity, trackIdentity, StringComparison.Ordinal);
        var optionsChanged = _options != options;
        var pageChanged = _firstLine != firstLine;
        _firstLine = firstLine;
        if (!trackChanged && !pageChanged && !optionsChanged && ReferenceEquals(_lines, lines)) return false;
        if (trackChanged || pageChanged) _rows.Clear();
        var count = Math.Min(maximumRows, lines.Count - firstLine);
        var structureChanged = trackChanged || pageChanged || count != _rows.Count;
        if (_rows.Count > count) _rows.RemoveRange(count, _rows.Count - count);
        for (var index = 0; index < count; index++)
        {
            var line = lines[firstLine + index];
            if (index >= _rows.Count)
            {
                _rows.Add(new(line, create(line)));
                structureChanged = true;
            }
            else
            {
                var entry = _rows[index];
                if (!optionsChanged && ReferenceEquals(entry.Line, line)) continue;
                if (!SameOriginal(entry.Line, line))
                {
                    _rows[index] = new(line, create(line));
                    structureChanged = true;
                }
                else
                {
                    // An equivalent replacement needs no text or style work,
                    // but retain the latest source record for subsequent frames.
                    if (optionsChanged || !Equals(entry.Line, line)) update(entry.Row, line);
                    entry.Line = line;
                }
            }
        }
        _lines = lines;
        _trackIdentity = trackIdentity;
        _options = options;
        return structureChanged;
    }

    private sealed class Entry(LyricsLine line, TRow row)
    {
        public LyricsLine Line { get; set; } = line;
        public TRow Row { get; } = row;
    }
}
