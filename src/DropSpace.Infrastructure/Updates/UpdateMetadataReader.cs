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
            return await ReadBoundedAsync(response.Content, maximumBytes, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The update metadata request timed out.", exception);
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var length = content.Headers.ContentLength;
        if (length > maximumBytes)
            throw new InvalidDataException("The update metadata response exceeds the supported size limit.");

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // One extra byte detects overflow even without a reliable Content-Length.
        var buffer = new byte[(int)(length ?? Math.Min(maximumBytes, 16 * 1024)) + 1];
        var count = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0) return buffer.AsMemory(0, count);
            count += read;
            if (count > maximumBytes)
                throw new InvalidDataException("The update metadata response exceeds the supported size limit.");
            if (count == buffer.Length)
                Array.Resize(ref buffer, Math.Min(maximumBytes + 1, buffer.Length * 2));
        }
    }
}
