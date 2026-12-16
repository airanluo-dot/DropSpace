using System.Reflection;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services.Media;

public enum AiLyricsTranslationState { Ready, Translating, Completed, Unavailable, ResourcesUnavailable }

public sealed record AiLyricsExecutionView(PlainLyricsCurrentExecution? Current,
    PlainLyricsExecutionStatus? Last, PlainLyricsRuntimeFailure? Failure, bool FromCache);

/// <summary>Retains the request/cache fence until the final document reaches its UI dispatcher.</summary>
public sealed class AiLyricsPublication(LyricsDocument document, Func<bool> isCurrent)
{
    public LyricsDocument Document { get; } = document;
    public bool IsCurrent => isCurrent();
}

internal sealed class NativeLyricsResourceChanged(string? modelId) : EventArgs
{
    public bool Affects(LyricsSettings settings) => LyricsReloadPolicy.UsesNativeResource(settings, modelId);
}

/// <summary>Shared translation owner. Offline is the default and service requests need an explicit profile.</summary>
public sealed class AiLyricsService : IDisposable
{
    private readonly AiModelPackageService _models;
    // Native maintenance must never cancel or repeat an external, possibly billed POST.
    private readonly AiLyricsWorkLifetime _connectedWork = new();
    private LyricsSettings? _requestSettings;
    private readonly PlainHyLyricsCoordinator _serviceCoordinator;
    public TranslationProfileStore Profiles { get; }
    public ChatTranslationClient Connections { get; } = new();
    private TranslationFailure _serviceFailure;
    public TranslationFailure ServiceFailure { get { lock (_stateGate) return _serviceFailure; } }
    private LyricsTranslationSource _configuredSource;
    private Guid _configuredProfile;
    private long _settingsRevision;
    private readonly IAiLyricsPackageResolver _packageResolver;
    private readonly IAiLyricsBackend _backend;
    private readonly ILyricsLanguageIdentifier _languageIdentifier;
    private readonly bool _ownsLanguageIdentifier;
    private readonly bool _ownsModels;
    private readonly bool _ownsBackend;
    private readonly AiLyricsCache _cache;
    private readonly AiLyricsWorkLifetime _work;
    private readonly AiLyricsRuntimeOptions _runtimeOptions;
    private readonly CudaLyricsRuntimePackage? _cudaPackage;
    private readonly PersistentPlainLyricsRunner? _residentRunner;
    public bool IsNvidia => CudaDriverAvailability.IsCompatible();
    public string? ActualBackend => _residentRunner?.CurrentExecution?.Backend;
    public AiLyricsExecutionView GetExecutionStatus(LyricsSettings settings)
    {
        var model = AiLyricsModelCatalog.FindSelectable(settings.AiModelId);
        var previous = AiLyricsModelCatalog.PreviousFor(settings.AiModelId);
        bool Matches(string hash, bool gpu, LyricsGpuBackend preference) => settings.Enabled && settings.AiTranslationEnabled &&
            settings.TranslationSource == LyricsTranslationSource.BuiltIn && (model?.Sha256 == hash || previous?.Sha256 == hash) &&
            settings.AiLyricsGpuAccelerationEnabled == gpu && settings.AiLyricsGpuBackend == preference;
        var current = _residentRunner?.CurrentExecution;
        var last = _residentRunner?.LastExecutionStatus;
        var failure = _residentRunner?.LastFailure;
        lock (_stateGate)
            return new(current is not null && Matches(current.ModelSha256, current.GpuEnabled, current.BackendPreference) ? current : null,
                last is not null && Matches(last.ModelSha256, last.GpuEnabled, last.BackendPreference) ? last : null,
                failure is not null && Matches(failure.ModelSha256, failure.GpuEnabled, failure.BackendPreference) ? failure : null,
                _fromCache && settings.Enabled && settings.AiTranslationEnabled && _presentationSettings is { } presented &&
                presented.AiModelId == settings.AiModelId && presented.AiLyricsGpuAccelerationEnabled == settings.AiLyricsGpuAccelerationEnabled &&
                presented.AiLyricsGpuBackend == settings.AiLyricsGpuBackend);
    }

    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private string? _configuredModelId;
    private bool? _configuredEnabled;
    private readonly ILogger<AiLyricsService> _logger;
    private readonly string _applicationRoot;
    private int _cacheMigrationFailed;
    public bool CacheMigrationFailed => Volatile.Read(ref _cacheMigrationFailed) != 0;
    private readonly LyricsInferenceCircuit _circuit = new();
    private readonly object _stateGate = new();
    private long _statusGeneration;
    private AiLyricsTranslationState _state;
    private bool _fromCache;
    private LyricsSettings? _presentationSettings;
    private LyricsWholeTrackAdmission? _sourceAdmission;
    private MediaWorkCancellation? _activeRequest;
    public AiLyricsTranslationState TranslationState { get { lock (_stateGate) return _state; } }

