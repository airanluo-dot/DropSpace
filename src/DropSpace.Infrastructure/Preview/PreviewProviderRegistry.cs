using DropSpace.Core.Content;
using DropSpace.Core.Preview;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Preview;

public sealed class PreviewProviderRegistry(
    IEnumerable<IPreviewProvider> providers,
    IPreviewCache cache,
    ILogger<PreviewProviderRegistry> logger) : IPreviewProviderRegistry
{
    private readonly SemaphoreSlim _operationGate = new(2, 2);
    private readonly IReadOnlyList<IPreviewProvider> _providers = providers
        .OrderByDescending(provider => provider.Priority)
        .ThenBy(provider => provider.Id, StringComparer.Ordinal)
        .ToArray();

    public IReadOnlyList<IPreviewProvider> Providers => _providers;

    public Task<PreviewCapability> ProbeAsync(
        DropItemSnapshot item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return RunBoundedAsync(() => ProbeCoreAsync(item, cancellationToken), cancellationToken);
    }

    private async Task<PreviewCapability> ProbeCoreAsync(
        DropItemSnapshot item,
        CancellationToken cancellationToken)
    {
        // File providers in this pass inspect the same snapshot. Resolve each
        // source once here, never across requests or the actual file open.
        IItemContentResolver? resolver = null;
        ResolvedItemContent? content = null;
        foreach (var provider in _providers)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PreviewCapability capability;
                if (provider is FilePreviewProviderBase file)
                {
                    if (content is null || !ReferenceEquals(resolver, file.ContentResolver))
                    {
                        content = file.ContentResolver.Resolve(item);
                        resolver = file.ContentResolver;
                    }
                    capability = file.ProbeResolved(item, content);
                }
                else capability = await provider.ProbeAsync(item, cancellationToken).ConfigureAwait(false);
                if (capability.CanPreview)
                {
                    return capability;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogDebug(exception, "Preview provider {ProviderId} could not probe the item.", provider.Id);
            }
        }

        return new PreviewCapability(
            false,
            PreviewKind.Unknown,
            "none",
            item.MimeType,
            "Preview is unavailable for this item.",
            item.KnownSize,
            null,
            null,
            null);
    }

    public Task<PreviewDescriptor> LoadAsync(
        PreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Own the cache generation before waiting for worker capacity. A request
        // queued before ClearAsync must not recreate cleared content when it starts.
        var generation = cache.Generation;
        return RunBoundedAsync(() => LoadCoreAsync(request, generation, cancellationToken), cancellationToken);
    }

    private async Task<PreviewDescriptor> LoadCoreAsync(
        PreviewRequest request,
        long generation,
        CancellationToken cancellationToken)
    {
        var capability = await ProbeCoreAsync(request.Item, cancellationToken).ConfigureAwait(false);
        if (!capability.CanPreview)
        {
            return UnknownPreviewProvider.CreateFallback(request.Item);
        }

        var provider = _providers.First(provider => string.Equals(provider.Id, capability.ProviderId, StringComparison.Ordinal));
        // A PDF or image descriptor contains the original bytes, not a rendered
        // page. Persisting them as base64 duplicates the file on every preview.
        // URL, media and fallback descriptors only project existing metadata.
        var cacheable = !request.Item.HasExternalSource &&
            provider is not (ImagePreviewProvider or PdfPreviewProvider or UrlPreviewProvider or MediaPreviewProvider or UnknownPreviewProvider) &&
            (provider is not TextPreviewProvider || request.Item.Text is null || capability.Kind == PreviewKind.Json);
        if (cacheable)
        {
            try
            {
                var cacheHit = await cache.TryGetAsync(
                    request.Item.Id, request.Item.Revision, capability.Kind,
                    request.Page, request.TargetPixelWidth, cancellationToken).ConfigureAwait(false);
                if (cacheHit is not null) return cacheHit with { CacheGeneration = generation };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogDebug(exception, "Preview cache unavailable; loading the source.");
            }
        }

        try
        {
            var descriptor = (await provider.LoadAsync(request, cancellationToken).ConfigureAwait(false))
                with { CacheGeneration = generation };
            // A fallback (e.g. malformed JSON shown as code) does not match
            // the cache key that was probed.
            if (cacheable && descriptor.Kind == capability.Kind && capability.Kind != PreviewKind.Pdf)
            {
                try
                {
                    await cache.PutAsync(request, descriptor, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    logger.LogDebug(exception, "Preview cache write failed; the generated preview remains usable.");
                }
            }
            return descriptor;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(exception, "Preview provider {ProviderId} failed while loading an item.", provider.Id);
            return UnknownPreviewProvider.CreateFallback(request.Item);
        }
    }

    private async Task<T> RunBoundedAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var work = Task.Run(operation, CancellationToken.None);
        try
        {
            return await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A cancelled caller cannot interrupt synchronous filesystem/provider IO.
            // Keep its capacity occupied until that work actually exits.
            if (work.IsCompleted) _operationGate.Release();
            else _ = ReleaseGateAfterAsync(work);
        }
    }

    private async Task ReleaseGateAfterAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { }
        finally { _operationGate.Release(); }
    }
}
