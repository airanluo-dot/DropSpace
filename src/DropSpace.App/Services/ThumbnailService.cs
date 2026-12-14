using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace DropSpace.App.Services;

public sealed class ThumbnailService(
    IPayloadStore payloadStore,
    ILogger<ThumbnailService> logger,
    ISettingsService settingsService)
{
    private readonly SemaphoreSlim _gate = new(4, 4);

    public Task<BitmapImage?> LoadAsync(DropItem item, uint size = 64, CancellationToken cancellationToken = default) =>
        LoadResolvedAsync(item, null, size, cancellationToken);

    // Only the object resolved for this exact presentation may be shared.
    // External file handles and decoded thumbnails are never cached by path.
    internal Task<BitmapImage?> LoadResolvedAsync(DropItem item, IStorageItem? resolved, uint size = 64,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return NativeAsyncLifetime.WaitForResultAsync(
            LoadOwnedAsync(item, resolved, size, cancellationToken), cancellationToken);
    }

    private static async Task<BitmapImage?> DecodeShellThumbnailAsync(IStorageItemProperties entry,
        uint size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var thumbnail = await NativeAsyncLifetime.AwaitAsync(
            entry.GetThumbnailAsync(ThumbnailMode.ListView, size, ThumbnailOptions.UseCurrentScale), token);
        token.ThrowIfCancellationRequested();
        if (thumbnail is null) return null;
        var image = new BitmapImage { DecodePixelWidth = checked((int)size) };
        await NativeAsyncLifetime.AwaitAsync(image.SetSourceAsync(thumbnail), token);
        token.ThrowIfCancellationRequested();
        return image;
    }

    private async Task<BitmapImage?> LoadOwnedAsync(DropItem item, IStorageItem? resolved, uint size, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (item.Kind == ItemKind.Image && item.Payload is not null)
                {
                    var file = item.File is null && resolved is StorageFile imageFile ? imageFile :
                        await NativeAsyncLifetime.AwaitAsync(StorageFile.GetFileFromPathAsync(payloadStore.ResolvePath(item.Payload.RelativePath)), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    using var stream = await NativeAsyncLifetime.AwaitAsync(file.OpenReadAsync(), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var budget = await settingsService.LoadImageBudgetAsync(cancellationToken);
                    await ImageDecoderPreflight.ValidateAsync(stream, budget, cancellationToken);
                    stream.Seek(0);
                    var image = new BitmapImage
                    {
                        DecodePixelWidth = checked((int)size),
                    };
                    await NativeAsyncLifetime.AwaitAsync(image.SetSourceAsync(stream), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    return image;
                }

                if (item.File is not null && item.Status == ItemStatus.Available)
                {
                    IStorageItemProperties entry;
                    if (item.File.EntryKind == FileEntryKind.Folder)
                        entry = resolved as StorageFolder ??
                            await NativeAsyncLifetime.AwaitAsync(StorageFolder.GetFolderFromPathAsync(item.File.OriginalPath), cancellationToken);
                    else
                        entry = resolved as StorageFile ??
                            await NativeAsyncLifetime.AwaitAsync(StorageFile.GetFileFromPathAsync(item.File.OriginalPath), cancellationToken);

                    try { return await DecodeShellThumbnailAsync(entry, size, cancellationToken); }
                    catch (System.Runtime.InteropServices.COMException error) when (error.HResult == unchecked((int)0x8000000A))
                    {
                        // Parallel drops can reach the shell while it is still
                        // populating the icon cache (E_PENDING). Yield once and
                        // request a fresh stream for the same resolved identity.
                        await Task.Yield();
                        return await DecodeShellThumbnailAsync(entry, size, cancellationToken);
                    }
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                logger.LogInformation(exception, "Thumbnail unavailable for item {ItemId}.", item.Id);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
