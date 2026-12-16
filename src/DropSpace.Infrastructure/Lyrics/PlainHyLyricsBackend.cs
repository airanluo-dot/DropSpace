using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;

namespace DropSpace.Infrastructure.Lyrics;

/// <summary>Observable plaintext boundary; production uses LlamaCompletionRunner's native ownership path.</summary>
public interface IPlainLyricsRunner : IDisposable
{
    Task<string> RunPlainAsync(string executablePath, string modelPath, string prompt, string stagingDirectory,
        CancellationToken cancellationToken, string verifiedModelSha256);
    Task DrainCleanupAsync(CancellationToken token);
}

/// <summary>The sole shipping Beta profile. Legacy weights are never silently used by this resolver.</summary>
public sealed class PlainHyLyricsPackageResolver(AiModelPackageService models, AiLyricsRuntimePackage runtime,
    CudaLyricsRuntimePackage? cuda = null)
    : IAiLyricsPackageResolver
{
    private readonly PersistentPlainLyricsRunner? _resident;

    public PlainHyLyricsPackageResolver(AiModelPackageService models, AiLyricsRuntimePackage runtime,
        CudaLyricsRuntimePackage? cuda, PersistentPlainLyricsRunner resident) : this(models, runtime, cuda) =>
        _resident = resident;

    public async Task<AiLyricsResolvedPackage?> ResolveAsync(string selectionId, LyricsQuery query,
        LyricsDocument source, string targetLanguage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var descriptor = AiLyricsModelCatalog.FindRunnable(selectionId);
        if (descriptor is null) return null;
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        if (LyricsLanguagePolicy.EligibleIndices(source, targetLanguage).Length == 0) return null;
        if (_resident is { VerifiesModelFile: true })
        {
            var path = models.GetResidentCandidate(descriptor, token);
            if (path is null) return null;
            _resident.CheckColdCpuMemory(descriptor);
            // The already running worker owns a verified, locked file. On a
            // cold start it verifies the file before launch. No completion CLI.
            return new(PlainHyLyricsBackend.BackendId, PlainHyRuntimeIdentity.For(runtime, cuda, descriptor.Sha256),
                path, string.Empty, null, ModelId: descriptor.Id) { VerifyAtResidentStartup = true };
        }
        Action<AiLyricsModelDescriptor>? check = _resident is null ? null : _resident.CheckColdCpuMemory;
        var model = await models.GetInstalledPathAsync(selectionId, token, check).ConfigureAwait(false);
        if (model is null) return null;
        var executable = await runtime.EnsureExecutableAsync(token).ConfigureAwait(false);
        return new(PlainHyLyricsBackend.BackendId, PlainHyRuntimeIdentity.For(runtime, cuda, descriptor.Sha256),
            model, executable, null, ModelId: descriptor.Id, VerifiedModelSha256: descriptor.Sha256);
    }
}

/// <summary>Host-mapped progressive translation after the versioned whole-track admission.
/// Copied output remains neutral; source/provider vetoes precede cache and inference.</summary>
public sealed class PlainHyLyricsCoordinator(AiLyricsCache cache)
{
    private readonly object _memoGate = new();
    private readonly Dictionary<string, (long Generation, DateTimeOffset Until)> _noUseful = new(StringComparer.Ordinal);

    public async Task<LyricsTranslationResult?> TryGetCachedAsync(LyricsQuery query, LyricsDocument source,
        string targetLanguage, string identity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        source = LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(source, targetLanguage);
        source = LyricsLanguagePolicy.MarkTranslationStates(source, targetLanguage);
        var indices = LyricsLanguagePolicy.EligibleIndices(source, targetLanguage);
        if (indices.Length == 0) return null;
        var generation = cache.Generation;
        var key = PlainHyLyricsProtocol.CacheKey(query, source, targetLanguage, identity);
        return await TryGetPreparedAsync(source, indices, targetLanguage, key, generation, token).ConfigureAwait(false);
    }

