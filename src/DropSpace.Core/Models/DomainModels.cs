namespace DropSpace.Core.Models;

public enum ItemSource
{
    Space = 1,
    Clipboard = 2,
    Recent = 3,
}

public enum ItemKind
{
    Unknown = 0,
    File = 1,
    Folder = 2,
    Text = 3,
    Image = 4,
    Url = 5,
    Color = 6,
    Code = 7,
}

public enum ItemStatus
{
    Available = 1,
    Missing = 2,
    Unavailable = 3,
    Processing = 4,
    Error = 5,
}

public enum FileEntryKind
{
    File = 1,
    Folder = 2,
    Shortcut = 3,
    Other = 4,
}

public enum DetectedSubtype
{
    Plain = 1,
    Url = 2,
    Color = 3,
    Code = 4,
    Json = 5,
    Path = 6,
    Unknown = 7,
}

public enum DetectionConfidence
{
    Low = 1,
    Medium = 2,
    High = 3,
}

public sealed record DropItem(
    Guid Id,
    ItemSource Source,
    ItemKind Kind,
    string Title,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    bool IsPinned,
    ItemStatus Status,
    string SearchText,
    int Revision,
    string? Fingerprint,
    string? MetadataJson,
    FileReference? File,
    TextPayload? Text,
    ImagePayload? Image,
    UrlMetadata? Url,
    PayloadRecord? Payload);

public sealed record FileReference(
    string OriginalPath,
    string NormalizedPath,
    FileEntryKind EntryKind,
    string? Extension,
    long? KnownSize,
    DateTimeOffset? KnownModifiedAtUtc,
    DateTimeOffset? LastCheckedAtUtc,
    string? AvailabilityReason);

public sealed record TextPayload(
    string? InlineText,
    int CharacterCount,
    DetectedSubtype DetectedSubtype,
    DetectionConfidence DetectionConfidence,
    string? LanguageHint);

public sealed record ImagePayload(
    int PixelWidth,
    int PixelHeight,
    long EncodedBytes,
    string MimeType,
    bool? HasAlpha,
    int ThumbnailRevision);

public sealed record UrlMetadata(
    string NormalizedUrl,
    string DisplayUrl,
    string Host,
    string Scheme);

public sealed record PayloadRecord(
    Guid Id,
    string Kind,
    string RelativePath,
    long ByteLength,
    string ContentHash,
    DateTimeOffset CreatedAtUtc,
    int StorageVersion);

public sealed record PayloadDeleteOutboxEntry(
    string Id,
    string RelativePath,
    DateTimeOffset CreatedAtUtc,
    int AttemptCount,
    DateTimeOffset? LastAttemptAtUtc,
    string? LastErrorCategory);

public sealed record FileCandidate(
    string OriginalPath,
    string NormalizedPath,
    FileEntryKind EntryKind,
    string Title,
    string? Extension,
    long? KnownSize,
    DateTimeOffset? KnownModifiedAtUtc,
    ItemStatus Status,
    string? AvailabilityReason);

public sealed record FileAvailabilityCheck(ItemStatus Status, string? Reason)
{
    public bool IsReparsePoint { get; init; }
}

public sealed record OwnedFileCandidate(FileCandidate Candidate, PayloadRecord Payload);

public sealed record ClipboardFileCandidate(
    FileCandidate Candidate,
    string Fingerprint,
    string? MetadataJson);

public sealed record TextCandidate(
    string Text,
    string Fingerprint,
    ItemKind Kind,
    string Title,
    DetectedSubtype Subtype,
    DetectionConfidence Confidence,
    UrlMetadata? Url);

public sealed record ImageCandidate(
    string Fingerprint,
    int PixelWidth,
    int PixelHeight,
    long EncodedBytes,
    string MimeType,
    bool? HasAlpha,
    PayloadRecord Payload);

public sealed record InlineContentRange(long Offset, int Count, bool AsBytes = false, bool IncludeSearchText = false);

/// <summary>Data from one item revision. For inline text the requested range is in
/// Text.InlineText (UTF-16) or Bytes (UTF-8), and the counts describe the whole value.
/// File references and other items retain their regular metadata.</summary>
public sealed record ItemContentPage(DropItem Item, byte[]? Bytes = null, long ByteLength = 0);

public sealed record ItemQuery(
    ItemSource? Source = null,
    bool PinnedOnly = false,
    ItemKind? Kind = null,
    ItemStatus? Status = null,
    string? Search = null,
    int Limit = 250,
    int Offset = 0)
{
    // An additional source restriction applies before ranking and pagination.
    public IReadOnlyList<ItemSource>? AllowedSources { get; init; }

    // Search still uses the complete index. Card lists can omit the duplicate
    // search string for text payloads. File cards must remain equal to their
    // subsequent availability read. Only summaries should limit the inline
    // UTF-16 prefix. CharacterCount always describes the original text.
    public bool IncludeInlineSearchText { get; init; } = true;
    public int? InlineTextLimit { get; init; }
}

public sealed record ItemQueryCursor(
    int SearchRank,
    DateTimeOffset CreatedAtUtc,
    Guid Id);

public sealed record ItemQueryPage(
    IReadOnlyList<DropItem> Items,
    ItemQueryCursor? NextCursor,
    bool HasMore);

/// <summary>
/// Describes the rows whose pin state actually changed in one repository transaction.
/// The previous state map is intentionally limited to those rows so undo never restores
/// an item that was missing, pending removal, or already at the requested state.
/// </summary>
public sealed record BatchPinResult(
    IReadOnlyDictionary<Guid, bool> PreviousStates,
    IReadOnlyList<Guid> AffectedIds)
{
    public int AffectedCount => AffectedIds.Count;
}

public enum ClearRange
{
    LastHour,
    Today,
    All,
}

public sealed record ClearResult(int RemovedCount, IReadOnlyList<string> PayloadPaths);

public readonly record struct PendingRemovalResult(int MarkedCount, DateTimeOffset ExpiresAtUtc);

public sealed record FinalizedRemovalResult(int RemovedCount, IReadOnlyList<string> PayloadPaths)
{
    public IReadOnlyList<string> PayloadRelativePaths => PayloadPaths;
}

public sealed record RetentionResult(int RemovedCount, IReadOnlyList<string> PayloadPaths)
{
    public IReadOnlyList<Guid> RemovedIds { get; init; } = [];
}

/// <summary>All active members and their combined pin state from one read.</summary>
public sealed record DropBatchSelection(IReadOnlyList<Guid> Ids, bool AllPinned);

public sealed record DropBatchMetadata(
    Guid DropBatchId,
    long? DropSessionId,
    int ItemIndex,
    int ItemCount,
    string AcquisitionKind);
