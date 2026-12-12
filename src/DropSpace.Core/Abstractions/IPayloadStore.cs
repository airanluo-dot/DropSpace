using DropSpace.Core.Models;
using DropSpace.Core.Policies;

namespace DropSpace.Core.Abstractions;

public interface IPayloadStore
{
    Task<PayloadRecord> WriteAsync(
        string kind,
        Stream source,
        long maximumBytes,
        CancellationToken cancellationToken = default);

    Task<PayloadRecord> WriteClipboardImageAsync(
        ClipboardImageSnapshot image,
        long maximumBytes,
        CancellationToken cancellationToken = default);

    Task<PayloadRecord> WriteFileAsync(
        string kind,
        string? extension,
        Stream source,
        long maximumBytes,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);

    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>The durable database outbox already owns retries for this file.</summary>
    Task DeleteQueuedAsync(string relativePath, CancellationToken cancellationToken = default) =>
        DeleteAsync(relativePath, cancellationToken);

    Task ExportAsync(
        string relativePath,
        string destinationPath,
        CancellationToken cancellationToken = default);

    string ResolvePath(string relativePath);
}
