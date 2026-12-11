using DropSpace.Core.Transfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DropSpace.App.Services;

internal static class ImageDecoderPreflight
{
    internal static Task<BitmapDecoder> ValidateAsync(
        IRandomAccessStream stream, long maxBytes, long maxPixels, CancellationToken cancellationToken = default) =>
        ValidateAsync(stream, ClipboardImageBudgetPolicy.Create(maxBytes, maxPixels), cancellationToken);

    internal static async Task<BitmapDecoder> ValidateAsync(
        IRandomAccessStream stream, ClipboardImageBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Size == 0 || stream.Size > (ulong)budget.MaxCompressedBytes)
            throw new InvalidDataException("Image encoded byte budget exceeded.");
        stream.Seek(0);
        var decoder = await NativeAsyncLifetime.AwaitAsync(BitmapDecoder.CreateAsync(stream), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var assessment = budget.Assess(checked((long)stream.Size), decoder.PixelWidth, decoder.PixelHeight);
        if (!assessment.IsWithinBudget) throw new InvalidDataException("Image decoded memory budget exceeded.");
        return decoder;
    }
}
