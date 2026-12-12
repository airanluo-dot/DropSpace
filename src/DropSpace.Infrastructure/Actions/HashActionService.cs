using DropSpace.Core.Actions;
using DropSpace.Core.Content;
using DropSpace.Infrastructure.Content;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Actions;

public sealed class HashActionService(AppStoragePaths paths, IItemContentResolver contentResolver) : IItemAction
{
    public HashActionService(AppStoragePaths paths) : this(paths, new ItemContentResolver(paths))
    {
    }

    public ItemActionDescriptor Descriptor { get; } = new(ItemActionId.HashSha256, "ActionHashSha256.Text", "Hash", ItemActionGroup.General, 40, true, false);

    public ItemActionCapability Evaluate(ItemSelectionSnapshot selection)
    {
        var available = selection.IsSingle && ItemContentPolicy.AvailablePathType(selection.Single) is not null and not ItemContentType.Folder;
        return new ItemActionCapability(available, available ? null : "A readable single file is required.", Descriptor);
    }

    public Task<ItemActionResult> ExecuteAsync(ItemActionContext context, CancellationToken cancellationToken = default) =>
        Task.Run(() => HashFileAsync(context, cancellationToken), cancellationToken);

    private async Task<ItemActionResult> HashFileAsync(ItemActionContext context, CancellationToken cancellationToken)
    {
        var capability = Evaluate(context.Selection);
        if (!capability.IsAvailable) return ItemActionResult.Failure("not-available", "ActionUnavailable");
        var item = context.Selection.Single;
        var content = contentResolver.Resolve(item);
        if (!content.HasReadablePath || content.Type == ItemContentType.Folder)
            return ItemActionResult.Failure("source-unavailable", "ActionSourceUnavailable");
        var path = content.ReadablePath!;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await FileFingerprint.ComputeAsync(stream, stream.Length, cancellationToken).ConfigureAwait(false);
        var outputDirectory = ActionOutputPolicy.ResolveDirectory(paths, context.DestinationDirectory);
        var outputPath = string.Empty;
        try
        {
            await using var output = ActionOutputPolicy.CreateNewFile(
                outputDirectory,
                string.Concat(Path.GetFileName(path), ".sha256"),
                ".txt",
                out outputPath,
                bufferSize: 1);
            var contents = string.Concat(
                hash,
                "  ",
                Path.GetFileName(path),
                Environment.NewLine);
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(contents), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ActionOutputPolicy.TryDeleteIncompleteOutput(outputPath);
            throw;
        }

        return ItemActionResult.Success([outputPath], messageResourceKey: "ActionCompleted") with
        { ResultText = hash };
    }

}
