using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;

namespace DropSpace.Infrastructure.Lyrics;

public sealed class LocalLrcLyricsProvider(Func<string> getDirectory) : ILyricsProvider
{
    private const int MaximumFiles = 512;
    private const int MaximumEnumeratedFiles = 8_192;
    private static readonly Regex Metadata = new(@"\[(ti|ar|al):([^\]\r\n]*)\]", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    public LyricsProviderKind Kind => LyricsProviderKind.LocalLrc;

    public Task<LyricsDocument> QueryAsync(LyricsQuery query, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        var directory = getDirectory();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return LyricsDocument.Empty;
        LyricsDocument? best = null;
        double bestScore = 0;
        var ambiguous = false;
        var paths = CandidatePaths(directory, query, cancellationToken);
        if (paths.Length == 0) return LyricsDocument.Empty;
        var characters = new char[16 * 1024];
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // StreamReader handles BOM detection. Reuse one character buffer
                // for the scan and only materialize lyrics that qualify for parsing.
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var bytes = stream.Length;
                if (bytes > LyricsParser.MaximumCharacters) continue;
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                    bufferSize: (int)Math.Clamp(bytes, 128, 4096));
                var length = 0;
                while (length <= LyricsParser.MaximumCharacters)
                {
                    if (length == characters.Length)
                        Array.Resize(ref characters, Math.Min(length * 2, LyricsParser.MaximumCharacters + 1));
                    var read = await reader.ReadAsync(characters.AsMemory(length), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    length += read;
                }
                if (length is 0 or > LyricsParser.MaximumCharacters) continue;
                var (title, artist, album) = ReadMetadata(characters.AsSpan(0, length), path);
                var score = LyricsMatcher.Score(query, title, artist, album, 0);
                if (score < bestScore || score < 4) continue;
                try
                {
                    var parsed = LyricsParser.Parse(new string(characters, 0, length), Kind);
                    if (parsed.Lines.Count == 0 || LyricsMatcher.OriginalLanguageConflicts(query, parsed)) continue;
                    var document = parsed.Bind(query, title, artist, album, 0, score, path);
                    if (score == bestScore && best?.Match is { } leader)
                    {
                        if (LyricsMatcher.ConflictingCandidates(query, leader, document.Match!)) ambiguous = true;
                        continue;
                    }
                    ambiguous = false;
                    bestScore = score;
                    best = document;
                }
                catch (Exception exception) when (exception is InvalidDataException or XmlException or FormatException) { }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return ambiguous ? new LyricsDocument([], Kind) { BodyQuality = LyricsBodyQuality.Ambiguous } : best ?? LyricsDocument.Empty;
    }, cancellationToken);

    private static (string Title, string Artist, string Album) ReadMetadata(ReadOnlySpan<char> text, string path)
    {
        // LRC permits tags anywhere in the file. Later tags override earlier
        // ones, including an empty tag that restores the filename fallback.
        ReadOnlySpan<char> title = default, artist = default, album = default;
        foreach (var match in Metadata.EnumerateMatches(text))
        {
            var key = text.Slice(match.Index + 1, 2);
            var value = text.Slice(match.Index + 4, match.Length - 5);
            if (key.Equals("ti", StringComparison.OrdinalIgnoreCase)) title = value;
            else if (key.Equals("ar", StringComparison.OrdinalIgnoreCase)) artist = value;
            else if (key.Equals("al", StringComparison.OrdinalIgnoreCase)) album = value;
        }
        if (!title.IsWhiteSpace() && !artist.IsWhiteSpace())
            return (title.ToString(), artist.ToString(), album.ToString());

        var name = Path.GetFileNameWithoutExtension(path);
        var split = TrySplitFileName(name, out var fileArtist, out var fileTitle);
        return (title.IsWhiteSpace() ? split ? fileTitle : name : title.ToString(),
            artist.IsWhiteSpace() && split ? fileArtist : artist.ToString(), album.ToString());
    }

    private static string[] CandidatePaths(string directory, LyricsQuery query, CancellationToken token)
    {
        var title = LyricsMatcher.NormalizeTitle(query.Title);
        var exact = new List<string>();
        var named = new List<(int Index, string Path)>();
        var others = new List<(int Index, string Path)>();
        try
        {
            var paths = Directory.EnumerateFiles(directory, "*.lrc", new EnumerationOptions
            { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint });
            var index = 0;
            foreach (var path in paths.Take(MaximumEnumeratedFiles))
            {
                token.ThrowIfCancellationRequested();
                index++;
                var name = Path.GetFileNameWithoutExtension(path);
                var normalized = LyricsMatcher.NormalizeTitle(name);
                if (normalized == title)
                {
                    exact.Add(path);
                    if (exact.Count == MaximumFiles) break;
                }
                else if (named.Count < MaximumFiles && title.Length > 0 && normalized.EndsWith(title, StringComparison.Ordinal) &&
                    TrySplitFileName(name, out _, out var fileTitle) && LyricsMatcher.NormalizeTitle(fileTitle) == title)
                    named.Add((index, path));
                else if (others.Count < MaximumFiles) others.Add((index, path));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }

        // Reserve room for "Artist - Title.lrc" even outside the first 512
        // entries. Keep the existing tie order within the selected candidates.
        return exact.Concat(named.Concat(others).Take(MaximumFiles - exact.Count)
            .OrderBy(entry => entry.Index).Select(entry => entry.Path)).ToArray();
    }

    private static bool TrySplitFileName(string value, out string artist, out string title)
    {
        var separator = value.IndexOf(" - ", StringComparison.Ordinal);
        if (separator <= 0 || separator >= value.Length - 3) { artist = title = string.Empty; return false; }
        artist = value[..separator].Trim(); title = value[(separator + 3)..].Trim();
        return artist.Length > 0 && title.Length > 0;
    }
}
