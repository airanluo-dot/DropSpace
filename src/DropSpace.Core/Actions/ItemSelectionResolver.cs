using DropSpace.Core.Preview;

namespace DropSpace.Core.Actions;

public static class ItemSelectionResolver
{
    public static ItemSelectionSnapshot ForClickedItem(
        DropItemSnapshot clickedItem,
        IEnumerable<DropItemSnapshot>? selectedItems)
    {
        ArgumentNullException.ThrowIfNull(clickedItem);

        if (selectedItems is null) return new ItemSelectionSnapshot([clickedItem]);

        var seen = new HashSet<Guid>();
        var selected = new List<DropItemSnapshot>();
        foreach (var item in selectedItems)
        {
            if (item is not null && seen.Add(item.Id)) selected.Add(item);
        }
        return seen.Contains(clickedItem.Id)
            ? new ItemSelectionSnapshot(selected.ToArray())
            : new ItemSelectionSnapshot([clickedItem]);
    }
}
