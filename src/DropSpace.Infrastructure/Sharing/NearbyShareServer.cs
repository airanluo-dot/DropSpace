using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using DropSpace.Core.Transfer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DropSpace.Infrastructure.Sharing;

public sealed record NearbyShareItem(
    Guid Id,
    string DisplayName,
    string MimeType,
    long Length,
    Func<CancellationToken, Task<Stream>> OpenReadAsync);

public sealed record NearbyShareSummary(
    Guid ShareId,
    string DisplayName,
    int ItemCount,
    long TotalBytes,
    DateTimeOffset ExpiresAtUtc);

public sealed record NearbyShareListSnapshot(long Revision, IReadOnlyList<NearbyShareSummary> Items);

public sealed class NearbyShareServer : IAsyncDisposable
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);
    private readonly ShareLimits _limits;
    private readonly Func<IPAddress> _resolveAddress;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<NearbyShareServer> _logger;
    private long _networkRevision, _boundRevision;
    public NearbyShareServer(ShareLimits? limits = null, ILogger<NearbyShareServer>? logger = null)
        : this(limits, DropSpace.Infrastructure.Network.LocalNetworkInterfaceResolver.Resolve, logger: logger) { }

    internal NearbyShareServer(ShareLimits? limits, Func<IPAddress> resolveAddress,
        TimeProvider? timeProvider = null, ILogger<NearbyShareServer>? logger = null)
    {
        _limits = (limits ?? new ShareLimits()).Validate();
        _resolveAddress = resolveAddress ?? throw new ArgumentNullException(nameof(resolveAddress));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<NearbyShareServer>.Instance;
        NetworkChange.NetworkAddressChanged += NetworkChanged;
    }
    private void NetworkChanged(object? sender, EventArgs args)
    {
        bool changed;
        lock (_shareGate)
        {
            if (_disposed != 0) return;
            Interlocked.Increment(ref _networkRevision);
            _baseUri = null;
            changed = ClearSharesLocked();
            ScheduleExpiryLocked();
        }
        if (changed) PublishSharesChanged();
    }
    private readonly ConcurrentDictionary<Guid, NearbyShare> _shares = new();
    private readonly object _shareGate = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private WebApplication? _app;
    private Uri? _baseUri;
    private int _disposed;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private Task? _lateAppCleanupTask;
    private long _shareRevision;
    private ITimer? _expiryTimer;

    public event EventHandler? SharesChanged;

    public Uri? BaseUri => _baseUri;

    // Management reads neither start a listener nor reveal bearer tokens. URLs
    // are resolved separately when the user explicitly selects/copies a share.
    public NearbyShareListSnapshot GetSnapshot()
    {
        bool changed;
        NearbyShareListSnapshot snapshot;
        lock (_shareGate)
        {
            changed = PruneExpiredSharesLocked(_timeProvider.GetUtcNow());
            if (changed) ScheduleExpiryLocked();
            snapshot = new NearbyShareListSnapshot(_shareRevision,
                _shares.Values.OrderBy(share => share.ExpiresAtUtc).ThenBy(share => share.Id)
                    .Select(share => new NearbyShareSummary(share.Id, share.Items[0].DisplayName,
                        share.Descriptor.ItemCount, share.Descriptor.TotalBytes, share.ExpiresAtUtc)).ToArray());
        }
        if (changed) PublishSharesChanged();
        return snapshot;
    }

    public ShareDescriptor? GetDescriptor(Guid shareId)
    {
        bool changed;
        ShareDescriptor? descriptor = null;
        lock (_shareGate)
        {
            changed = PruneExpiredSharesLocked(_timeProvider.GetUtcNow());
            if (changed) ScheduleExpiryLocked();
            if (_disposed == 0 && _baseUri is not null && _boundRevision == Interlocked.Read(ref _networkRevision) &&
                _shares.TryGetValue(shareId, out var share))
                descriptor = share.Descriptor;
        }
        if (changed) PublishSharesChanged();
        return descriptor;
    }

    public async Task<ShareDescriptor> CreateShareAsync(
        IReadOnlyList<NearbyShareItem> items,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count is < 1 || items.Count > _limits.InternetMaxItems) throw new ArgumentOutOfRangeException(nameof(items));
        if (items.Select(item => item?.Id).Where(id => id is not null).Distinct().Count() != items.Count)
        {
            throw new InvalidDataException("Nearby share item identifiers must be unique.");
        }
        var total = 0L;
        foreach (var item in items)
        {
            ValidateItem(item);
            if (item.Length > _limits.InternetMaxBytes - total) throw new InvalidDataException("The nearby share size limit was exceeded.");
            total += item.Length;
        }

        // Reject invalid admission before resolving an address or allocating a listener.
        var requestedLifetime = lifetime ?? TimeSpan.FromMinutes(_limits.NearbyTtlMinutes);
        if (requestedLifetime <= TimeSpan.Zero || requestedLifetime > TimeSpan.FromMinutes(_limits.NearbyTtlMinutes)) throw new ArgumentOutOfRangeException(nameof(lifetime));

        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        long previousRevision;
        lock (_shareGate) previousRevision = _shareRevision;
        try
        {
        await EnsureStartedCoreAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = _baseUri ?? throw new InvalidOperationException("Nearby network changed during startup.");
        var shareId = Guid.NewGuid();
        var token = Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(_limits.NearbyTokenBytes));
        var expires = _timeProvider.GetUtcNow().Add(requestedLifetime);
        var url = new Uri(string.Concat(endpoint, "s/", shareId.ToString("N"), "/", token));
        var descriptor = new ShareDescriptor(shareId, url, expires, items.Count, total, false, null);
        lock (_shareGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_boundRevision != Interlocked.Read(ref _networkRevision))
                throw new InvalidOperationException("Nearby network changed before publication.");
            PruneExpiredSharesLocked(_timeProvider.GetUtcNow());
            if (_shares.Count >= _limits.MaxNearbyShares)
            {
                throw new InvalidOperationException("The nearby share capacity is full.");
            }

            _shares[shareId] = new NearbyShare(descriptor, token, items.ToArray(), _limits.MaxNearbyReceivers);
            ++_shareRevision;
            ScheduleExpiryLocked();
        }
        return descriptor;
        }
        finally
        {
            bool changed;
            lock (_shareGate) changed = previousRevision != _shareRevision;
            _startGate.Release();
            if (changed) PublishSharesChanged();
        }
    }

    public bool Revoke(Guid shareId)
    {
        bool changed;
        bool revoked;
        lock (_shareGate)
        {
            changed = PruneExpiredSharesLocked(_timeProvider.GetUtcNow());
            revoked = _shares.TryRemove(shareId, out _);
            if (revoked) ++_shareRevision;
            if (changed || revoked) ScheduleExpiryLocked();
        }
        if (changed || revoked) PublishSharesChanged();
        // Requests already admitted retain their stream; revocation prevents
        // later admissions and does not claim to retract an existing download.
        return revoked;
    }

    private async Task EnsureStartedCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var networkRevision = Interlocked.Read(ref _networkRevision);
        string privateAddress;
        try { privateAddress = GetPrivateAddress(); }
        catch (Exception error) when (error is InvalidOperationException or NetworkInformationException)
        {
            _baseUri = null;
            lock (_shareGate) { ClearSharesLocked(); ScheduleExpiryLocked(); }
            if (_app is { } offline && _lateAppCleanupTask is not { IsCompleted: false }) await BeginFailedStartCleanupAsync(offline).ConfigureAwait(false);
            throw;
        }
        if (_app is not null && _baseUri?.Host == privateAddress && _boundRevision == networkRevision) return;
        if (_app is { } previous)
        {
            _baseUri = null;
            // Old links are explicitly revoked on rebind. Kestrel settles/aborts
            // existing streams before another listener is published.
            lock (_shareGate) { ClearSharesLocked(); ScheduleExpiryLocked(); }
            if (_lateAppCleanupTask is { IsCompleted: false })
                throw new InvalidOperationException("Nearby share is completing its network transition.");
            await BeginFailedStartCleanupAsync(previous).ConfigureAwait(false);
        }
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_app is not null && _baseUri is not null) return;
            if (_app is not null)
            {
                throw new InvalidOperationException("Nearby share server is still completing a previous startup or shutdown.");
            }

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(NearbyShareServer).Assembly.GetName().Name ?? "DropSpace",
                EnvironmentName = "Production",
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Parse(privateAddress), 0));
            var app = builder.Build();
            MapRoutes(app);
            // Publish ownership before starting. If startup is canceled or fails after
            // the web host has allocated resources, disposal can still find the app.
            _app = app;
            try
            {
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
                var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                    .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var bound))
                {
                    throw new InvalidOperationException("Nearby share server did not expose a bound endpoint.");
                }

                if (networkRevision != Interlocked.Read(ref _networkRevision))
                    throw new InvalidOperationException("Nearby network changed during binding.");
                _boundRevision = networkRevision;
                _baseUri = new Uri(string.Concat("http://", privateAddress, ":", bound.Port, "/"));
            }
            catch
            {
                await BeginFailedStartCleanupAsync(app).ConfigureAwait(false);
                throw;
            }
        }
        finally { /* The creating operation owns the lifecycle gate through URL publication. */ }
    }

    private void MapRoutes(WebApplication app)
    {
        app.MapGet("/s/{shareId:guid}/{token}", async (HttpContext context, Guid shareId, string token, CancellationToken cancellationToken) =>
        {
            if (!TryGetShare(shareId, token, context.Connection.RemoteIpAddress, out var share, out var error)) return Results.StatusCode(error);
            if (!share.TryRegisterReceiver(context.Connection.RemoteIpAddress)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var builder = new StringBuilder("<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>DropSpace Nearby Share</title><h1>DropSpace Nearby Share</h1><ul>");
            foreach (var item in share.Items)
            {
                var safeName = EscapeHtml(item.DisplayName);
                var href = string.Concat("/s/", shareId.ToString("N"), "/", token, "/file/", item.Id.ToString("N"));
                builder.Append("<li><a download=\"").Append(safeName).Append("\" href=\"").Append(href).Append("\">").Append(safeName).Append("</a> <small>").Append(item.Length).Append(" bytes</small></li>");
            }
            builder.Append("</ul><p><strong>Security notice:</strong> this nearby link uses unencrypted HTTP on the private network. Anyone on that network who obtains the link can read these files. It expires automatically; use Internet Share for encrypted transport.</p>");
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-DropSpace-Transport"] = "unencrypted-private-http";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
            return Results.Content(builder.ToString(), "text/html; charset=utf-8");
        });

        app.MapGet("/s/{shareId:guid}/{token}/file/{itemId:guid}", async (HttpContext context, Guid shareId, string token, Guid itemId, CancellationToken cancellationToken) =>
        {
            if (!TryGetShare(shareId, token, context.Connection.RemoteIpAddress, out var share, out var error)) return Results.StatusCode(error);
            if (!share.TryRegisterReceiver(context.Connection.RemoteIpAddress)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var item = share.Items.FirstOrDefault(candidate => candidate.Id == itemId);
            if (item is null) return Results.NotFound();
            await using var stream = await item.OpenReadAsync(cancellationToken).ConfigureAwait(false);
            var total = stream.CanSeek ? stream.Length : item.Length;
            if (total != item.Length) return Results.StatusCode(StatusCodes.Status409Conflict);
            var start = 0L;
            var end = total - 1;
            var partial = false;
            var range = context.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && ParseRange(range.AsSpan(6), total, out start, out end))
            {
                partial = true;
                if (stream.CanSeek) stream.Position = start;
                else await CopyExactlyAsync(stream, null, start, cancellationToken).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(range))
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers["Content-Range"] = string.Concat("bytes */", total);
                return Results.Empty;
            }

            context.Response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            context.Response.ContentType = item.MimeType;
            context.Response.ContentLength = end - start + 1;
            context.Response.Headers["Content-Disposition"] = CreateDownloadDisposition(item.DisplayName);
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-DropSpace-Transport"] = "unencrypted-private-http";
            if (partial) context.Response.Headers["Content-Range"] = string.Concat("bytes ", start, "-", end, "/", total);
            await CopyExactlyAsync(stream, context.Response.Body, end - start + 1, cancellationToken).ConfigureAwait(false);
            return Results.Empty;
        });
    }

    private bool TryGetShare(
        Guid shareId,
        string token,
        IPAddress? remoteAddress,
        out NearbyShare share,
        out int error)
    {
        error = StatusCodes.Status404NotFound;
        share = null!;
        if (remoteAddress is null || !DropSpace.Infrastructure.Network.LocalNetworkInterfaceResolver.IsPrivate(remoteAddress))
        {
            error = StatusCodes.Status403Forbidden;
            return false;
        }

        var expired = false;
        lock (_shareGate)
        {
            if (_disposed != 0 || _baseUri is null || _boundRevision != Interlocked.Read(ref _networkRevision) ||
                !_shares.TryGetValue(shareId, out var candidate) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(candidate.Token),
                    Encoding.UTF8.GetBytes(token))) return false;

            if (candidate.ExpiresAtUtc <= _timeProvider.GetUtcNow())
            {
                _shares.TryRemove(shareId, out _);
                ++_shareRevision;
                ScheduleExpiryLocked();
                error = StatusCodes.Status410Gone;
                expired = true;
            }
            else
            {
                // Admission is serialized with revocation. Once admitted, the
                // request keeps this source even if its link is later revoked.
                share = candidate;
            }
        }
        if (expired) PublishSharesChanged();
        return !expired;
    }

    // A non-seekable source discards the prefix through the same bounded
    // reader. A short range must never send stale or out-of-range bytes.
    private static async Task CopyExactlyAsync(Stream input, Stream? output, long bytes, CancellationToken cancellationToken)
    {
        if (bytes == 0) return;
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(bytes, 128 * 1024));
        try
        {
            var remaining = bytes;
            while (remaining > 0)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException(output is null
                    ? "Nearby share source changed during range download."
                    : "Nearby share source changed during download.");
                if (output is not null) await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static bool ParseRange(ReadOnlySpan<char> value, long total, out long start, out long end)
    {
        start = 0;
        end = total - 1;
        if (total <= 0) return false;
        var separator = value.IndexOf('-');
        if (separator < 0) return false;
        var endText = value[(separator + 1)..];
        if (separator == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0) return false;
            start = Math.Max(0, total - suffix);
            return true;
        }
        if (!long.TryParse(value[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out start)) return false;
        if (!endText.IsEmpty)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var requestedEnd)) return false;
            end = Math.Min(requestedEnd, total - 1);
        }
        return start >= 0 && start < total && end >= start && end < total;
    }

    private string GetPrivateAddress() => _resolveAddress().ToString();


    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static void ValidateItem(NearbyShareItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.DisplayName) || item.DisplayName.Length > 512 ||
            item.DisplayName.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.MimeType) || item.MimeType.Length > 128 ||
            item.MimeType.Any(character => character is '\r' or '\n') || item.Length < 0)
        {
            throw new InvalidDataException("A nearby share item is invalid.");
        }
        ArgumentNullException.ThrowIfNull(item.OpenReadAsync);
    }
    private static string EscapeHtml(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
    private static string EscapeHeader(string value) => new(value.Where(character => character is >= ' ' and <= '~' && character is not '"' and not '\\').ToArray());
    internal static string CreateDownloadDisposition(string displayName) =>
        string.Concat("attachment; filename=\"", EscapeHeader(displayName),
            "\"; filename*=UTF-8''", Uri.EscapeDataString(displayName));

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null;
        Task disposal;
        lock (_disposeGate)
        {
            if (_disposeTask is null)
            {
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = completion.Task;
            }
            disposal = _disposeTask;
        }
        // Establish the shared owner before invoking any observer: a Changed
        // subscriber may reenter DisposeAsync while invalidation is published.
        if (completion is not null) _ = CompleteDisposalAsync(completion);
        return new ValueTask(disposal);
    }

    private async Task CompleteDisposalAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        NetworkChange.NetworkAddressChanged -= NetworkChanged;
        ITimer? timer;
        bool changed;
        lock (_shareGate)
        {
            Interlocked.Exchange(ref _disposed, 1);
            timer = _expiryTimer;
            _expiryTimer = null;
            _baseUri = null;
            changed = ClearSharesLocked();
        }
        if (changed) PublishSharesChanged();
        // A queued callback may be waiting for _shareGate. Never wait for it
        // while holding that gate or the listener's startup owner.
        if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false);

        // Waiting for startup is part of ownership transfer. A caller deadline must
        // not make the only WebApplication reference unreachable.
        await _startGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var app = _app;
            if (app is not null)
            {
                Task stopTask = Task.CompletedTask;
                try
                {
                    stopTask = app.StopAsync(CancellationToken.None);
                    await stopTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _lateAppCleanupTask = ObserveLateStopAndDisposeAsync(app, stopTask);
                    _baseUri = null;
                    return;
                }
                catch (Exception)
                {
                    // Stop failure is observed, but disposal still gets a chance to
                    // release the server resources.
                    stopTask = Task.CompletedTask;
                }

                Task disposeTask = Task.CompletedTask;
                try
                {
                    disposeTask = app.DisposeAsync().AsTask();
                    await disposeTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
                    if (ReferenceEquals(_app, app)) _app = null;
                }
                catch (TimeoutException)
                {
                    _lateAppCleanupTask = ObserveLateDisposalAsync(app, disposeTask);
                    _baseUri = null;
                    return;
                }
                catch (Exception)
                {
                    // Keep _app as the durable ownership record if disposal itself
                    // fails; a later process-level owner can still inspect/retry it.
                }
            }

            _baseUri = null;
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task BeginFailedStartCleanupAsync(WebApplication app)
    {
        Task stopTask = Task.CompletedTask;
        try
        {
            stopTask = app.StopAsync(CancellationToken.None);
            await stopTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _lateAppCleanupTask = ObserveLateStopAndDisposeAsync(app, stopTask);
            _baseUri = null;
            return;
        }
        catch (Exception)
        {
            stopTask = Task.CompletedTask;
        }

        Task disposeTask = Task.CompletedTask;
        try
        {
            disposeTask = app.DisposeAsync().AsTask();
            await disposeTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
            if (ReferenceEquals(_app, app)) _app = null;
        }
        catch (TimeoutException)
        {
            _lateAppCleanupTask = ObserveLateDisposalAsync(app, disposeTask);
        }
        catch (Exception)
        {
            // Keep the app reference if failed-start cleanup could not dispose it.
        }

        _baseUri = null;
    }

    private async Task ObserveLateStopAndDisposeAsync(WebApplication app, Task stopTask)
    {
        try { await stopTask.ConfigureAwait(false); }
        catch (Exception) { }

        await ObserveLateDisposalAsync(app, app.DisposeAsync().AsTask()).ConfigureAwait(false);
    }

    private async Task ObserveLateDisposalAsync(WebApplication app, Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
            if (ReferenceEquals(_app, app)) _app = null;
        }
        catch (Exception)
        {
            // The field remains the ownership record when terminal disposal fails.
        }
    }

    private bool PruneExpiredSharesLocked(DateTimeOffset nowUtc)
    {
        var changed = false;
        foreach (var pair in _shares)
        {
            if (pair.Value.ExpiresAtUtc <= nowUtc)
            {
                changed |= _shares.TryRemove(pair.Key, out _);
            }
        }
        if (changed) ++_shareRevision;
        return changed;
    }

    private bool ClearSharesLocked()
    {
        if (_shares.IsEmpty) return false;
        _shares.Clear();
        ++_shareRevision;
        return true;
    }

    private void ScheduleExpiryLocked()
    {
        if (_disposed != 0 || _shares.IsEmpty)
        {
            _expiryTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        // Create inactive, then publish the owner before arming even a due-now
        // callback. There is one deadline, never a periodic expiry poll.
        _expiryTimer ??= _timeProvider.CreateTimer(static state => ((NearbyShareServer)state!).ExpireShares(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var due = _shares.Values.Min(share => share.ExpiresAtUtc) - _timeProvider.GetUtcNow();
        _expiryTimer.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void ExpireShares()
    {
        bool changed;
        lock (_shareGate)
        {
            if (_disposed != 0) return;
            // A previously queued callback only inspects the current registry;
            // it cannot expire a new link whose own deadline has not arrived.
            changed = PruneExpiredSharesLocked(_timeProvider.GetUtcNow());
            ScheduleExpiryLocked();
        }
        if (changed) PublishSharesChanged();
    }

    private void PublishSharesChanged()
    {
        var handlers = SharesChanged;
        if (handlers is null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception exception)
            {
                // Observer errors must not break expiry or revocation. Avoid
                // logging exception content that could contain a selected URL.
                _logger.LogWarning("Nearby share observer failed ({ExceptionType}).", exception.GetType().Name);
            }
        }
    }

    private sealed class NearbyShare(ShareDescriptor descriptor, string token, IReadOnlyList<NearbyShareItem> items, int maxReceivers)
    {
        private readonly object _receiverGate = new();
        private readonly ConcurrentDictionary<string, byte> _receivers = new(StringComparer.Ordinal);
        public ShareDescriptor Descriptor { get; } = descriptor;
        public Guid Id => Descriptor.ShareId;
        public string Token { get; } = token;
        public DateTimeOffset ExpiresAtUtc => Descriptor.ExpiresAtUtc;
        public IReadOnlyList<NearbyShareItem> Items { get; } = items;
        public bool TryRegisterReceiver(IPAddress? address)
        {
            var key = address?.ToString() ?? "unknown";
            lock (_receiverGate)
            {
                if (_receivers.ContainsKey(key)) return true;
                if (_receivers.Count >= maxReceivers) return false;
                return _receivers.TryAdd(key, 0);
            }
        }
    }
}
