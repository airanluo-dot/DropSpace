using DropSpace.Core.Abstractions;
using DropSpace.Core.Updates;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Updates;

public sealed class UpdateFileVerifier(AppStoragePaths paths) : IUpdateVerifier
{
    public async Task<bool> VerifyIntegrityAsync(
        DownloadedUpdate update,
        CancellationToken cancellationToken = default)
    {
        await using var verified = await OpenVerifiedAsync(update, cancellationToken).ConfigureAwait(false);
        return verified is not null;
    }

    internal async Task<FileStream?> OpenVerifiedAsync(DownloadedUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Size <= 0 || update.Sha256 is not { Length: 64 } ||
            !update.Sha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return null;
        }

        var updatesRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Updates));
        var filePath = Path.GetFullPath(update.FilePath);
        var relative = Path.GetRelativePath(updatesRoot, filePath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ||
            !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            _ = ReparseSafePathPolicy.ResolveExistingContainedPath(updatesRoot, filePath);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        return await FileFingerprint.OpenVerifiedAsync(filePath, update.Size,
            Convert.FromHexString(update.Sha256), cancellationToken).ConfigureAwait(false);
    }
}
