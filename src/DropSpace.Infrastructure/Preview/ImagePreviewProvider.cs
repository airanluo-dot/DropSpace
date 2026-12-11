using System.Buffers;
using System.Buffers.Binary;
using DropSpace.Core.Content;
using DropSpace.Core.Preview;
using DropSpace.Core.Models;

namespace DropSpace.Infrastructure.Preview;

public sealed class ImagePreviewProvider(IItemContentResolver contentResolver, PreviewLimits? limits = null) : FilePreviewProviderBase(limits ?? new PreviewLimits(), contentResolver), IPreviewProvider
{
    public string Id => "image";

    public int Priority => 100;

    public ValueTask<PreviewCapability> ProbeAsync(
        DropItemSnapshot item,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = ContentResolver.Resolve(item);
        var extension = content.Extension ?? string.Empty;
        var canPreview = content.IsImage && content.HasReadablePath;
        var dimensions = canPreview
            ? TryReadDimensions(content.ReadablePath!, extension)
            : (Width: (int?)null, Height: (int?)null);
        if (dimensions.Width is > 0 && dimensions.Height is > 0 &&
            (long)dimensions.Width.Value * dimensions.Height.Value > Limits.MaxImagePixels)
        {
            canPreview = false;
        }

        return ValueTask.FromResult(new PreviewCapability(
            canPreview,
            PreviewKind.Image,
            Id,
            content.MimeType ?? MimeFor(extension),
            canPreview ? null : "The image is unsupported or exceeds the pixel limit.",
            content.KnownBytes,
            dimensions.Width,
            dimensions.Height,
            null));
    }

    public async Task<PreviewDescriptor> LoadAsync(
        PreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var content = ContentResolver.Resolve(request.Item);
        await using var source = OpenFile(content);
        const long maximumBytes = 25L * 1024 * 1024;
        var bytes = await ReadBoundedAsync(source, maximumBytes, cancellationToken).ConfigureAwait(false);
        var extension = content.Extension ?? string.Empty;
        var dimensions = TryReadDimensions(bytes, extension);
        if (dimensions.Width is > 0 && dimensions.Height is > 0 && (long)dimensions.Width.Value * dimensions.Height.Value > Limits.MaxImagePixels)
        {
            throw new InvalidDataException("The image exceeds the preview pixel limit.");
        }

        return new PreviewDescriptor(
            request.Item.Id,
            PreviewKind.Image,
            request.Item.Title,
            content.MimeType ?? MimeFor(extension),
            null,
            bytes,
            dimensions.Width,
            dimensions.Height,
            null,
            null,
            Metadata(("byteLength", bytes.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    private static string MimeFor(string extension) => extension switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        ".webp" => "image/webp",
        _ => "image/png",
    };

    private static (int? Width, int? Height) TryReadDimensions(string path, string extension)
    {
        try
        {
            if (extension is not (".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp"))
                return (null, null);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            if (extension is not (".jpg" or ".jpeg"))
            {
                Span<byte> header = stackalloc byte[30];
                var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                return TryReadDimensions(header[..read], extension);
            }

            // JPEG frame dimensions may follow a long EXIF segment.
            const int maximum = 64 * 1024;
            var bytes = ArrayPool<byte>.Shared.Rent(maximum);
            try
            {
                var count = stream.ReadAtLeast(bytes.AsSpan(0, maximum), maximum, throwOnEndOfStream: false);
                return TryReadDimensions(bytes.AsSpan(0, count), extension);
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }
        catch (IOException)
        {
            return (null, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static (int? Width, int? Height) TryReadDimensions(ReadOnlySpan<byte> bytes, string extension)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        if (extension == ".png" && bytes.Length >= 24 && bytes.StartsWith(png))
        {
            return (BinaryPrimitives.ReadInt32BigEndian(bytes[16..20]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..24]));
        }

        if (extension == ".bmp" && bytes.Length >= 26 && bytes.StartsWith("BM"u8))
        {
            var headerSize = BitConverter.ToUInt32(bytes[14..18]);
            if (headerSize == 12)
            {
                // BITMAPCOREHEADER stores unsigned 16-bit dimensions; its next
                // fields are planes and bit depth, not part of the image height.
                return (BitConverter.ToUInt16(bytes[18..20]), BitConverter.ToUInt16(bytes[20..22]));
            }

            if (headerSize < 40)
            {
                return (null, null);
            }

            var height = BitConverter.ToInt32(bytes[22..26]);
            if (height == int.MinValue)
            {
                throw new InvalidDataException("The BMP height is invalid.");
            }

            return (BitConverter.ToInt32(bytes[18..22]), Math.Abs(height));
        }

        if ((extension is ".jpg" or ".jpeg") && bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var index = 2;
            while (index + 9 < bytes.Length)
            {
                if (bytes[index] != 0xFF)
                {
                    index++;
                    continue;
                }

                var marker = bytes[index + 1];
                index += 2;
                if (marker is 0xD8 or 0xD9)
                {
                    continue;
                }
                if (index + 2 > bytes.Length)
                {
                    break;
                }
                var length = (bytes[index] << 8) | bytes[index + 1];
                if (length < 2 || index + length > bytes.Length)
                {
                    break;
                }
                if ((marker is >= 0xC0 and <= 0xC3) || (marker is >= 0xC5 and <= 0xC7) ||
                    (marker is >= 0xC9 and <= 0xCB) || (marker is >= 0xCD and <= 0xCF))
                {
                    if (length < 8) return (null, null);
                    return ((bytes[index + 5] << 8) | bytes[index + 6], (bytes[index + 3] << 8) | bytes[index + 4]);
                }
                index += length;
            }
        }

        if (extension == ".gif" && bytes.Length >= 10 &&
            (bytes[..6].SequenceEqual("GIF89a"u8) || bytes[..6].SequenceEqual("GIF87a"u8)))
        {
            return (BitConverter.ToUInt16(bytes[6..8]), BitConverter.ToUInt16(bytes[8..10]));
        }

        if (extension == ".webp" && bytes.Length >= 25 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = bytes[12..16];
            if (chunk.SequenceEqual("VP8L"u8) && bytes[20] == 0x2F)
            {
                var dimensions = BinaryPrimitives.ReadUInt32LittleEndian(bytes[21..25]);
                return (1 + (int)(dimensions & 0x3FFF), 1 + (int)((dimensions >> 14) & 0x3FFF));
            }
            if (bytes.Length < 30) return (null, null);
            if (chunk.SequenceEqual("VP8 "u8) && bytes[23] == 0x9D && bytes[24] == 1 && bytes[25] == 0x2A)
            {
                return (BinaryPrimitives.ReadUInt16LittleEndian(bytes[26..28]) & 0x3FFF,
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..30]) & 0x3FFF);
            }
            if (chunk.SequenceEqual("VP8X"u8))
            {
                var width = 1 + bytes[24] + (bytes[25] << 8) + (bytes[26] << 16);
                var height = 1 + bytes[27] + (bytes[28] << 8) + (bytes[29] << 16);
                return (width, height);
            }
        }

        return (null, null);
    }
}