    public AiLyricsService(AppStoragePaths paths, LyricsCache lyricsCache, ILogger<AiLyricsService> logger)
        : this(paths, lyricsCache, logger, null, null, null) { }

    public AiLyricsService(AppStoragePaths paths, LyricsCache lyricsCache, ILogger<AiLyricsService> logger,
        AiModelPackageService? models, IAiLyricsPackageResolver? packageResolver, IAiLyricsBackend? backend,
        AiLyricsRuntimeOptions? runtimeOptions = null, CudaLyricsRuntimePackage? cudaPackage = null,
        PersistentPlainLyricsRunner? residentRunner = null, ILyricsLanguageIdentifier? languageIdentifier = null)
    {
        _cudaPackage = cudaPackage; _residentRunner = residentRunner;
        _ownsLanguageIdentifier = languageIdentifier is null;
        _languageIdentifier = languageIdentifier ?? new FastTextLanguageIdentifier(paths);
        _applicationRoot = paths.Root;
        var root = Path.Combine(paths.Root, "AiLyrics");
        _ownsModels = models is null;
        _models = models ?? new AiModelPackageService(Path.Combine(root, "Models"));
        var runtime = new AiLyricsRuntimePackage(Assembly.GetExecutingAssembly(), Path.Combine(root, "Runtime"));
        _cache = new AiLyricsCache(lyricsCache);
        _serviceCoordinator = new PlainHyLyricsCoordinator(_cache);
        Profiles = new TranslationProfileStore(paths);
        _ownsBackend = backend is null;
        _runtimeOptions = runtimeOptions ?? new AiLyricsRuntimeOptions();
        _backend = backend ?? new PlainHyLyricsBackend(new PlainHyLyricsCoordinator(_cache),
            new PersistentPlainLyricsRunner(runtime, _runtimeOptions), runtime, Path.Combine(root, "Staging"));
        _packageResolver = packageResolver ?? new PlainHyLyricsPackageResolver(_models, runtime);
        _work = new AiLyricsWorkLifetime(_backend.DrainCleanupAsync);
        _logger = logger;
        if (_residentRunner is not null) _residentRunner.ExecutionStatusChanged += OnExecutionStatusChanged;
    }

    private void OnExecutionStatusChanged(object? sender, EventArgs args) => TranslationStateChanged?.Invoke(this, EventArgs.Empty);

    public void ObserveSettingsChange(LyricsSettings previous, LyricsSettings next)
    {
        if (!LyricsReloadPolicy.InferenceChanged(previous, next)) return;
        InvalidateExecutionConfiguration();
        var revision = Interlocked.Increment(ref _settingsRevision);
        if (previous.TranslationSource != next.TranslationSource || !next.AiTranslationEnabled || !next.Enabled)
            _ = RetireChangedRuntimeAsync(next, revision);
    }

