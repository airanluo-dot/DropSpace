using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Music;

internal readonly record struct LyricsRowOptions(LyricsTranslationTarget Target, bool Enabled,
    bool SecondaryLyrics, bool ShowAiLabel, double OriginalSize, double TranslationSize)
{
    public TimeSpan SeekDuration { get; init; }
    public int SeekDelay { get; init; }

    public static LyricsRowOptions From(AppSettings settings)
    {
        var lyrics = settings.Lyrics;
        return new(settings.LyricsTranslationTarget, lyrics.Enabled, lyrics.SecondaryLyrics,
            lyrics.ShowAiLyricsLabel, lyrics.OriginalFontSize, lyrics.TranslationFontSize);
    }
}

/// <summary>Realize native controls only for visible lyrics and the WinUI scroll buffer.</summary>
internal sealed class LyricsRowCollection<TRow> where TRow : FrameworkElement
{
    private readonly Action<int, TRow, LyricsLine> _update;
    private IReadOnlyList<LyricsLine> _lines = [];
    private long _trackRevision = -1;
    private LyricsRowOptions _options;
    private bool _layoutDirty;

    public LyricsRowCollection(string template, double spacing, Func<StackPanel, TRow> prepare,
        Action<int, TRow, LyricsLine> update, Action<TRow>? recycle = null)
    {
        _update = update;
        View = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = spacing },
            ItemTemplate = (DataTemplate)Application.Current.Resources[template],
        };
        View.ElementPrepared += (_, args) =>
        {
            var slot = (StackPanel)args.Element;
            var row = prepare(slot);
            slot.Tag = args.Index;
            Realized[args.Index] = row;
            _update(args.Index, row, _lines[args.Index]);
        };
        View.ElementClearing += (_, args) =>
        {
            if (args.Element is StackPanel { Tag: int index } && Realized.Remove(index, out var row))
                recycle?.Invoke(row);
        };
    }

    public ItemsRepeater View { get; }
    public Dictionary<int, TRow> Realized { get; } = [];
    public int Count => _lines.Count;
    public TRow? this[int index] => Realized.GetValueOrDefault(index);

    public bool Update(IReadOnlyList<LyricsLine> lines, long trackRevision, LyricsRowOptions options)
    {
        var replace = _trackRevision != trackRevision || _options != options;
        var previous = _lines;
        if (!replace && ReferenceEquals(previous, lines)) return false;
        _trackRevision = trackRevision;
        _options = options;
        _lines = lines;
        if (lines.Count != previous.Count)
        {
            // The repeater owns indices, never an obsolete translation or recording.
            View.ItemsSource = lines.Count == 0 ? null : Enumerable.Range(0, lines.Count).ToList();
            _layoutDirty = true;
            return true;
        }
        var changed = false;
        foreach (var (index, row) in Realized)
        {
            if (!replace && Equals(previous[index], lines[index])) continue;
            _update(index, row, lines[index]);
            changed = true;
        }
        _layoutDirty |= changed;
        return changed;
    }

    // A seek can jump beyond the realized range. Establish a new WinUI
    // anchor without scrolling a parent viewer or moving keyboard focus.
    public TRow? ArrangeAt(int index)
    {
        if (index < 0 || index >= _lines.Count) return null;
        if (this[index] is not { } row)
            View.GetOrCreateElement(index);
        else if (!_layoutDirty && row.ActualHeight > 0)
            return row;
        View.UpdateLayout();
        _layoutDirty = false;
        return this[index];
    }
}
