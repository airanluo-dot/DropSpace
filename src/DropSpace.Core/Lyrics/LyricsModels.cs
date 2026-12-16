using System.Runtime.CompilerServices;
using DropSpace.Core.Media;
using DropSpace.Core.Models;

namespace DropSpace.Core.Lyrics;

public sealed record LyricsQuery(
    string Title,
    string Artist,
    string Album,
    TimeSpan Duration,
    string TrackIdentity = "",
    string AlbumArtist = "")
{
    public string? PreferredTranslationLanguage { get; init; }
    public bool BypassProviderResponseCache { get; init; }
    public bool CollectSelectionCandidates { get; init; }
    public string? CombinedAppleCredit { get; private init; }

    public static LyricsQuery FromSession(MediaSessionSnapshot session)
    {
        var query = new LyricsQuery(session.TrackTitle, session.Artist, session.AlbumTitle,
            session.Timeline.Duration, session.LyricsCacheIdentity, session.AlbumArtist);
        // Apple Music on Windows repeats its display subtitle in both credit fields.
        // Only this layout establishes an album when the structured album is missing.
        const string separator = " — ";
        if (!MediaProcessIdentityPolicy.IsAppleMusic(session.SourceAppUserModelId) ||
            !string.IsNullOrEmpty(session.AlbumTitle) || session.Artist != session.AlbumArtist)
            return query;
        var split = session.Artist.IndexOf(separator, StringComparison.Ordinal);
        if (split <= 0 || split != session.Artist.LastIndexOf(separator, StringComparison.Ordinal)) return query;
        var artist = session.Artist[..split].Trim();
        var album = session.Artist[(split + separator.Length)..].Trim();
        return artist.Length == 0 || album.Length == 0 ? query : query with
        {
            Artist = artist, AlbumArtist = artist, Album = album, CombinedAppleCredit = session.Artist,
        };
    }

    // AlbumArtist often describes a compilation or the lead performer, rather
    // than this recording's complete vocal credits. It supplies missing SMTC
    // metadata; it cannot replace credits that are already present.
    // Each candidate on the same search sees the same immutable credits. Key by
    // query instance so a record copy with new title/artist cannot inherit them.
    private static readonly ConditionalWeakTable<LyricsQuery, IReadOnlyList<string>> Credits = new();
    public IReadOnlyList<string> ArtistCandidates => Credits.GetValue(this, static query =>
    {
        var candidates = LyricsMatcher.ExpandRecordingArtistCandidates(query.Title,
            string.IsNullOrWhiteSpace(query.Artist) ? query.AlbumArtist : query.Artist);
        return candidates is List<string> list ? list.AsReadOnly() :
            Array.AsReadOnly(candidates as string[] ?? candidates.ToArray());
    });

    public bool HasDisambiguatingMetadata => ArtistCandidates.Count > 0 ||
        !string.IsNullOrWhiteSpace(Album) || Duration > TimeSpan.Zero;
}
public enum LyricsQueryStatus
{
    Disabled,
    Loading,
    Found,
    NotFound,
    Failed,
    Ambiguous,
}
public sealed record LyricsQueryResult(LyricsDocument Document, LyricsQueryStatus Status,
    bool TranslationLookupIncomplete = false)
{
    public LyricsCandidateSnapshot SelectionCandidates { get; init; } = LyricsCandidateSnapshot.Empty;
    public IReadOnlyList<LyricsProviderKind> AmbiguitySources { get; init; } = [];
}
public sealed record LyricsMatchInfo(
    string Title,
    string Artist,
    string Album,
    double DurationSeconds,
    double Score,
    string? CandidateId = null,
    string TrackIdentity = "")
{
    // Complete credit projections asserted by this recording's source artist records.
    // They are not global aliases and never alter the raw canonical Artist field.
    public IReadOnlyList<string> ArtistAliases { get; init; } = [];
    public string CanonicalTitle { get; init; } = string.Empty;
    public IReadOnlyList<string> TitleAliases { get; init; } = [];
}
public enum LyricsLineTranslationState { Pending, Translated, Skipped, Failed }
public sealed record LyricsWord(string Text, TimeSpan Start, TimeSpan End);
public sealed record LyricsProviderTranslation(string Text, string? Language, bool? LanguageIsExplicit);
public sealed record LyricsLine(TimeSpan Start, TimeSpan End, string Text, string? Secondary, IReadOnlyList<LyricsWord> Words)
{
    public bool IsBackground { get; init; }
    public LyricsProviderTranslation? OriginalProviderTranslation { get; init; }
    public string? SourceLanguage { get; init; }
    public LyricsTranslationOrigin TranslationOrigin { get; init; }
    public string? TranslationLanguage { get; init; }
    // null is legacy/unspecified provenance, false is inferred and must be
    // re-evaluated by the current policy, true is the provider's explicit tag.
    public bool? TranslationLanguageIsExplicit { get; init; }
    // Current admitted source projection, set only after host output validation.
    public string? LocalAiAdmissionKey { get; init; }
    public LyricsLineTranslationState TranslationState { get; init; }
    public string? TranslationReason { get; init; }
}
public sealed record LyricsDocument(IReadOnlyList<LyricsLine> Lines, LyricsProviderKind Provider, LyricsMatchInfo? Match = null)
{
    // Session-only. Persistent source caches must re-enter the current model/rules.
    [System.Text.Json.Serialization.JsonIgnore]
    public LyricsWholeTrackAdmission? TranslationAdmission { get; init; }
    public int TimingRevision { get; init; }
    public bool? DeclaresSynchronizedTiming { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSynchronizedTiming => DeclaresSynchronizedTiming ??
        (Lines.Count > 1 || Lines.Count == 1 && (Lines[0].Start > TimeSpan.Zero || Lines[0].Words.Count > 0));
    // Provider parser revision, persisted so previously dropped translations can be refreshed once.
    public int ProviderDataRevision { get; init; }
    public bool SourceSearchIncomplete { get; init; }
    public LyricsBodyQuality BodyQuality { get; init; } = Lines.Count == 0 ? LyricsBodyQuality.NoLyrics : LyricsBodyQuality.Usable;
    public static LyricsDocument Empty { get; } = new([], LyricsProviderKind.LocalLrc);

    public LyricsDocument Bind(LyricsQuery query, string title, string artist, string album, double durationSeconds,
        double score, string? candidateId = null)
    {
        var lines = Lines;
        // Plain-text providers are represented as one unbounded line because they carry no
        // timestamps. When the media session supplies a duration, cap that line to the current
        // track so it cannot remain visible forever after playback has ended.
        if (!HasSynchronizedTiming && query.Duration > TimeSpan.Zero && lines.Count == 1 &&
            lines[0].Start == TimeSpan.Zero && lines[0].End >= TimeSpan.FromHours(24))
        {
            var end = query.Duration;
            lines = [lines[0] with
            {
                End = end,
                Words = lines[0].Words.Select(word => word with { End = end }).Where(word => end > word.Start).ToArray(),
            }];
        }

        return this with
        {
            Lines = lines,
            Match = new(title, artist, album, durationSeconds, score, candidateId, query.TrackIdentity),
        };
    }
}
public sealed record LyricsHighlightFrame(LyricsLine? Line, int WordIndex, double WordProgress, long Revision)
{
    public static LyricsHighlightFrame Empty { get; } = new(null, -1, 0, 0);
}
public interface ILyricsProvider
{
    LyricsProviderKind Kind { get; }
    Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken);
}

