using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Diagnostics;
using DropSpace.Core.Models;
using DropSpace.Core.Transfer;
using DropSpace.Infrastructure.Sharing;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services;

/// <summary>
/// Builds bounded, read-only share sources from the existing item pipeline. It never fetches URL
/// content and it never moves or overwrites an original file.
/// </summary>
public sealed class ItemSharingService(
    IPayloadStore payloads,
    NearbyShareServer nearby,
    SecureInternetShareService internet,
    ILogger<ItemSharingService> logger)
{
    public bool IsInternetConfigured => internet.IsConfigured;

    public bool CanRevokeInternet(Guid shareId) => internet.CanRevoke(shareId);

    // Disabling creation does not revoke existing links. Management therefore
    // remains available independently of EnableNearbySharing.
    public event EventHandler? NearbySharesChanged
    {
        add => nearby.SharesChanged += value;
        remove => nearby.SharesChanged -= value;
    }

    public NearbyShareListSnapshot GetNearbyShares() => nearby.GetSnapshot();

    public ShareDescriptor? GetNearbyShareDescriptor(Guid shareId) => nearby.GetDescriptor(shareId);

    public bool RevokeNearby(Guid shareId) => nearby.Revoke(shareId);

    public async Task<ShareDescriptor> CreateNearbyAsync(
        IReadOnlyList<DropItem> items,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.EnableNearbySharing) throw new InvalidOperationException("Nearby Browser Share is disabled in DropSpace settings.");
        var operationId = OperationCorrelation.New();
        var sources = await BuildSourcesAsync(items, includeHash: false, cancellationToken).ConfigureAwait(false);
        var shareItems = sources.Select(source => new NearbyShareItem(
            Guid.NewGuid(),
            source.DisplayName,
            source.MimeType,
            source.Length,
            source.OpenReadAsync)).ToArray();
        logger.LogInformation("Share operation {OperationId} is creating a Nearby Share for {ItemCount} item(s) and {ByteCount} bytes.", operationId, shareItems.Length, shareItems.Sum(item => item.Length));
        var descriptor = await nearby.CreateShareAsync(shareItems, cancellationToken: cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Share operation {OperationId} created share {ShareId}.", operationId, descriptor.ShareId);
        return descriptor;
    }

    public async Task<ShareDescriptor> CreateInternetAsync(
        IReadOnlyList<DropItem> items,
        AppSettings settings,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default)
    {
        var operationId = OperationCorrelation.New();
        var sources = await BuildSourcesAsync(items, includeHash: true, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Share operation {OperationId} is creating an encrypted Internet Share for {ItemCount} item(s) and {ByteCount} bytes.", operationId, sources.Count, sources.Sum(item => item.Length));
        var descriptor = await internet.CreateAsync(
            sources.Select(source => new ShareFileSource(source.DisplayName, source.MimeType, source.Length, source.Sha256!, source.OpenReadAsync)).ToArray(),
            lifetime ?? TimeSpan.FromDays(1),
            settings,
            cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Share operation {OperationId} created share {ShareId}.", operationId, descriptor.ShareId);
        return descriptor;
    }

    public Task<bool> RevokeInternetAsync(Guid shareId, CancellationToken cancellationToken = default) =>
        internet.RevokeAsync(shareId, cancellationToken);

    private Task<IReadOnlyList<ShareSource>> BuildSourcesAsync(
        IReadOnlyList<DropItem> items,
        bool includeHash,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(items));
        // Snapshot the selection on the caller. File opens (including network
        // drives), text encoding and hashing must not block the UI thread.
        var selection = items.ToArray();
        return Task.Run(() => PrepareSourcesAsync(selection, includeHash, cancellationToken), cancellationToken);
    }

    private async Task<IReadOnlyList<ShareSource>> PrepareSourcesAsync(
        IReadOnlyList<DropItem> items,
        bool includeHash,
        CancellationToken cancellationToken)
    {
        var result = new List<ShareSource>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.File is { } file)
            {
                if (file.EntryKind == FileEntryKind.Folder)
                {
                    await AddFolderAsync(result, file.OriginalPath, includeHash, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await AddFileAsync(result, file.OriginalPath, Path.GetFileName(file.OriginalPath), includeHash, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }

            if (item.Payload is { } payload)
            {
                result.Add(new ShareSource(
                    SafeName(item.Title),
                    item.Image?.MimeType ?? "application/octet-stream",
                    payload.ByteLength,
                    payload.ContentHash,
                    token => payloads.OpenReadAsync(payload.RelativePath, token)));
                continue;
            }

            var text = item.Url?.NormalizedUrl ?? item.Text?.InlineText;
            if (!string.IsNullOrWhiteSpace(text))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                result.Add(new ShareSource(
                    SafeName(string.Concat(item.Title, ".txt")),
                    item.Url is null ? "text/plain" : "text/uri-list",
                    bytes.LongLength,
                    includeHash ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : null,
                    token => OpenBytesAsync(bytes, token)));
            }
        }

        if (result.Count == 0) throw new InvalidDataException("The selected items have no shareable local payload.");
        if (result.Count > 100) throw new InvalidDataException("The share item limit was exceeded.");
        return result;
    }

    private static async Task AddFolderAsync(List<ShareSource> result, string root, bool includeHash, CancellationToken cancellationToken)
    {
        var fullRoot = Path.GetFullPath(root);
        var files = await ShareFolderEnumeration.EnumerateAsync(fullRoot, cancellationToken).ConfigureAwait(false);
        var rootName = SafeName(Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        foreach (var entry in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(fullRoot, entry).Replace(Path.DirectorySeparatorChar, '/');
            await AddFileAsync(result, entry, SafeName(string.Concat(rootName, " - ", relative.Replace('/', '_'))), includeHash, cancellationToken).ConfigureAwait(false);
            if (result.Count > 100) throw new InvalidDataException("The share item limit was exceeded.");
        }
    }

    private static async Task AddFileAsync(List<ShareSource> result, string path, string displayName, bool includeHash, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        await using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = input.Length;
        // Nearby serves a live read-only stream and checks its length at
        // download time. Only the encrypted manifest consumes a digest.
        var hash = includeHash
            ? await FileFingerprint.ComputeAsync(input, length, cancellationToken).ConfigureAwait(false)
            : null;
        result.Add(new ShareSource(
            SafeName(displayName),
            GuessMime(fullPath),
            length,
            hash,
            token => OpenFileAsync(fullPath, token)));
    }

    private static Task<Stream> OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    private static Task<Stream> OpenBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    private static string SafeName(string value)
    {
        var name = string.IsNullOrWhiteSpace(value) ? "DropSpace item" : value.Replace('\0', '_').Trim();
        if (name.AsSpan().ContainsAny(InvalidFileNameChars))
        {
            name = string.Concat(name.Where(static character => !InvalidFileNameChars.Contains(character)));
            if (string.IsNullOrWhiteSpace(name)) return "DropSpace item";
        }
        if (name.Length <= 512) return name;
        return char.IsHighSurrogate(name[511]) && char.IsLowSurrogate(name[512]) ? name[..511] : name[..512];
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

    private sealed record ShareSource(
        string DisplayName,
        string MimeType,
        long Length,
        string? Sha256,
        Func<CancellationToken, Task<Stream>> OpenReadAsync);
}
