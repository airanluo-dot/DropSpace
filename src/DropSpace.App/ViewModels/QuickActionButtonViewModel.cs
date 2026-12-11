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

    public string Glyph => ActionId switch
    {
        ItemActionId.ResizeImage => "\uE740",
        ItemActionId.ConvertImage => "\uE8AB",
        ItemActionId.StripMetadata => "\uE72E",
        ItemActionId.HashSha256 => "\uE9D9",
        ItemActionId.CompressZip => "\uF012",
        ItemActionId.GenerateQr => "\uED14",
        _ => "\uE10F",
    };

    public string AutomationName => Label;
}
