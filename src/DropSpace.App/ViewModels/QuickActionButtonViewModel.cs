using DropSpace.Core.Actions;
using DropSpace.Core.Abstractions;

namespace DropSpace.App.ViewModels;

public sealed class QuickActionButtonViewModel(
    ItemCardViewModel card,
    ItemActionCapability capability,
    IAppStringLocalizer strings)
{
    public ItemCardViewModel Card { get; } = card;

    private readonly ItemActionDescriptor _descriptor = capability.Descriptor;
    private readonly string _language = strings.Culture.Name;
    private readonly string? _hashDescription = capability.Descriptor.Id == ItemActionId.HashSha256
        ? strings.Get("HashResultDescription") : null;

    internal bool Matches(ItemActionCapability candidate, string language) =>
        _descriptor == candidate.Descriptor && _language == language;

    public ItemActionId ActionId => _descriptor.Id;

    public string Label { get; } = strings.Get(capability.Descriptor.LabelResourceKey);

    public string Icon { get; } = capability.Descriptor.Icon;

    public string Description => _hashDescription ?? Label;

    public string SymbolKey => ActionId switch
    {
        ItemActionId.Open => "arrow.up.forward.square",
        ItemActionId.ShowInFolder => "folder",
        ItemActionId.Copy => "doc.on.doc",
        ItemActionId.CopyPath => "doc.on.clipboard",
        ItemActionId.Preview => "eye",
        ItemActionId.HashSha256 => "number",
        ItemActionId.CompressZip => "doc.zipper",
        ItemActionId.ResizeImage => "arrow.up.left.and.arrow.down.right",
        ItemActionId.ConvertImage => "photo.on.rectangle",
        ItemActionId.StripMetadata => "eraser",
        ItemActionId.GenerateQr => "qrcode",
        ItemActionId.SendToDevice => "paperplane",
        ItemActionId.CreateNearbyLink => "link",
        ItemActionId.CreateSecureInternetLink => "lock.shield",
        _ => "ellipsis.circle",
    };

    public string AutomationName => Label;
}