// Providers that search multiple candidates can expose a usable original before
// looking for a translated alternative. The service owns the shared time budget.
public interface IProgressiveLyricsProvider : ILyricsProvider
{
    Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken,
        Action<LyricsDocument> reportCandidate);
}

public sealed class LyricsTimelineEngine
{
    private sealed record WordOrder(bool IsSequential);
    private static readonly ConditionalWeakTable<IReadOnlyList<LyricsWord>, WordOrder> WordOrders = new();
    private LyricsHighlightFrame _last = LyricsHighlightFrame.Empty;

    public LyricsHighlightFrame GetFrame(LyricsDocument document, TimeSpan position, int delayMilliseconds) =>
        GetFrame(document, position, delayMilliseconds, out _);

    public LyricsHighlightFrame GetFrame(LyricsDocument document, TimeSpan position, int delayMilliseconds, out int lineIndex)
    {
        var time = position + TimeSpan.FromMilliseconds(Math.Clamp(delayMilliseconds, -30_000, 30_000));
        var cue = LyricsPlaybackTimeline.For(document.Lines).At(time);
        lineIndex = cue.Active;
        if (lineIndex < 0) return Highlight(null, -1, 0);
        var line = document.Lines[lineIndex];
        var indexToHighlight = FindWord(line.Words, time);
        if (indexToHighlight < 0) return Highlight(line, -1, 0);
        var highlighted = line.Words[indexToHighlight];
        var duration = highlighted.End - highlighted.Start;
        var progress = duration > TimeSpan.Zero ? (time - highlighted.Start).Ticks / (double)duration.Ticks : 1;
        return Highlight(line, indexToHighlight, Math.Clamp(progress, 0, 1));
    }

    private LyricsHighlightFrame Highlight(LyricsLine? line, int word, double progress)
    {
        // Position drives waiting dots and scrolling separately. Do not invalidate
        // the highlight on every frame of a gap, a pause or a line-only LRC.
        var last = _last;
        if (ReferenceEquals(line, last.Line) && word == last.WordIndex && progress == last.WordProgress) return last;
        return _last = new(line, word, progress, last.Revision + 1);
    }

    private static WordOrder InspectOrder(IReadOnlyList<LyricsWord> words)
    {
        for (var i = 1; i < words.Count; i++)
        {
            var previous = words[i - 1];
            if (words[i].Start < previous.Start || words[i].Start < previous.End) return new(false);
        }
        return new(true);
    }

    private static int FindWord(IReadOnlyList<LyricsWord> words, TimeSpan time)
    {
        // A gap holds the last word. Only a sequential, non-overlapping row
        // can use the last start at or before the clock unconditionally.
        var count = words.Count;
        if (count >= 32 && WordOrders.GetValue(words, InspectOrder).IsSequential)
        {
            var low = 0;
            var high = count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (words[middle].Start <= time) low = middle + 1;
                else high = middle;
            }
            return low - 1;
        }
        var activeWord = -1;
        var previousWord = -1;
        var activeStart = TimeSpan.MinValue;
        var previousStart = TimeSpan.MinValue;
        for (var index = 0; index < count; index++)
        {
            var word = words[index];
            // Word indices are display order. Older cached TTML can contain backing
            // words appended after later lead words, and authored word intervals may overlap.
            if (word.Start > time) continue;
            if (word.Start >= previousStart)
            {
                previousWord = index;
                previousStart = word.Start;
            }
            if (time < word.End && word.Start >= activeStart)
            {
                activeWord = index;
                activeStart = word.Start;
            }
        }
        return activeWord < 0 ? previousWord : activeWord;
    }
}
