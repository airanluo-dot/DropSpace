using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Actions;
using DropSpace.Core.Models;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using System.Text.Json;

namespace DropSpace.App.ViewModels;

public sealed class ItemCardViewModel : ObservableObject
{
    private DropItem _item;
    private readonly IAppStringLocalizer _strings;
    private BitmapImage? _thumbnail;
    private IStorageItem? _dragStorageItem;
    private bool _isBatchHeader;
    private bool _isBatchMemberVisible = true;
    private bool _isBatchExpanded = true;
    private bool _isPinActionEnabled = true;
    private long _presentationGeneration;
    private bool _presentationRetired;
    private ObservableCollection<QuickActionButtonViewModel>? _primaryQuickActions;
    private Action<ItemCardViewModel, ObservableCollection<QuickActionButtonViewModel>>? _populateActions;
    private string? _textPreview;
    private string? _batchJson, _recentJson;
    private DropBatchMetadata? _batchMetadata;
    private RecentItemMetadata? _recentMetadata;

    public ItemCardViewModel(DropItem item, IAppStringLocalizer strings)
    {
        _item = item;
        _strings = strings;
    }

    // Virtualized and collapsed cards may never bind a button strip. On first
    // access use the current item, language and preferences. Once bound, keep
    // the same observable collection and update its changed slots immediately.
    public ObservableCollection<QuickActionButtonViewModel> PrimaryQuickActions
    {
        get
        {
            if (_primaryQuickActions is not null) return _primaryQuickActions;
            _primaryQuickActions = [];
            _populateActions?.Invoke(this, _primaryQuickActions);
            _populateActions = null;
            return _primaryQuickActions;
        }
    }

    internal void RefreshPrimaryActions(Action<ItemCardViewModel, ObservableCollection<QuickActionButtonViewModel>> populate)
    {
        if (_primaryQuickActions is null) _populateActions = populate;
        else populate(this, _primaryQuickActions);
    }

    public DropItem Item
    {
        get => _item;
        private set
        {
            if (_item == value) return;
            OnPropertyChanging();
            if (!ReferenceEquals(_item.Text?.InlineText, value.Text?.InlineText)) _textPreview = null;
            _item = value;
            OnPropertyChanged();
            OnPropertyChanged(string.Empty);
        }
    }

    public void RefreshLanguage() => OnPropertyChanged(string.Empty);

    public Guid Id => Item.Id;

    public string Title => Item.Title;

    public string Preview => Item.File?.OriginalPath
        ?? Item.Url?.DisplayUrl
        ?? (Item.Text?.InlineText is { } text ? _textPreview ??= CreateTextPreview(text) : null)
        ?? (Item.Image is null
            ? string.Empty
            : _strings.Format("ImagePreview", Item.Image.PixelWidth, Item.Image.PixelHeight, FormatBytes(Item.Image.EncodedBytes)));

    public string SourceLabel => RecentMetadata is { IsOutput: true } output
        ? _strings.Get(output.IsPartial ? "ItemSourcePartialOutput" : "ItemSourceOutput")
        : _strings.Get(Item.Source switch
        {
            ItemSource.Space => "ItemSourceSpace",
            ItemSource.Recent => "ItemSourceRecent",
            _ => "ItemSourceClipboard",
        });

    public string KindLabel => Item.Kind switch
    {
        ItemKind.File => _strings.Get("ItemKindFile"),
        ItemKind.Folder => _strings.Get("ItemKindFolder"),
        ItemKind.Text => _strings.Get("ItemKindText"),
        ItemKind.Image => _strings.Get("ItemKindImage"),
        ItemKind.Url => _strings.Get("ItemKindUrl"),
        ItemKind.Color => _strings.Get("ItemKindColor"),
        ItemKind.Code => _strings.Get("ItemKindCode"),
        _ => _strings.Get("ItemKindUnknown"),
    };

    public string StatusLabel => Item.Status switch
    {
        ItemStatus.Available => Item.Source == ItemSource.Recent ? _strings.Get("ItemStatusCurrent") : string.Empty,
        ItemStatus.Missing => _strings.Get("ItemStatusMissing"),
        ItemStatus.Unavailable => _strings.Get("ItemStatusUnavailable"),
        ItemStatus.Processing => _strings.Get(IsRelayItem
            ? "ItemStatusWaiting" : "ItemStatusProcessing"),
        ItemStatus.Error => _strings.Get("ItemStatusError"),
        _ => string.Empty,
    };