    private async Task<LyricsTranslationResult?> TryGetPreparedAsync(LyricsDocument source, int[] indices,
        string targetLanguage, string key, long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsNoUseful(key, generation))
        {
            PlainLyricsMetrics.Count(PlainLyricsMetrics.Event.NeutralHit);
            token.ThrowIfCancellationRequested();
            return cache.Generation == generation ? new(source, LyricsTranslationOutcome.NoUsefulTranslation) { FromCache = true } : null;
        }
        var saved = await cache.ReadAsync(key, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (cache.Generation != generation || saved is null ||
            !TryApplyEligibleOutput(saved, source, indices, targetLanguage, out var result)) return null;
        if (LyricsTranslationOutput.HasUsefulLocalTranslation(result, targetLanguage))
        {
            PlainLyricsMetrics.Count(PlainLyricsMetrics.Event.SongHit);
            token.ThrowIfCancellationRequested();
            return cache.Generation == generation ? new(result, LyricsTranslationOutcome.Translated) { FromCache = true } : null;
        }
        RememberNoUseful(key, generation);
        return new(source, LyricsTranslationOutcome.NoUsefulTranslation) { FromCache = true };
    }

    public Task<LyricsTranslationResult> TranslateAsync(LyricsQuery query, LyricsDocument source,
        string targetLanguage, string identity, long generation, Func<string, CancellationToken, Task<string>> infer,
        CancellationToken token, LyricsTranslationProgressContext? progress = null) =>
        TranslateWithBudgetAsync(query, source, targetLanguage, identity, generation,
            infer, token, TimeSpan.FromSeconds(PlainHyLyricsProtocol.WholeSongSeconds), progress);

    internal async Task<LyricsTranslationResult> TranslateWithBudgetAsync(LyricsQuery query, LyricsDocument source,
        string targetLanguage, string identity, long generation, Func<string, CancellationToken, Task<string>>? infer,
        CancellationToken token, TimeSpan songBudget, LyricsTranslationProgressContext? progress = null,
        ConnectedTranslationProvider? service = null)
    {
        using var measured = PlainLyricsMetrics.Measure(PlainLyricsMetrics.Stage.Song);
        try
        {
            var result = await TranslateSongAsync(query, source, targetLanguage, identity, generation,
                infer, token, songBudget, progress, service).ConfigureAwait(false);
            measured.Complete(result.Outcome switch
            {
                LyricsTranslationOutcome.Translated => PlainLyricsMetrics.Outcome.Success,
                LyricsTranslationOutcome.NoUsefulTranslation => PlainLyricsMetrics.Outcome.NoUseful,
                _ => PlainLyricsMetrics.Outcome.Failed,
            });
            // Metric listeners are synchronous and may trigger application invalidation. Retire
            // the timing scope before the final cancellation/generation/request check as well.
            measured.Dispose();
            token.ThrowIfCancellationRequested();
            return cache.AllowsExecution(generation) && progress?.IsCurrent != false ? result
                : new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        }
        catch (OperationCanceledException) { measured.Complete(PlainLyricsMetrics.Outcome.Cancelled); throw; }
    }

