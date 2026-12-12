namespace DropSpace.Infrastructure.Network;

/// <summary>Reads a small HTTP body into owned memory that can outlive the response.</summary>
internal static class BoundedHttpContent
{
    internal static async Task<ReadOnlyMemory<byte>> ReadAsync(
        HttpContent content,
        int maximumBytes,
        string limitMessage,
        CancellationToken cancellationToken)
    {
        var length = content.Headers.ContentLength;
        if (length > maximumBytes)
            throw new InvalidDataException(limitMessage);

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // One extra byte detects overflow even without a reliable Content-Length.
        var capacity = (int)(length ?? Math.Min(maximumBytes, 16 * 1024)) + 1;
        var buffer = GC.AllocateUninitializedArray<byte>(capacity);
        var count = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0) return buffer.AsMemory(0, count);
            count += read;
            if (count > maximumBytes)
                throw new InvalidDataException(limitMessage);
            if (count == buffer.Length)
                Array.Resize(ref buffer, Math.Min(maximumBytes + 1, buffer.Length * 2));
        }
    }
}