    public string CreatedLabel
    {
        get
        {
            var local = Item.CreatedAtUtc.ToLocalTime();
            var now = DateTimeOffset.Now;
            return local.Date == now.Date
                ? local.ToString(_strings.Get("ItemCreatedTodayFormat"), _strings.Culture)
                : local.ToString(_strings.Get("ItemCreatedDateFormat"), _strings.Culture);
        }
    }

    public string SymbolKey => Item.Kind switch
    {
        ItemKind.File => "doc",
        ItemKind.Folder => "folder",
        ItemKind.Text => "text.alignleft",
        ItemKind.Image => "photo",
        ItemKind.Url => "link",
        ItemKind.Color => "paintpalette",
        ItemKind.Code => "curlybraces",
        _ => "doc",
    };

    public string PinSymbol => IsPinned ? "pin.fill" : "pin";
    public bool IsPinned => Item.IsPinned;

    public bool IsPinActionEnabled
    {
        get => _isPinActionEnabled;
        internal set => SetProperty(ref _isPinActionEnabled, value);
    }

    internal void RefreshPinState()
    {
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinSymbol));
        OnPropertyChanged(nameof(PinActionLabel));
    }

    // Bindings and grouping ask about the same immutable JSON repeatedly.
    // Cache both successful and absent results, independently of pin/usage revisions.
    public DropBatchMetadata? BatchMetadata
    {
        get
        {
            var json = Item.MetadataJson;
            if (_batchJson == json) return _batchMetadata;
            _batchMetadata = TryReadBatchMetadata(json);
            _batchJson = json;
            return _batchMetadata;
        }
    }

    // Only the main collection defers native asset work for folded batch rows.
    internal bool StorageAssetsDeferred { get; set; }

    internal bool HasTextPreviewOnly =>
        Item.Text is { InlineText: { } prefix } text && prefix.Length < text.CharacterCount;

    internal bool IsRelayItem => Item.Source == ItemSource.Recent || RecentMetadata is not null;

    internal RecentItemMetadata? RecentMetadata
    {
        get
        {
            var json = Item.MetadataJson;
            if (_recentJson == json) return _recentMetadata;
            _recentMetadata = RecentItemMetadata.Read(json);
            _recentJson = json;
            return _recentMetadata;
        }
    }

    public Guid? DropBatchId => BatchMetadata?.DropBatchId;

    public bool IsGrouped => BatchMetadata is { ItemCount: > 1 };

    public bool IsBatchHeader
    {
        get => _isBatchHeader;
        set
        {
            if (SetProperty(ref _isBatchHeader, value) && value)
                OnPropertyChanged(nameof(BatchToggleLabel));
        }
    }

    public bool IsBatchMemberVisible
    {
        get => _isBatchMemberVisible;
        set => SetProperty(ref _isBatchMemberVisible, value);
    }

    public bool IsBatchExpanded
    {
        get => _isBatchExpanded;
        set
        {
            if (SetProperty(ref _isBatchExpanded, value) && IsBatchHeader)
            {
                OnPropertyChanged(nameof(BatchToggleLabel));
            }
        }
    }

    public string BatchLabel => BatchMetadata is { ItemCount: var count }
        ? _strings.Format("DropBatchLabel", count)
        : string.Empty;

    private bool _canExpandBatch;
    public bool CanExpandBatch
    {
        get => _canExpandBatch;
        internal set => SetProperty(ref _canExpandBatch, value);
    }

    private bool? _batchPinned;
    internal int BatchPinRevision { get; private set; }
    internal bool? BatchPinned => _batchPinned;
    public bool BatchPinReady => _batchPinned.HasValue;
    public string BatchPinActionLabel => _strings.Get(_batchPinned == true ? "UnpinBatch" : "PinBatchButton.Content");

    internal void SetBatchPinState(bool? allPinned)
    {
        BatchPinRevision++;
        if (_batchPinned == allPinned) return;
        _batchPinned = allPinned;
        OnPropertyChanged(nameof(BatchPinActionLabel));
        OnPropertyChanged(nameof(BatchPinReady));
    }

    public string BatchToggleLabel => IsBatchExpanded
        ? _strings.Get("CollapseBatch")
        : _strings.Get("ExpandBatch");

    public string PinActionLabel => Item.IsPinned
        ? _strings.Get("ItemUnpin")
        : _strings.Get("ItemPin");

    public bool IsFileReference => Item.File is not null;

    public bool IsMissing => Item.File is not null && Item.Status is ItemStatus.Missing or ItemStatus.Unavailable;

    public bool CanOpen => ItemCapabilities.For(Item).CanOpen;

    public bool CanCopy => ItemCapabilities.For(Item).CanCopy;

    public bool CanExport => ItemCapabilities.For(Item).CanExport;

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set => SetProperty(ref _thumbnail, value);
    }

    public IStorageItem? DragStorageItem
    {
        get => _dragStorageItem;
        set => SetProperty(ref _dragStorageItem, value);
    }

    internal long PresentationGeneration => _presentationGeneration;
    internal bool IsPresentationRetired => _presentationRetired;

    internal bool IsPresentationCurrent(long generation) =>
        !_presentationRetired && generation == _presentationGeneration;

    public void Update(DropItem item) => TryUpdate(item);

    internal bool TryUpdate(DropItem item)
    {
        if (item.Id != Id || item.Revision < Item.Revision ||
            (_presentationRetired && item.Revision == Item.Revision)) return false;
        if (_presentationRetired || !HasSamePresentationContent(Item, item))
        {
            _presentationGeneration++;
            Thumbnail = null;
            DragStorageItem = null;
        }
        _presentationRetired = false;
        Item = item;
        return true;
    }

    internal void RetirePresentation()
    {
        _presentationRetired = true;
        _presentationGeneration++;
        Thumbnail = null;
        DragStorageItem = null;
    }

    internal bool TryMergePresentation(ItemCardViewModel incoming)
    {
        if (incoming.IsPresentationRetired || !TryUpdate(incoming.Item) ||
            !HasSamePresentationContent(Item, incoming.Item)) return false;
        // An unchanged projection's failed optional load cannot erase a usable image
        // or drag target. A content change already cleared both in TryUpdate.
        Thumbnail = incoming.Thumbnail ?? Thumbnail;
        DragStorageItem = incoming.DragStorageItem ?? DragStorageItem;
        return true;
    }

    internal static bool HasSamePresentationContent(DropItem left, DropItem right) =>
        left.Id == right.Id && left.Kind == right.Kind && left.Status == right.Status &&
        left.File?.OriginalPath == right.File?.OriginalPath &&
        left.File?.NormalizedPath == right.File?.NormalizedPath &&
        left.File?.EntryKind == right.File?.EntryKind &&
        left.File?.KnownSize == right.File?.KnownSize &&
        left.File?.KnownModifiedAtUtc == right.File?.KnownModifiedAtUtc &&
        left.File?.AvailabilityReason == right.File?.AvailabilityReason &&
        left.Payload == right.Payload && left.Image == right.Image;

    private static DropBatchMetadata? TryReadBatchMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            var batch = JsonSerializer.Deserialize<DropBatchMetadata>(json);
            // Unrelated metadata (including relay-only JSON) deserializes
            // with a default Guid. It does not describe a shared batch.
            return batch is null || batch.DropBatchId == Guid.Empty ? null : batch;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal const int TextPreviewLength = 220;

    private static string CreateTextPreview(string value)
    {
        // Only the retained prefix needs replacing. A short line with no
        // surrounding whitespace can use the original immutable text.
        var retained = value.AsSpan().Trim();
        var truncated = retained.Length > TextPreviewLength;
        if (!truncated && retained.Length == value.Length && retained.IndexOfAny('\r', '\n') < 0) return value;
        var length = truncated ? TextPreviewLength - 1 : retained.Length;
        if (truncated && char.IsHighSurrogate(retained[length - 1]) && char.IsLowSurrogate(retained[length])) length--;
        return string.Create(length + (truncated ? 1 : 0), retained[..length], static (output, prefix) =>
        {
            prefix.CopyTo(output);
            if (output.Length > prefix.Length) output[^1] = '…';
            output.Replace('\r', ' ');
            output.Replace('\n', ' ');
        });
    }

    private string FormatBytes(long bytes)
    {
        return bytes switch
        {
            < 1024 => _strings.Format("Bytes", bytes),
            < 1024 * 1024 => _strings.Format("Kilobytes", bytes / 1024d),
            < 1024L * 1024 * 1024 => _strings.Format("Megabytes", bytes / (1024d * 1024)),
            _ => _strings.Format("Gigabytes", bytes / (1024d * 1024 * 1024)),
        };
    }
}
