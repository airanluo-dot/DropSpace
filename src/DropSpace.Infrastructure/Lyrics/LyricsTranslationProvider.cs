using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;

namespace DropSpace.Infrastructure.Lyrics;

// One provider instance belongs to one song request. Admission, cache lifetime,
// cancellation and publication remain with the existing coordinator and host.
public interface ILyricsTranslationProvider
{
    Task<LyricsTranslationResult?> ReadCacheAsync(LyricsQuery query, LyricsDocument source, string target, CancellationToken token);
    Task<LyricsTranslationResult> TranslateAsync(LyricsQuery query, LyricsDocument source, string target,
        long generation, LyricsTranslationProgressContext? progress, CancellationToken token);
}

public sealed class BuiltInTranslationProvider(string modelId, IAiLyricsPackageResolver resolver,
    IAiLyricsBackend backend) : ILyricsTranslationProvider
{
    public Task<LyricsTranslationResult?> ReadCacheAsync(LyricsQuery query, LyricsDocument source, string target, CancellationToken token) =>
        backend.TryGetCachedResultAsync(modelId, query, source, target, token);

    public async Task<LyricsTranslationResult> TranslateAsync(LyricsQuery query, LyricsDocument source, string target,
        long generation, LyricsTranslationProgressContext? progress, CancellationToken token)
    {
        var package = await resolver.ResolveAsync(modelId, query, source, target, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (progress?.IsCurrent == false) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        if (package is null || !StringComparer.Ordinal.Equals(package.BackendId, backend.Id))
            return new(LyricsLanguagePolicy.FailPending(source, "model-or-runtime-not-ready"), LyricsTranslationOutcome.NoUsefulTranslation);
        package = package with { CacheGeneration = generation };
        return progress is null
            ? await backend.TranslateAsync(package, query, source, target, token).ConfigureAwait(false)
            : await backend.TranslateAsync(package, query, source, target, token, progress).ConfigureAwait(false);
    }
}

public sealed class ConnectedTranslationProvider(TranslationAccess access, ChatTranslationClient client,
    PlainHyLyricsCoordinator coordinator) : ILyricsTranslationProvider
{
    public Task<LyricsTranslationResult?> ReadCacheAsync(LyricsQuery query, LyricsDocument source, string target, CancellationToken token) =>
        coordinator.TryGetCachedAsync(query, source, target, access.Connection.InferenceIdentity(target), token);

    public Task<LyricsTranslationResult> TranslateAsync(LyricsQuery query, LyricsDocument source, string target,
        long generation, LyricsTranslationProgressContext? progress, CancellationToken token) =>
        coordinator.TranslateWithBudgetAsync(query, source, target, access.Connection.InferenceIdentity(target), generation,
            null, token, TimeSpan.FromSeconds(PlainHyLyricsProtocol.WholeSongSeconds), progress, this);

    internal int WindowSize => access.Connection.BatchSize * access.Connection.Concurrency;

    internal async Task<IReadOnlyList<string>> TranslateRowsAsync(IReadOnlyList<string[]> segments,
        IReadOnlyList<int> ids, string target, string identity, PlainLyricsSegmentMemo memo, CancellationToken token)
    {
        // Deduplicate only identical requests (including any context), even when
        // the refrain occurs multiple times within one concurrently sent window.
        var rows = new List<PlainLyricsSegmentMemo.Key[]>(ids.Count);
        var accepted = new Dictionary<PlainLyricsSegmentMemo.Key, string>();
        var requested = new Dictionary<PlainLyricsSegmentMemo.Key, TranslationUnit>();
        foreach (var id in ids)
        {
            var previous = new List<string>();
            for (var i = id - 1; i >= 0 && previous.Count < access.Connection.ContextLines; i--)
            {
                if (segments[i].Length == 0 || id - i > access.Connection.ContextLines) break;
                var line = string.Join(" ", segments[i]);
                if (line.Length > 512) break;
                previous.Add(line);
            }
            previous.Reverse();
            var keys = new PlainLyricsSegmentMemo.Key[segments[id].Length];
            for (var part = 0; part < segments[id].Length; part++)
            {
                var unit = new TranslationUnit(segments[id][part], previous);
                var key = PlainLyricsSegmentMemo.CreateKey(JsonSerializer.Serialize(unit), target, identity);
                keys[part] = key;
                if (memo.TryGet(key, out var text)) accepted[key] = text;
                else requested.TryAdd(key, unit);
            }
            rows.Add(keys);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        foreach (var group in requested.Chunk(access.Connection.BatchSize).Chunk(access.Connection.Concurrency))
        {
            token.ThrowIfCancellationRequested();
            // Validate the entire group before returning anything to the row
            // mapper. A malformed reply cannot shift later timestamps.
            var translated = await Task.WhenAll(group.Select(async batch =>
            {
                try
                {
                    return await client.TranslateAsync(access, batch.Select(p => p.Value).ToArray(), target, stop.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    throw;
                }
            })).ConfigureAwait(false);
            for (var batch = 0; batch < group.Length; batch++)
            {
                for (var item = 0; item < group[batch].Length; item++)
                {
                    var (key, unit) = group[batch][item];
                    var text = translated[batch][item];
                    if (!LyricsTranslationOutput.IsValidTranslationText(text))
                        throw new TranslationServiceException(TranslationFailure.InvalidResponse);
                    accepted.Add(key, text);
                    memo.Remember(key, unit.Text, text);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return rows.Select(row => string.Join(" ", row.Select(key => accepted[key]))).ToArray();
    }
}
