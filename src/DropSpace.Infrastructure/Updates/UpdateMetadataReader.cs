using DropSpace.Infrastructure.Network;

namespace DropSpace.Infrastructure.Updates;

internal static class UpdateMetadataReader
{
    internal static async Task<ReadOnlyMemory<byte>> SendBoundedAsync(
        HttpClient client,
        HttpRequestMessage request,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        // ResponseHeadersRead ends HttpClient's own timeout at the headers.
        // Keep the same request deadline through EOF so a stalled replica can fail over.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(client.Timeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await BoundedHttpContent.ReadAsync(response.Content, maximumBytes,
                "The update metadata response exceeds the supported size limit.", deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The update metadata request timed out.", exception);
        }
    }
}
