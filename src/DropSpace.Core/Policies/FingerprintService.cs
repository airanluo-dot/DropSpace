using System.Security.Cryptography;
using System.Text.Unicode;

namespace DropSpace.Core.Policies;

public static class FingerprintService
{
    public static string ForText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Keep large clipboard UTF-8 buffers off the large object heap. FromUtf16
        // uses the same replacement behavior as Encoding.UTF8 for broken surrogates.
        Span<byte> buffer = stackalloc byte[4096];
        var remaining = text.AsSpan();
        Utf8.FromUtf16(remaining, buffer, out var consumed, out var written);
        if (consumed == remaining.Length) return ForBytes(buffer[..written]);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(buffer[..written]);
        remaining = remaining[consumed..];
        while (!remaining.IsEmpty)
        {
            Utf8.FromUtf16(remaining, buffer, out consumed, out written);
            hash.AppendData(buffer[..written]);
            remaining = remaining[consumed..];
        }
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    public static string ForBytes(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, digest);
        return Convert.ToHexStringLower(digest);
    }
}
