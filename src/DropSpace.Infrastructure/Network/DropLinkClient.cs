using System.Buffers;
using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Policies;
using DropSpace.Core.Transfer;
using DropSpace.Infrastructure.Storage;
using System.Runtime.Versioning;
using System.Net.Http.Json;

namespace DropSpace.Infrastructure.Network;

public enum TransferProgressStage
{
    Preparing,
    WaitingForApproval,
    Sending,
    Finalizing,
}

public sealed record TransferProgress(Guid SessionId, Guid ItemId, long TransferredBytes, long TotalBytes)
{
    public TransferProgressStage Stage { get; init; } = TransferProgressStage.Sending;
}

[SupportedOSPlatform("windows")]
public sealed class DropLinkClient(
    DeviceIdentityStore identities,
    DeviceSecretStore secrets,
    DropLinkPairingService pairing,
    TransferRepository transfers)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan CleanupNotificationTimeout = TimeSpan.FromSeconds(5);

    public async Task<DeviceDescriptor> GetDeviceAsync(Uri endpoint, string expectedFingerprint, CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(endpoint, expectedFingerprint);
        using var response = await client.GetAsync(DropLinkProtocolRoutes.Device, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DeviceDescriptor>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The remote device descriptor was empty.");
    }

    public async Task<PeerDevice> PairAsync(
        Uri endpoint,
        string expectedFingerprint,
        PeerCapability capabilities,
        Func<int, CancellationToken, Task<bool>>? confirmSas = null,
        CancellationToken cancellationToken = default)
    {
        using var handshake = await pairing.CreateHelloAsync(capabilities, cancellationToken).ConfigureAwait(false);
        using var client = CreateClient(endpoint, expectedFingerprint);
        using var helloContent = JsonContent.Create(handshake.Hello, options: JsonOptions);
        using var response = await client.PostAsync(DropLinkProtocolRoutes.PairingHello, helloContent, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var offer = await response.Content.ReadFromJsonAsync<PairingOffer>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The remote pairing offer was empty.");
        if (offer.State != PairingState.AwaitingLocalSasConfirmation || offer.SessionId == Guid.Empty)
        {
            throw new InvalidDataException("The remote pairing offer is not awaiting bilateral confirmation.");
        }
        if (offer.LocalHello.DeviceId == handshake.Hello.DeviceId)
        {
            throw new InvalidDataException("A device cannot pair with itself.");
        }
        var secret = DropLinkPairingService.DeriveSecret(handshake, offer.LocalHello);
        try
        {
            var sas = DropLinkPairingService.ComputeSas(secret, handshake.Hello, offer.LocalHello);
            if (sas != offer.Sas)
            {
                await NotifyBestEffortAsync(token => SendPairingDecisionAsync(client, offer, offer.Sas, false, PairingDecision.Reject, token)).ConfigureAwait(false);
                throw new UnauthorizedAccessException("The displayed pairing SAS did not match the remote transcript.");
            }

            if (confirmSas is null)
            {
                await NotifyBestEffortAsync(token => SendPairingDecisionAsync(client, offer, sas, false, PairingDecision.Reject, token)).ConfigureAwait(false);
                throw new UnauthorizedAccessException("Pairing requires an explicit local SAS confirmation.");
            }

            if (!await confirmSas(sas, cancellationToken).ConfigureAwait(false))
            {
                await NotifyBestEffortAsync(token => SendPairingDecisionAsync(client, offer, sas, false, PairingDecision.Reject, token)).ConfigureAwait(false);
                throw new UnauthorizedAccessException("Pairing confirmation was declined.");
            }

            PairingConfirmationResponse result;
            try
            {
                result = await SendPairingDecisionAsync(client, offer, sas, true, PairingDecision.Confirm, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await NotifyBestEffortAsync(token => SendPairingDecisionAsync(client, offer, sas, false, PairingDecision.Cancel, token)).ConfigureAwait(false);

                throw;
            }

            if (!result.Trusted || result.State != PairingState.Trusted || result.PeerId != offer.LocalHello.DeviceId)
            {
                throw new UnauthorizedAccessException(string.Concat("The remote device did not complete bilateral pairing (", result.State, ")."));
            }

            await secrets.SaveAsync(offer.LocalHello.DeviceId, secret, cancellationToken).ConfigureAwait(false);
            var peer = new PeerDevice(
                offer.LocalHello.DeviceId,
                offer.LocalHello.DisplayName,
                offer.LocalHello.Platform,
                offer.LocalHello.IdentityFingerprint,
                offer.LocalHello.Capabilities,
                PeerTrustState.Trusted,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            await transfers.UpsertPeerAsync(peer, offer.LocalHello.DeviceId.ToString("N"), cancellationToken).ConfigureAwait(false);
            return peer;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async Task<HandoffMessageResponse> SendHandoffAsync(
        PeerDevice peer,
        Uri endpoint,
        HandoffMessageKind kind,
        string payload,
        string? displayLabel = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var identity = await identities.GetOrCreateAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var message = HandoffMessagePolicy.Create(identity.DeviceId, identity.DisplayName, kind, payload, displayLabel);
        using var authenticated = await CreateAuthenticatedClientAsync(peer, endpoint, cancellationToken).ConfigureAwait(false);
        return await SendAuthenticatedJsonAsync<HandoffMessageRequest, HandoffMessageResponse>(
                authenticated,
                DropLinkProtocolRoutes.HandoffText,
                new HandoffMessageRequest(authenticated.LocalDeviceId, message),
                HttpMethod.Post,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ClipboardSyncResponse> SendClipboardAsync(
        PeerDevice peer,
        Uri endpoint,
        ClipboardEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(envelope);
        ClipboardEnvelopePolicy.Validate(envelope);
        var identity = await identities.GetOrCreateAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (envelope.OriginDeviceId != identity.DeviceId)
        {
            throw new InvalidDataException("A clipboard envelope must originate from the local device.");
        }

        using var authenticated = await CreateAuthenticatedClientAsync(peer, endpoint, cancellationToken).ConfigureAwait(false);
        return await SendAuthenticatedJsonAsync<ClipboardSyncRequest, ClipboardSyncResponse>(
                authenticated,
                DropLinkProtocolRoutes.Clipboard,
                new ClipboardSyncRequest(authenticated.LocalDeviceId, envelope),
                HttpMethod.Post,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TransferCompleteResponse> SendFilesAsync(
        PeerDevice peer,
        Uri endpoint,
        IReadOnlyList<string> sourcePaths,
        IProgress<TransferProgress>? progress = null,
        TransferLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        limits ??= new TransferLimits();
        limits.Validate();
        if (sourcePaths.Count == 0) throw new ArgumentException("At least one source path is required.", nameof(sourcePaths));
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = Guid.NewGuid();
        progress?.Report(new TransferProgress(sessionId, Guid.Empty, 0, 0) { Stage = TransferProgressStage.Preparing });
        var files = await EnumerateFilesAsync(sourcePaths, limits, cancellationToken).ConfigureAwait(false);
        var items = new List<TransferItemManifest>(files.Count);
        var totalBytes = 0L;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await HashFileAsync(file.Path, cancellationToken).ConfigureAwait(false);
            if (snapshot.Length > limits.MaxTotalBytes - totalBytes)
            {
                throw new InvalidDataException("The transfer byte limit was exceeded after source revalidation.");
            }

            totalBytes += snapshot.Length;
            items.Add(new TransferItemManifest(Guid.NewGuid(), TransferItemKind.File, TransferManifestPolicy.SafeDisplayName(Path.GetFileName(file.Path)), file.RelativePath, snapshot.Length, snapshot.Hash, file.MimeType, snapshot.Length == 0 ? 0 : (int)Math.Ceiling(snapshot.Length / (double)limits.ChunkBytes)));
        }

        var manifest = TransferManifestPolicy.Create(sessionId, items, limits);
        using var authenticated = await CreateAuthenticatedClientAsync(peer, endpoint, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // From this report onward the peer may have received the offer, even
            // when the caller is cancelled before its response reaches us.
            progress?.Report(new TransferProgress(sessionId, Guid.Empty, 0, manifest.TotalBytes)
                { Stage = TransferProgressStage.WaitingForApproval });
            var offer = await SendAuthenticatedJsonAsync<TransferOfferRequest, TransferOfferResponse>(authenticated, DropLinkProtocolRoutes.TransferOffers, new TransferOfferRequest(authenticated.LocalDeviceId, manifest), HttpMethod.Post, cancellationToken).ConfigureAwait(false);
            if (offer.SessionId != sessionId)
            {
                await NotifyBestEffortAsync(token => CancelTransferAsync(authenticated, sessionId, token)).ConfigureAwait(false);
                throw new InvalidDataException("The remote offer response did not match the transfer session.");
            }

            var accepted = await WaitForAcceptanceAsync(authenticated, sessionId, cancellationToken).ConfigureAwait(false);
            if (accepted.State != TransferSessionState.Accepted) return new TransferCompleteResponse(sessionId, accepted.State, [], accepted.ErrorCategory);

            progress?.Report(new TransferProgress(sessionId, Guid.Empty, 0, manifest.TotalBytes));

            var transferred = 0L;
            // One sequential transfer owns one buffer. Only the current slice
            // is sent, and its request completes before the next read starts.
            var buffer = new byte[(int)Math.Min(limits.ChunkBytes, items.Max(static item => item.Size))];
            try
            {
                foreach (var pair in files.Zip(items))
                {
                    var item = pair.Second;
                    accepted.ReceivedChunks.TryGetValue(item.Id, out var receivedChunks);
                    await SendFileChunksAsync(authenticated, sessionId, item, pair.First.Path, limits, buffer,
                        receivedChunks, progress, transferred, manifest.TotalBytes, cancellationToken).ConfigureAwait(false);
                    transferred += item.Size;
                }
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }

            cancellationToken.ThrowIfCancellationRequested();
            // The receiver can no longer cancel once it begins verifying/committing.
            // Report synchronously before requesting that transition; UI owners must
            // gate cancellation when consuming Report, before dispatching rendering.
            progress?.Report(new TransferProgress(sessionId, Guid.Empty, manifest.TotalBytes, manifest.TotalBytes)
                { Stage = TransferProgressStage.Finalizing });
            // A synchronous progress consumer may have cancelled at this boundary.
            cancellationToken.ThrowIfCancellationRequested();
            return await SendAuthenticatedJsonAsync<object, TransferCompleteResponse>(authenticated, DropLinkProtocolRoutes.TransferComplete(sessionId), new { }, HttpMethod.Post, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The local manifest ID is known even if the offer response was lost.
            // This is best effort: cancellation can reach the peer before its offer
            // is registered, and it cannot undo a transfer already finalizing.
            await NotifyBestEffortAsync(token => CancelTransferAsync(authenticated, sessionId, token)).ConfigureAwait(false);

            throw;
        }
    }

    public async Task<TransferStatusResponse> CancelTransferAsync(
        PeerDevice peer,
        Uri endpoint,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        using var authenticated = await CreateAuthenticatedClientAsync(peer, endpoint, cancellationToken).ConfigureAwait(false);
        return await CancelTransferAsync(authenticated, sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransferStatusResponse> SetTransferApprovalAsync(
        PeerDevice peer,
        Uri endpoint,
        Guid sessionId,
        bool accepted,
        CancellationToken cancellationToken = default)
    {
        using var authenticated = await CreateAuthenticatedClientAsync(peer, endpoint, cancellationToken).ConfigureAwait(false);
        return await SendAuthenticatedJsonAsync<TransferAcceptRequest, TransferStatusResponse>(authenticated, DropLinkProtocolRoutes.TransferAccept(sessionId), new TransferAcceptRequest(accepted), HttpMethod.Post, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransferStatusResponse> WaitForAcceptanceAsync(AuthenticatedClient authenticated, Guid sessionId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var status = await SendAuthenticatedJsonAsync<object, TransferStatusResponse>(authenticated, DropLinkProtocolRoutes.TransferStatus(sessionId), new { }, HttpMethod.Get, cancellationToken).ConfigureAwait(false);
            if (status.State is TransferSessionState.Accepted or TransferSessionState.Rejected or TransferSessionState.Cancelled or TransferSessionState.Failed) return status;
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }

        return new TransferStatusResponse(sessionId, TransferSessionState.Failed, 0, new Dictionary<Guid, IReadOnlyList<int>>(), [], "approval-timeout");
    }

    private Task<TransferStatusResponse> CancelTransferAsync(
        AuthenticatedClient authenticated,
        Guid sessionId,
        CancellationToken cancellationToken) =>
        SendAuthenticatedJsonAsync<object, TransferStatusResponse>(
            authenticated,
            DropLinkProtocolRoutes.TransferCancel(sessionId),
            new { },
            HttpMethod.Post,
            cancellationToken);

    private static async Task NotifyBestEffortAsync(Func<CancellationToken, Task> notification)
    {
        // Local rejection/cancellation must not inherit the file-transfer timeout.
        // Await the bounded request so its client and secret remain owned until it retires.
        using var deadline = new CancellationTokenSource(CleanupNotificationTimeout);
        try
        {
            await notification(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            // A missing, invalid or slow peer cannot replace the local decision.
        }
    }

    private static async Task<PairingConfirmationResponse> SendPairingDecisionAsync(
        HttpClient client,
        PairingOffer offer,
        int sas,
        bool confirmed,
        PairingDecision decision,
        CancellationToken cancellationToken)
    {
        var confirmation = new PairingConfirmationRequest(offer.SessionId, sas, confirmed, decision);
        using var confirmationContent = JsonContent.Create(confirmation, options: JsonOptions);
        using var response = await client.PostAsync(DropLinkProtocolRoutes.PairingConfirm, confirmationContent, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PairingConfirmationResponse>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The remote pairing confirmation was empty.");
    }

    private async Task SendFileChunksAsync(
        AuthenticatedClient authenticated,
        Guid sessionId,
        TransferItemManifest item,
        string path,
        TransferLimits limits,
        byte[] buffer,
        IReadOnlyList<int>? receivedChunks,
        IProgress<TransferProgress>? progress,
        long alreadyTransferred,
        long totalBytes,
        CancellationToken cancellationToken)
    {
        await using var source = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1);
        if (source.Length != item.Size)
        {
            throw new InvalidDataException("A transfer source changed after manifest creation.");
        }
        var received = receivedChunks is { Count: > 0 } ? receivedChunks.ToHashSet() : null;
        for (var index = 0; index < item.ChunkCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = (long)index * limits.ChunkBytes;
            var length = (int)Math.Min(limits.ChunkBytes, item.Size - offset);
            if (received?.Contains(index) != true)
            {
                if (source.Position != offset) source.Position = offset;
                var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, length), length,
                    throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (read != length) throw new EndOfStreamException("The source changed during transfer.");
                var pathValue = DropLinkProtocolRoutes.TransferChunk(sessionId, item.Id, index);
                await SendAuthenticatedBytesAsync(authenticated, pathValue, buffer, length, cancellationToken).ConfigureAwait(false);
            }
            progress?.Report(new TransferProgress(sessionId, item.Id, alreadyTransferred + offset + length, totalBytes));
        }

        if (source.Length != item.Size)
        {
            throw new InvalidDataException("A transfer source changed during transfer.");
        }
    }

    private async Task<AuthenticatedClient> CreateAuthenticatedClientAsync(PeerDevice peer, Uri endpoint, CancellationToken cancellationToken)
    {
        if (peer.TrustState != PeerTrustState.Trusted)
        {
            throw new UnauthorizedAccessException("The peer is not fully trusted; complete pairing before sending data.");
        }

        var secret = await secrets.GetAsync(peer.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("The peer secret is unavailable; pair the device again.");
        try
        {
            var identity = await identities.GetOrCreateAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return new AuthenticatedClient(
                CreateClient(endpoint, peer.IdentityFingerprint, DropLinkProtocolPolicy.MaximumAuthenticatedResponseBytes),
                peer.Id, identity.DeviceId, secret);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
    }

    private static async Task SendAuthenticatedBytesAsync(AuthenticatedClient authenticated, string path,
        byte[] buffer, int length, CancellationToken cancellationToken)
    {
        var hash = FingerprintService.ForBytes(buffer.AsSpan(0, length));
        using var request = CreateRequest(HttpMethod.Put, path, authenticated.Secret, hash, authenticated.LocalDeviceId,
            new ByteArrayContent(buffer, 0, length));
        request.Headers.Add(DropLinkProtocolHeaders.ChunkSha256, hash);
        using var response = await authenticated.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private async Task<TResponse> SendAuthenticatedJsonAsync<TRequest, TResponse>(AuthenticatedClient authenticated, string path, TRequest body, HttpMethod method, CancellationToken cancellationToken)
    {
        var bytes = method == HttpMethod.Get ? ReadOnlyMemory<byte>.Empty : SerializeBody(body);
        using var content = new ReadOnlyMemoryContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(DropLinkProtocolHeaders.JsonContentType);
        using var request = CreateRequest(method, path, authenticated.Secret, FingerprintService.ForBytes(bytes.Span), authenticated.LocalDeviceId, content);
        using var response = await authenticated.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The DropLink response body was empty.");
    }

    private static ReadOnlyMemory<byte> SerializeBody<TRequest>(TRequest body)
    {
        if (body is not ClipboardSyncRequest { Envelope.ImageBytes: { Length: >= 64 * 1024 } image })
            return JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);

        // Base64 dominates clipboard image requests. Reserve space for it and
        // the small JSON envelope, then hash and send the same written slice.
        var output = new ArrayBufferWriter<byte>(Base64.GetMaxEncodedToUtf8Length(image.Length) + 4096);
        using (var writer = new Utf8JsonWriter(output))
            JsonSerializer.Serialize(writer, body, JsonOptions);
        return output.WrittenMemory;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, byte[] secret, string bodyHash, Guid peerId, HttpContent content)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(DropLinkProtocolPolicy.AuthenticationNonceBytes));
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add(DropLinkProtocolHeaders.Device, peerId.ToString("D"));
        request.Headers.Add(DropLinkProtocolHeaders.Nonce, nonce);
        request.Headers.Add(DropLinkProtocolHeaders.BodySha256, bodyHash);
        request.Headers.Add(DropLinkProtocolHeaders.Auth, DropLinkPairingService.ComputeAuth(secret, method.Method, path, nonce, bodyHash));
        return request;
    }

    private static HttpClient CreateClient(
        Uri endpoint,
        string fingerprint,
        int maximumResponseBytes = DropLinkProtocolPolicy.MaximumUnauthenticatedResponseBytes)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw new InvalidDataException("DropLink endpoints must be HTTPS origins without query or fragment data.");
        }
        var normalized = fingerprint?.Replace(":", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length != 64 || normalized.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException("The DropLink certificate fingerprint is invalid.");
        }
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || errors is System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable) return false;
                var actual = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
                return string.Equals(actual, normalized, StringComparison.OrdinalIgnoreCase);
            },
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(endpoint.ToString().TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(10),
            MaxResponseContentBufferSize = maximumResponseBytes,
        };
    }

    private static Task<List<SourceFile>> EnumerateFilesAsync(IReadOnlyList<string> sourcePaths, TransferLimits limits, CancellationToken cancellationToken) =>
        Task.Run(() => EnumerateFilesCore(sourcePaths, limits, cancellationToken), cancellationToken);

    private static List<SourceFile> EnumerateFilesCore(IReadOnlyList<string> sourcePaths, TransferLimits limits, CancellationToken cancellationToken)
    {
        var budget = TransferTraversalBudget.CreateForItemLimit(limits.MaxItems);
        return ReparseSafeDirectoryEnumerator.EnumerateSources(sourcePaths, limits, budget, cancellationToken)
            .Select(entry => new SourceFile(entry.FullPath, entry.RelativePath, GuessMime(entry.FullPath), entry.Length))
            .ToList();
    }

    private static async Task<FileSnapshot> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = ReparseSafeFileOpen.OpenRead(path, bufferSize: 1);
        var length = stream.Length;
        var hash = await FileFingerprint.ComputeAsync(stream, length, cancellationToken).ConfigureAwait(false);
        return new FileSnapshot(hash, length);
    }

    private static string GuessMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" or ".md" or ".json" or ".csv" => "text/plain",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    private sealed record SourceFile(string Path, string RelativePath, string MimeType, long Length);

    private sealed record FileSnapshot(string Hash, long Length);

    private sealed class AuthenticatedClient(HttpClient client, Guid remoteDeviceId, Guid localDeviceId, byte[] secret) : IDisposable
    {
        public HttpClient Client { get; } = client;
        public Guid RemoteDeviceId { get; } = remoteDeviceId;
        public Guid LocalDeviceId { get; } = localDeviceId;
        public byte[] Secret { get; } = secret;

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Secret);
            Client.Dispose();
        }
    }
}