    private async Task<LyricsTranslationResult> TranslateSongAsync(LyricsQuery query, LyricsDocument source,
        string targetLanguage, string identity, long generation, Func<string, CancellationToken, Task<string>>? infer,
        CancellationToken token, TimeSpan songBudget, LyricsTranslationProgressContext? progress,
        ConnectedTranslationProvider? service)
    {
        var started = Stopwatch.GetTimestamp();
        var firstUseful = false;
        if (songBudget <= TimeSpan.Zero || songBudget > TimeSpan.FromSeconds(PlainHyLyricsProtocol.WholeSongSeconds))
            throw new ArgumentOutOfRangeException(nameof(songBudget));
        if (service is null) ArgumentNullException.ThrowIfNull(infer);
        token.ThrowIfCancellationRequested();
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        source = LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(source, targetLanguage);
        source = LyricsLanguagePolicy.MarkTranslationStates(source, targetLanguage);
        var executionGeneration = cache.ExecutionGeneration;
        if (!cache.AllowsExecution(generation) || progress?.IsCurrent == false)
            return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        var indices = LyricsLanguagePolicy.EligibleIndices(source, targetLanguage);
        if (indices.Length == 0) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        var key = PlainHyLyricsProtocol.CacheKey(query, source, targetLanguage, identity);
        var cached = await TryGetPreparedAsync(source, indices, targetLanguage, key, cache.Generation, token).ConfigureAwait(false);
        if (cache.ExecutionGeneration != executionGeneration || progress?.IsCurrent == false) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        if (cached is not null)
        {
            if (cached.Outcome == LyricsTranslationOutcome.Translated)
                PlainLyricsMetrics.Record(PlainLyricsMetrics.Stage.FirstUseful, started, PlainLyricsMetrics.Outcome.Success);
            return cached;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(songBudget);
        var result = source;
        var segments = LyricsLanguagePolicy.EligibleSegments(source, targetLanguage);
        var outputs = new Dictionary<int, string>(indices.Length);
        var acceptedSegments = new PlainLyricsSegmentMemo();
        var ready = service is null ? null : new Queue<(int Id, string Text)>();
        var pending = indices.Where(id => source.Lines[id].TranslationState != LyricsLineTranslationState.Translated).ToHashSet();
        foreach (var id in indices.Where(id => !pending.Contains(id))) outputs[id] = source.Lines[id].Secondary!;
        LyricsRequestTrace.Active?.Write("ai-line-admission", new { policy = LyricsLanguagePolicy.Version,
            admission = source.TranslationAdmission,
            lines = source.Lines.Select((line, id) => new { id, line.TranslationState, line.TranslationReason }) });
        var finished = 0;
        bool IsCurrent() => Volatile.Read(ref finished) == 0 && !budget.IsCancellationRequested &&
            cache.ExecutionGeneration == executionGeneration && (progress?.IsCurrent ?? true);
        var publisher = progress?.WithFence(generation, IsCurrent);
        LyricsTranslationResult Failed(string reason, LyricsTranslationOutcome outcome = LyricsTranslationOutcome.Failed)
        {
            result = result with { Lines = result.Lines.Select((line, id) => pending.Contains(id)
                ? line with { TranslationState = LyricsLineTranslationState.Failed, TranslationReason = reason } : line).ToArray() };
            LyricsRequestTrace.Active?.Write("ai-line-failure", new { reason, ids = pending.Order().ToArray() });
            return new(result, outcome);
        }
        try
        {
            while (pending.Count > 0)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (!IsCurrent()) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
                // Re-read after each inference: a seek reprioritizes only remaining IDs, without
                // restarting the request, losing earlier IDs or generating duplicate translations.
                int id;
                string output;
                if (service is not null)
                {
                    if (ready!.Count == 0)
                    {
                        var remaining = new HashSet<int>(pending);
                        var ids = new List<int>(service.WindowSize);
                        var position = progress?.Position ?? TimeSpan.MinValue;
                        while (ids.Count < service.WindowSize && remaining.Count > 0)
                        {
                            var nextId = NextLine(source, remaining, position);
                            ids.Add(nextId);
                            remaining.Remove(nextId);
                        }
                        var window = await service.TranslateRowsAsync(segments, ids, targetLanguage, identity,
                            acceptedSegments, budget.Token).ConfigureAwait(false);
                        for (var i = 0; i < ids.Count; i++) ready.Enqueue((ids[i], window[i]));
                    }
                    (id, output) = ready.Dequeue();
                }
                else
                {
                    id = NextLine(source, pending, progress?.Position ?? TimeSpan.MinValue);
                    var segmentOutputs = new List<string>();
                    foreach (var segment in segments[id])
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        if (!IsCurrent()) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
                        var prompt = PlainHyLyricsProtocol.BuildPrompt(segment, targetLanguage);
                        var segmentKey = PlainLyricsSegmentMemo.CreateKey(prompt, targetLanguage, identity);
                        string segmentOutput;
                        if (acceptedSegments.TryGet(segmentKey, out var reused))
                        {
                            segmentOutput = reused;
                            PlainLyricsMetrics.Count(PlainLyricsMetrics.Event.SegmentHit);
                        }
                        else
                        {
                            using var call = PlainLyricsMetrics.Measure(PlainLyricsMetrics.Stage.Infer);
                            try
                            {
                                segmentOutput = await infer!(prompt, budget.Token).ConfigureAwait(false);
                                call.Complete();
                            }
                            catch (OperationCanceledException) { call.Complete(PlainLyricsMetrics.Outcome.Cancelled); throw; }
                        }
                        budget.Token.ThrowIfCancellationRequested();
                        if (!IsCurrent()) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
                        if (!PlainHyLyricsProtocol.IsCompleteLine(segmentOutput)) return Failed("invalid-worker-output");
                        segmentOutputs.Add(segmentOutput.Trim());
                        // Independent segment admission permits reuse even within a multi-segment row.
                        // A later row/song failure discards this request-local memo without persistence.
                        acceptedSegments.Remember(segmentKey, segment, segmentOutput.Trim());
                    }
                    output = string.Join(" ", segmentOutputs);
                }
                budget.Token.ThrowIfCancellationRequested();
                if (!IsCurrent()) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
                // Preserve the complete response. Never crop extra lines, explanations or broken output
                // to manufacture a valid lyric. IDs are attached here, never generated by the model.
                if (!PlainHyLyricsProtocol.IsCompleteLine(output)) return Failed("invalid-line-output");
                var json = JsonSerializer.Serialize(new[] { new { id, text = output } });
                if (!TryApplyEligibleOutput(json, result, [id], targetLanguage, out var next))
                    return Failed("host-output-validation");
                // Hits pass host mapping again with this row's ID, timeline and admission key.
                if (!firstUseful && next.Lines[id].TranslationOrigin == LyricsTranslationOrigin.LocalAi)
                {
                    firstUseful = true;
                    PlainLyricsMetrics.Record(PlainLyricsMetrics.Stage.FirstUseful, started, PlainLyricsMetrics.Outcome.Success);
                }
                result = next;
                outputs[id] = output;
                pending.Remove(id);
                if (publisher is not null)
                    await publisher.ReportAsync(result, id, outputs.Count, indices.Length, budget.Token).ConfigureAwait(false);
            }
            budget.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
            // Priority order differs from document order. Validate the entire canonical host-ID
            // sequence again before success or persistence; a partial snapshot is never cacheable.
            var completeJson = JsonSerializer.Serialize(indices.Select(id => new { id, text = outputs[id] }));
            if (!TryApplyEligibleOutput(completeJson, source, indices, targetLanguage, out result))
                return Failed("complete-output-validation");
            if (!LyricsTranslationOutput.HasUsefulLocalTranslation(result, targetLanguage))
            {
                RememberNoUseful(key, generation);
                return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
            }
            if (Encoding.UTF8.GetByteCount(completeJson) <= LyricsTranslationOutput.MaximumOutputBytes)
            {
                try { await cache.WriteAsync(key, completeJson, generation, budget.Token, IsCurrent).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
            budget.Token.ThrowIfCancellationRequested();
            return IsCurrent() ? new(result, LyricsTranslationOutcome.Translated)
                : new(source, LyricsTranslationOutcome.NoUsefulTranslation);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        { return Failed("translation-deadline"); }
        catch (TimeoutException)
        {
            token.ThrowIfCancellationRequested();
            if (cache.ExecutionGeneration != executionGeneration || progress?.IsCurrent == false)
                return new(source, LyricsTranslationOutcome.NoUsefulTranslation);
            // A resident call has its own shorter deadline. Retain completed host-
            // validated rows and native translations; only pending rows fail. The
            // failure returns before the complete-song validation/cache commit.
            return Failed(budget.IsCancellationRequested ? "translation-deadline" : "worker-deadline");
        }
        catch (TranslationServiceException error)
        {
            return Failed("translation-service-" + error.Failure) with { ServiceFailure = error.Failure };
        }
        catch (InferenceResourcesUnavailableException)
        {
            // Admission can fail on a later row when a worker must restart.
            // Keep earlier translations and distinguish this IOException from
            // execution failures before the whole-song failure circuit sees it.
            return Failed("inference-resources-unavailable", LyricsTranslationOutcome.ResourcesUnavailable);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        { return Failed("worker-" + error.GetType().Name); }
        finally { Interlocked.Exchange(ref finished, 1); acceptedSegments.Clear(); }
    }

    private static bool TryApplyEligibleOutput(string json, LyricsDocument source, IReadOnlyList<int> indices,
        string targetLanguage, out LyricsDocument result)
    {
        var segments = LyricsLanguagePolicy.EligibleSegments(source, targetLanguage);
        if (!LyricsTranslationOutput.TryApply(json, source, indices, targetLanguage, out var mapped))
        { result = source; return false; }
        // TryApply has already checked bounds, uniqueness and exact output IDs.
        // An incremental inference usually changes just one occurrence.
        var lines = mapped.Lines.ToArray();
        foreach (var id in indices)
        {
            var line = lines[id];
            if (line.TranslationOrigin == LyricsTranslationOrigin.LocalAi &&
                string.Equals(line.Secondary?.Trim(), string.Join(" ", segments[id]).Trim(), StringComparison.Ordinal))
                line = line with { Secondary = line.OriginalProviderTranslation?.Text,
                    TranslationOrigin = line.OriginalProviderTranslation is null ? LyricsTranslationOrigin.None : LyricsTranslationOrigin.Provider,
                    TranslationLanguage = line.OriginalProviderTranslation?.Language,
                    TranslationLanguageIsExplicit = line.OriginalProviderTranslation?.LanguageIsExplicit,
                    OriginalProviderTranslation = null };
            lines[id] = line with
            {
                LocalAiAdmissionKey = line.TranslationOrigin == LyricsTranslationOrigin.LocalAi
                    ? LyricsLanguagePolicy.LocalAiAdmissionKey(source, id, targetLanguage, segments[id]) : null,
                TranslationState = line.TranslationOrigin == LyricsTranslationOrigin.LocalAi
                    ? LyricsLineTranslationState.Translated : LyricsLineTranslationState.Skipped,
                TranslationReason = line.TranslationOrigin == LyricsTranslationOrigin.LocalAi
                    ? "local-ai-complete" : "copied-source-output",
            };
        }
        result = LyricsLanguagePolicy.WithPresentationLines(mapped, lines);
        return true;
    }

    private static int NextLine(LyricsDocument source, HashSet<int> pending, TimeSpan position)
    {
        // Re-evaluate the playhead after every inference, including seeks.
        // Visit tied starts in ID order, even for unsorted provider metadata.
        var current = -1;
        var best = -1;
        var future = false;
        var bestStart = TimeSpan.MaxValue;
        for (var index = 0; index < source.Lines.Count; index++)
        {
            var start = source.Lines[index].Start;
            var upcoming = start > position;
            if (!upcoming) current = index;
            if (!pending.Contains(index)) continue;
            if (best < 0 || upcoming && !future || upcoming == future && start < bestStart)
            {
                best = index;
                bestStart = start;
                future = upcoming;
            }
        }
        if (current >= 0 && pending.Contains(current) &&
            (source.Lines[current].End <= source.Lines[current].Start || position < source.Lines[current].End)) return current;
        return best;
    }

    private bool IsNoUseful(string key, long generation)
    {
        lock (_memoGate)
        {
            if (_noUseful.TryGetValue(key, out var value) && value.Generation == generation && value.Until > DateTimeOffset.UtcNow) return true;
            _noUseful.Remove(key);
            return false;
        }
    }
    private void RememberNoUseful(string key, long generation)
    {
        lock (_memoGate)
        {
            if (cache.Generation != generation) return;
            if (_noUseful.Count >= 64) _noUseful.Remove(_noUseful.MinBy(x => x.Value.Until).Key);
            _noUseful[key] = (generation, DateTimeOffset.UtcNow.AddMinutes(10));
        }
    }
}

public sealed class PlainHyLyricsBackend(PlainHyLyricsCoordinator coordinator, IPlainLyricsRunner runner,
    AiLyricsRuntimePackage runtime, string stagingDirectory, CudaLyricsRuntimePackage? cuda = null) : IAiLyricsBackend
{
    public const string BackendId = "hy-q8-plain-beta-v1";
    public string Id => BackendId;

    public async Task<LyricsTranslationResult?> TryGetCachedResultAsync(string selectionId, LyricsQuery query,
        LyricsDocument source, string targetLanguage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        var model = AiLyricsModelCatalog.FindRunnable(selectionId);
        if (model is null ||
            LyricsLanguagePolicy.EligibleIndices(source, targetLanguage).Length == 0)
            return null;
        string identity;
        try { identity = PlainHyRuntimeIdentity.For(runtime, cuda, model.Sha256); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
        var result = await coordinator.TryGetCachedAsync(query, source, targetLanguage, identity, token).ConfigureAwait(false);
        if (result is not null || !AiLyricsModelCatalog.IsPrevious(model)) return result;
        // Only the identical legacy model can consume Beta 4's manifest-based
        // key. Current profiles are never populated from a different recording,
        // source, target, or weight file.
        var old = PlainHyRuntimeIdentity.Previous(model.Sha256);
        return await coordinator.TryGetCachedAsync(query, source, targetLanguage, old, token).ConfigureAwait(false);
    }

    public Task<LyricsTranslationResult> TranslateAsync(AiLyricsResolvedPackage package, LyricsQuery query,
        LyricsDocument source, string targetLanguage, CancellationToken token) =>
        TranslateAsync(package, query, source, targetLanguage, token, null);

    public Task<LyricsTranslationResult> TranslateAsync(AiLyricsResolvedPackage package, LyricsQuery query,
        LyricsDocument source, string targetLanguage, CancellationToken token, LyricsTranslationProgressContext? progress)
    {
        token.ThrowIfCancellationRequested();
        source = LyricsLanguagePolicy.IdentifyProviderTranslations(source);
        if (LyricsLanguagePolicy.EligibleIndices(source, targetLanguage).Length == 0)
            return Task.FromResult(new LyricsTranslationResult(source, LyricsTranslationOutcome.NoUsefulTranslation));
        // Unannotated legacy packages remain the original 1.8B profile only. New resolutions
        // carry both catalog ID and verified bytes; neither may silently select another model.
        var model = package.ModelId is null && package.VerifiedModelSha256 is null
            ? AiLyricsModelCatalog.ExperimentalPlain : AiLyricsModelCatalog.FindRunnable(package.ModelId ?? string.Empty);
        if (model is null || (package.VerifiedModelSha256 is not null &&
                !string.Equals(package.VerifiedModelSha256, model.Sha256, StringComparison.OrdinalIgnoreCase)) ||
            (package.VerifyAtResidentStartup
                ? runner is not PersistentPlainLyricsRunner { VerifiesModelFile: true } || package.ModelId is null ||
                    package.VerifiedModelSha256 is not null || package.RuntimePath.Length != 0
                : package.ModelId is not null && package.VerifiedModelSha256 is null) ||
            package.BackendId != Id || package.Ct2Route is not null ||
            package.CacheIdentity != PlainHyRuntimeIdentity.For(runtime, cuda, model.Sha256))
            throw new InvalidDataException("Resolved model/runtime does not belong to the plaintext Beta profile.");
        return coordinator.TranslateAsync(query, source, targetLanguage, package.CacheIdentity,
            package.CacheGeneration ?? throw new InvalidDataException("Missing cache generation."),
            (prompt, cancellation) => runner.RunPlainAsync(package.RuntimePath, package.ModelPath, prompt,
                stagingDirectory, cancellation, model.Sha256), token, progress);
    }
    public Task DrainCleanupAsync(CancellationToken token) => runner.DrainCleanupAsync(token);
    public void Dispose() => runner.Dispose();
}

internal static class PlainHyRuntimeIdentity
{
    // Cache identity follows the inference protocol, prompt, sampler and
    // model. Repackaging the same worker or updating an unrelated backend
    // must not evict a complete validated translation.
    private static readonly string ProtocolIdentity = Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            PersistentPlainLyricsRunner.ResidentProfileId + "/" + PersistentPlainLyricsRunner.ProtocolVersion)));

    internal static string For(AiLyricsRuntimePackage runtime, CudaLyricsRuntimePackage? cuda, string modelHash) =>
        PlainHyLyricsProtocol.InferenceIdentity(ProtocolIdentity, modelHash);

    internal static string Previous(string modelHash)
    {
        const string engine = "b492e2f0413449d69e0e37536b941e9e30c2b31c692732a5385ae8c9c6f9deab";
        const string accelerator = "da8742d806541edf452061eec408f645be704445952a93895bc8e9d6a200215a";
        var old = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(engine + ":cuda:" + accelerator)));
        return PlainHyLyricsProtocol.InferenceIdentity(old, modelHash);
    }
}