    private async Task RetireChangedRuntimeAsync(LyricsSettings settings, long revision)
    {
        try
        {
            // Also retire the resident process when the player is stopped and
            // a later lyric lookup will never arrive to reconfigure it.
            await ConfigureRuntimeAsync(settings, () => Interlocked.Read(ref _settingsRevision) == revision,
                CancellationToken.None, onlyIfConfigured: true).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _logger.LogDebug("Translation runtime retirement ended ({Category}).", error.GetType().Name); }
    }

    private void InvalidateExecutionConfiguration()
    {
        _runtimeOptions.NotifyBackendChanged();
        _residentRunner?.InvalidateExecutionStatus();
        _circuit.Resume();
        InvalidateTranslation();
    }

    private void InvalidateNativeResource(string? modelId)
    {
        if (!TryInvalidateTranslation(() => (_requestSettings ?? _presentationSettings) is not { } current ||
            LyricsReloadPolicy.UsesNativeResource(current, modelId))) return;
        _runtimeOptions.NotifyBackendChanged();
        _residentRunner?.InvalidateExecutionStatus();
        _circuit.Resume();
    }

    public async Task RetryGpuAsync(CancellationToken token)
    {
        InvalidateExecutionConfiguration();
        await _work.MaintainAsync(_ => Task.CompletedTask, token).ConfigureAwait(false);
        // Existing cache stays valid. Only a subsequent uncached request starts inference.
        ModelDownloaded?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? ModelDownloaded;
    public event EventHandler? TranslationStateChanged;
    public bool TranslationPaused => _circuit.IsPaused;
    public long RuntimeExtractionMiB
    {
        get
        {
            var assembly = Assembly.GetExecutingAssembly();
            long total = 0;
            foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith("DropSpace.AiLyricsRuntime.", StringComparison.Ordinal) && name.EndsWith(".exe", StringComparison.Ordinal)))
            { using var stream = assembly.GetManifestResourceStream(name); total += stream?.Length ?? 0; }
            return (total + 1_048_575) / 1_048_576;
        }
    }

    public void ResumeTranslation()
    {
        _circuit.Resume();
        lock (_stateGate) _state = AiLyricsTranslationState.Ready;
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
        // The existing refresh path cancels the old song generation and starts the current one.
        ModelDownloaded?.Invoke(this, EventArgs.Empty);
    }

    public Task<string?> GetInstalledPathAsync(string modelId, CancellationToken token) =>
        _models.GetInstalledPathAsync(modelId, token);

    public async Task DownloadAsync(string modelId, bool consent, IProgress<double>? progress, CancellationToken token, IProgress<DropSpace.Core.Downloads.TrackProgress>? transferProgress = null)
    {
        var model = AiLyricsModelCatalog.FindRunnable(modelId);
        if (model is null || AiLyricsModelCatalog.IsPrevious(model) &&
            await _models.InspectAsync(modelId, token).ConfigureAwait(false) is not { HasArtifacts: true, IsInstalled: false })
            throw new ArgumentException("Only incomplete previous Q8 downloads can be resumed.", nameof(modelId));
        await _models.DownloadAsync(modelId, consent, progress, token, RuntimeExtractionMiB * 1_048_576, transferProgress).ConfigureAwait(false);
        InvalidateNativeResource(modelId);
        ModelDownloaded?.Invoke(this, new NativeLyricsResourceChanged(modelId));
    }

    public bool HasModelArtifacts(string modelId) => _models.HasArtifacts(modelId);

    public Task<DropSpace.Core.Abstractions.DlcPackageInspection> InspectModelAsync(string modelId, CancellationToken token) =>
        _models.InspectAsync(modelId, token);

    public Task DeleteModelAsync(string modelId, CancellationToken token)
    {
        InvalidateNativeResource(modelId);
        return _work.MaintainAsync(cancellation => _models.DeleteAsync(modelId, cancellation), token);
    }

    public Task DownloadCudaComponentsAsync(bool consent, IProgress<double>? progress, CancellationToken token)
    {
        if (_cudaPackage is null) throw new InvalidOperationException("CUDA components are unavailable.");
        return DownloadCoreAsync();
        async Task DownloadCoreAsync()
        {
            // Transfer can coexist with inference. Activation replaces no live worker files.
            await _cudaPackage.DownloadAsync(consent, progress, token).ConfigureAwait(false);
            InvalidateNativeResource(null);
            await _work.MaintainAsync(_ => Task.CompletedTask, token).ConfigureAwait(false);
            ModelDownloaded?.Invoke(this, new NativeLyricsResourceChanged(null));
        }
    }

    public Task DeleteCudaComponentsAsync(CancellationToken token)
    {
        if (_cudaPackage is null) throw new InvalidOperationException("CUDA components are unavailable.");
        InvalidateNativeResource(null);
        return _work.MaintainAsync(_cudaPackage.RemoveAsync, token);
    }

    public Task ClearCacheAsync(CancellationToken token)
    {
        InvalidateTranslation();
        return _connectedWork.MaintainAsync(maintenance => _work.MaintainAsync(async cancellation =>
        {
            await _cache.ClearAsync(cancellation).ConfigureAwait(false);
            await RemoveLegacyCacheAsync(cancellation).ConfigureAwait(false);
        }, maintenance), token);
    }

    /// <summary>Retires queued UI progress synchronously, before cancellation/draining completes.</summary>
    public void InvalidateTranslation() => TryInvalidateTranslation(null);

    private bool TryInvalidateTranslation(Func<bool>? isCurrent)
    {
        MediaWorkCancellation? active;
        lock (_stateGate)
        {
            if (isCurrent is not null && !isCurrent()) return false;
            _statusGeneration++; _state = AiLyricsTranslationState.Ready; _fromCache = false; _serviceFailure = TranslationFailure.None;
            active = _activeRequest;
        }
        active?.Request();
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>A fresh source revision retires every AI publication from the preceding candidate.</summary>
    public void ObserveSource(LyricsDocument document) => TryObserveSource(document, static () => true);

    internal bool TryObserveSource(LyricsDocument document, Func<bool> isCurrent)
    {
        var admission = document.TranslationAdmission is { } prepared &&
            LyricsLanguagePolicy.IsAdmissionCurrent(document, prepared.Target) ? prepared : null;
        MediaWorkCancellation? active;
        lock (_stateGate)
        {
            // The caller's source fence and admission update are atomic with a late native veto.
            if (!isCurrent()) return false;
            if (SameAdmission(_sourceAdmission, admission)) return true;
            _sourceAdmission = admission;
            _statusGeneration++; _state = AiLyricsTranslationState.Ready; _fromCache = false; _serviceFailure = TranslationFailure.None;
            active = _activeRequest;
        }
        active?.Request();
        LyricsRequestTrace.Active?.Write("ai-source-revision", new { document.TranslationAdmission?.Decision,
            document.TranslationAdmission?.Reason, document.TranslationAdmission?.Generation });
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static bool SameAdmission(LyricsWholeTrackAdmission? left, LyricsWholeTrackAdmission? right) =>
        left is not null && right is not null && left.Decision == right.Decision && left.Target == right.Target &&
        left.SourceIdentity == right.SourceIdentity && left.OriginalRevision == right.OriginalRevision &&
        left.TranslationRevision == right.TranslationRevision && left.RuleVersion == right.RuleVersion &&
        left.OriginalPrediction.ModelIdentity == right.OriginalPrediction.ModelIdentity &&
        left.TranslationPrediction?.ModelIdentity == right.TranslationPrediction?.ModelIdentity && left.Generation == right.Generation;

    private bool IsSourceCurrent(LyricsWholeTrackAdmission? admission)
    {
        lock (_stateGate) return SameAdmission(_sourceAdmission, admission);
    }

    public bool IsSourceCurrent(LyricsDocument document) => IsSourceCurrent(document.TranslationAdmission);

    public async Task MigrateCacheAsync(CancellationToken token)
    {
        try { await RemoveLegacyCacheAsync(token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        { _logger.LogDebug("Legacy lyrics cache cleanup needs a retry ({Category}).", exception.GetType().Name); }
    }

    private async Task RemoveLegacyCacheAsync(CancellationToken token)
    {
        try
        {
            await AiLyricsCache.RemoveLegacyAsync(_applicationRoot, token).ConfigureAwait(false);
            Volatile.Write(ref _cacheMigrationFailed, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        { Volatile.Write(ref _cacheMigrationFailed, 1); throw; }
        finally { TranslationStateChanged?.Invoke(this, EventArgs.Empty); }
    }

    public async Task<LyricsDocument> TranslateIfAvailableAsync(LyricsQuery query, LyricsDocument document,
        LyricsSettings settings, string targetLanguage, CancellationToken token, LyricsTranslationProgressContext? progress = null) =>
        (await TranslateForPublicationAsync(query, document, settings, targetLanguage, token, progress).ConfigureAwait(false)).Document;

    public async Task<AiLyricsPublication> TranslateForPublicationAsync(LyricsQuery query, LyricsDocument document,
        LyricsSettings settings, string targetLanguage, CancellationToken token, LyricsTranslationProgressContext? progress = null)
    {
        if (token.IsCancellationRequested || !(progress?.IsCurrent ?? true)) return new(document, () => false);
        // The shared adapter also checks the embedded model/engine identity when reusing a snapshot.
        document = await _languageIdentifier.PrepareAsync(document, targetLanguage, token).ConfigureAwait(false);
        document = LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(document, targetLanguage);
        document = LyricsLanguagePolicy.MarkTranslationStates(document, targetLanguage);
        var eligible = LyricsLanguagePolicy.EligibleIndices(document, targetLanguage);
        Func<bool> isCurrent = () => !token.IsCancellationRequested && (progress?.IsCurrent ?? true);
        if (!TryObserveSource(document, isCurrent)) return new(document, () => false);
        var admission = document.TranslationAdmission;
        isCurrent = () => !token.IsCancellationRequested && (progress?.IsCurrent ?? true) && IsSourceCurrent(admission);
        LyricsRequestTrace.Active?.Write("ai-admission", new { policy = LyricsLanguagePolicy.Version, targetLanguage,
            enabled = settings.Enabled && settings.AiTranslationEnabled, admission?.Decision, admission?.Reason,
            admission?.RuleVersion, admission?.Generation, document = LyricsRequestTrace.Describe(document) });
        LyricsRequestTrace.Active?.Write("ai-plan", new { eligible = eligible.Length,
            run = settings.Enabled && settings.AiTranslationEnabled && eligible.Length > 0,
            reason = !settings.Enabled || !settings.AiTranslationEnabled ? "disabled" :
                admission?.Reason ?? "whole-track-admission-missing" });
        if (!settings.Enabled || !settings.AiTranslationEnabled ||
            !LyricsLanguagePolicy.CanTranslate(document, targetLanguage) || eligible.Length == 0)
        {
            // Retire the preceding presentation before any asynchronous configuration wait.
            // A stale bypass continuation must never invalidate a newer song's AI result.
            if (!TryInvalidateTranslation(isCurrent)) return new(document, () => false);
            // A provider/same-language bypass never initializes AI. If a resident runtime
            // was already configured, setting changes must still retire its old owner.
            await ConfigureRuntimeAsync(settings, isCurrent, token, onlyIfConfigured: true).ConfigureAwait(false);
            return new(document, isCurrent);
        }
        try
        {
            await ConfigureRuntimeAsync(settings, isCurrent, token).ConfigureAwait(false);
            MediaWorkCancellation request;
            lock (_stateGate)
            {
                if (!isCurrent()) return new(document, () => false);
                _requestSettings = settings;
                _activeRequest = request = new MediaWorkCancellation(token);
            }
            try
            {
                var owner = settings.TranslationSource == LyricsTranslationSource.BuiltIn ? _work : _connectedWork;
                var translated = await owner.RunAsync(cancellation => TranslatePreparedCoreAsync(query, document, settings,
                    targetLanguage, cancellation, progress, fence => isCurrent = fence), document, request.Token).ConfigureAwait(false);
                return new(translated, isCurrent);
            }
            finally
            {
                lock (_stateGate) if (ReferenceEquals(_activeRequest, request)) _activeRequest = null;
                await request.CompleteWhenAsync(Task.CompletedTask).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Model/cache maintenance cancels only AI, never the original lyric provider.
            return new(document, () => false);
        }
    }

    private async Task ConfigureRuntimeAsync(LyricsSettings settings, Func<bool> isCurrent, CancellationToken token, bool onlyIfConfigured = false)
    {
        await _configurationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent() || onlyIfConfigured && _configuredEnabled is null) return;
            var enabled = settings.Enabled && settings.AiTranslationEnabled;
            if (_configuredEnabled == enabled && _configuredSource == settings.TranslationSource &&
                _configuredProfile == settings.ActiveTranslationProfile &&
                (settings.TranslationSource != LyricsTranslationSource.BuiltIn ||
                 _configuredModelId == settings.AiModelId && _runtimeOptions.GpuEnabled == settings.AiLyricsGpuAccelerationEnabled &&
                 _runtimeOptions.Backend == settings.AiLyricsGpuBackend)) return;
            if (!TryInvalidateTranslation(isCurrent)) return;
            // GPU/model/disable changes release the old resident owner before a new profile
            // becomes visible. Ordinary song changes keep the verified model warm.
            await _work.MaintainAsync(cancellation =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!isCurrent()) return Task.CompletedTask;
                _runtimeOptions.GpuEnabled = settings.AiLyricsGpuAccelerationEnabled;
                _runtimeOptions.Backend = settings.AiLyricsGpuBackend;
                _configuredSource = settings.TranslationSource;
                _configuredProfile = settings.ActiveTranslationProfile;
                _configuredModelId = settings.AiModelId;
                _configuredEnabled = enabled;
                return Task.CompletedTask;
            }, token).ConfigureAwait(false);

        }
        finally { _configurationGate.Release(); }
    }

    public async Task<LyricsDocument> TranslateCoreAsync(LyricsQuery query, LyricsDocument document,
        LyricsSettings settings, string targetLanguage, CancellationToken token, LyricsTranslationProgressContext? progress = null,
        Action<Func<bool>>? capturePublicationFence = null)
    {
        if (token.IsCancellationRequested || !(progress?.IsCurrent ?? true)) return document;
        document = await _languageIdentifier.PrepareAsync(document, targetLanguage, token).ConfigureAwait(false);
        if (!TryObserveSource(document, () => !token.IsCancellationRequested && (progress?.IsCurrent ?? true))) return document;
        return await TranslatePreparedCoreAsync(query, document, settings, targetLanguage, token, progress,
            capturePublicationFence).ConfigureAwait(false);
    }

    private async Task<LyricsDocument> TranslatePreparedCoreAsync(LyricsQuery query, LyricsDocument document,
        LyricsSettings settings, string targetLanguage, CancellationToken token, LyricsTranslationProgressContext? progress,
        Action<Func<bool>>? capturePublicationFence)
    {
        long statusGeneration;
        lock (_stateGate)
        {
            if (!SameAdmission(_sourceAdmission, document.TranslationAdmission) ||
                token.IsCancellationRequested || !(progress?.IsCurrent ?? true)) return document;
            statusGeneration = ++_statusGeneration; _presentationSettings = settings;
        }
        SetState(statusGeneration, AiLyricsTranslationState.Ready);
        if (!settings.Enabled || !settings.AiTranslationEnabled || document.Lines.Count == 0) return document;
        // The whole-track snapshot precedes cache access and every translation resource path.
        document = LyricsLanguagePolicy.RemoveIneligibleLocalTranslations(document, targetLanguage);
        document = LyricsLanguagePolicy.MarkTranslationStates(document, targetLanguage);
        if (!LyricsLanguagePolicy.CanTranslate(document, targetLanguage) ||
            LyricsLanguagePolicy.EligibleIndices(document, targetLanguage).Length == 0) return document;
        var admission = document.TranslationAdmission;
        // Validated cached data needs neither executable extraction nor a large model rehash.
        // Actual inference still verifies every model/runtime before execution.
        var cacheGeneration = _cache.Generation;
        var executionGeneration = _cache.ExecutionGeneration;
        bool IsCurrent() => !token.IsCancellationRequested && _cache.ExecutionGeneration == executionGeneration &&
            Interlocked.Read(ref _statusGeneration) == statusGeneration && IsSourceCurrent(admission) &&
            (progress?.IsCurrent ?? true);
        capturePublicationFence?.Invoke(IsCurrent);
        // Even a caller that does not display partial output gets the same request/cache fence.
        var acceptingProgress = 1;
        var guardedProgress = (progress ?? new LyricsTranslationProgressContext(() => TimeSpan.MinValue,
            () => true, (_, _) => Task.CompletedTask)).WithFence(cacheGeneration, () => Volatile.Read(ref acceptingProgress) != 0 && IsCurrent());
        if (!IsCurrent()) return document;
        long generation = 0;
        var began = false;
        try
        {
            ILyricsTranslationProvider provider;
            if (settings.TranslationSource == LyricsTranslationSource.BuiltIn)
            {
                var selection = _models.ResolveInstalledSelection(settings.AiModelId);
                provider = new BuiltInTranslationProvider(selection, _packageResolver, _backend);
            }
            else
            {
                var access = await Profiles.OpenAsync(settings.ActiveTranslationProfile, settings.TranslationSource, token)
                    .ConfigureAwait(false);
                provider = new ConnectedTranslationProvider(access, Connections, _serviceCoordinator);
            }
            if (!IsCurrent()) return document;
            var cached = await provider.ReadCacheAsync(query, document, targetLanguage, token).ConfigureAwait(false);
            LyricsRequestTrace.Active?.Write("ai-cache-result", new { hit = cached is not null });
            token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return document;
            if (cached is not null)
            {
                SetState(statusGeneration, cached.Outcome == LyricsTranslationOutcome.Translated
                    ? AiLyricsTranslationState.Completed : AiLyricsTranslationState.Ready, fromCache: true);
                return cached.Document;
            }
            began = _circuit.TryBegin(out generation);
            if (!began) return LyricsLanguagePolicy.FailPending(document, "inference-circuit-paused");
            SetState(statusGeneration, AiLyricsTranslationState.Translating);
            LyricsRequestTrace.Active?.Write("ai-inference-start", new { policy = LyricsLanguagePolicy.Version,
                eligible = LyricsLanguagePolicy.EligibleIndices(document, targetLanguage).Length });
            var result = await provider.TranslateAsync(query, document, targetLanguage, cacheGeneration,
                guardedProgress, token).ConfigureAwait(false);
            LyricsRequestTrace.Active?.Write("ai-inference-finished", new { outcome = result.Outcome.ToString(), result.FromCache });
            token.ThrowIfCancellationRequested();
            if (!IsCurrent())
            {
                LyricsRequestTrace.Active?.Write("ai-result-discarded", new { reason = "retired-source-target-or-generation" });
                SetState(statusGeneration, AiLyricsTranslationState.Ready);
                return document;
            }
            if (result.ServiceFailure != TranslationFailure.None)
                SetState(statusGeneration, AiLyricsTranslationState.Unavailable, failure: result.ServiceFailure);
            else
                CompleteTranslation(statusGeneration, generation, result.Outcome, result.FromCache);
            return result.Document;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetState(statusGeneration, AiLyricsTranslationState.Ready);
            throw;
        }
        catch (TranslationServiceException error)
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return document;
            SetState(statusGeneration, AiLyricsTranslationState.Unavailable, failure: error.Failure);
            return LyricsLanguagePolicy.FailPending(document, "translation-service-" + error.Failure);
        }
        catch (InferenceResourcesUnavailableException)
        {
            if (token.IsCancellationRequested)
            {
                SetState(statusGeneration, AiLyricsTranslationState.Ready);
                token.ThrowIfCancellationRequested();
            }
            // Resource admission is recoverable when host memory becomes available.
            // It is not an inference/model failure and must not trip the failure circuit.
            LyricsRequestTrace.Active?.Write("ai-resource-admission", new { outcome = nameof(LyricsTranslationOutcome.ResourcesUnavailable) });
            SetState(statusGeneration, AiLyricsTranslationState.ResourcesUnavailable);
            return LyricsLanguagePolicy.FailPending(document, "inference-resources-unavailable");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A killed process can surface as an I/O failure before its cancellation await.
            if (token.IsCancellationRequested)
            {
                SetState(statusGeneration, AiLyricsTranslationState.Ready);
                token.ThrowIfCancellationRequested();
            }
            // Timeout, missing runtime and invalid model output must not erase provider lyrics.
            _logger.LogDebug("Local lyric translation unavailable ({Category}); process exit code {ExitCode}.",
                error.GetType().Name, (error as LocalInferenceExecutionException)?.ExitCode);
            if (began) RecordResult(generation, false);
            SetState(statusGeneration, AiLyricsTranslationState.Unavailable);
            return LyricsLanguagePolicy.FailPending(document, "inference-" + error.GetType().Name);
        }
        finally { Interlocked.Exchange(ref acceptingProgress, 0); }
    }

    internal void CompleteTranslation(long statusGeneration, long circuitGeneration, LyricsTranslationOutcome outcome, bool fromCache = false)
    {
        if (outcome == LyricsTranslationOutcome.ResourcesUnavailable)
            SetState(statusGeneration, AiLyricsTranslationState.ResourcesUnavailable);
        else if (outcome == LyricsTranslationOutcome.NoUsefulTranslation)
            SetState(statusGeneration, AiLyricsTranslationState.Ready, fromCache);
        else
        {
            var success = outcome == LyricsTranslationOutcome.Translated;
            RecordResult(circuitGeneration, success);
            SetState(statusGeneration, success ? AiLyricsTranslationState.Completed : AiLyricsTranslationState.Unavailable, fromCache);
        }
    }

    private void SetState(long generation, AiLyricsTranslationState state, bool fromCache = false,
        TranslationFailure failure = TranslationFailure.None)
    {
        lock (_stateGate)
        {
            if (_statusGeneration != generation) return;
            _serviceFailure = failure;
            _state = state;
            _fromCache = fromCache;
        }
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RecordResult(long generation, bool success)
    {
        var paused = _circuit.IsPaused;
        _circuit.Complete(generation, success);
        if (paused != _circuit.IsPaused) TranslationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_residentRunner is not null) _residentRunner.ExecutionStatusChanged -= OnExecutionStatusChanged;
        InvalidateTranslation();
        Interlocked.Increment(ref _settingsRevision);
        _connectedWork.Dispose();
        _work.Dispose();
        Connections.Dispose();
        if (_ownsBackend) _backend.Dispose();
        if (_ownsModels) _models.Dispose();
        if (_ownsLanguageIdentifier && _languageIdentifier is IDisposable disposable) disposable.Dispose();
    }
}
