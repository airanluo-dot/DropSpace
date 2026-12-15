using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace DropSpace.App.ViewModels;

// One reset for one replaced query. Ordinary additions and moves stay incremental.
internal sealed class CardRows : ObservableCollection<ItemCardViewModel>
{
    public void ReplacePage(IEnumerable<ItemCardViewModel> cards)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var card in cards) Items.Add(card);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
