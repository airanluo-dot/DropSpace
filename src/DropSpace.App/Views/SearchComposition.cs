using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Views;

// AutoSuggestBox forwards partial IME text but its inner TextBox owns
// composition. Observe the active template only when the user enters it.
internal sealed class SearchComposition
{
    private readonly AutoSuggestBox _owner;
    private readonly Action _commit;
    private TextBox? _editor;
    private int _revision;
    internal bool Active { get; private set; }
    internal bool Observing => _editor is not null;

    public SearchComposition(AutoSuggestBox owner, Action commit)
    {
        _owner = owner;
        _commit = commit;
        owner.GotFocus += (_, e) => Observe(e.OriginalSource as TextBox ?? Editor(owner));
        owner.Unloaded += (_, _) => Observe(null);
    }

    private static TextBox? Editor(DependencyObject parent)
    {
        if (parent is TextBox editor) return editor;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Editor(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    private void Observe(TextBox? editor)
    {
        if (ReferenceEquals(_editor, editor)) return;
        if (_editor is not null)
        {
            _editor.TextCompositionStarted -= Started;
            _editor.TextCompositionEnded -= Ended;
            _editor.LostFocus -= LostFocus;
        }
        Active = false;
        ++_revision;
        _editor = editor;
        if (editor is null) return;
        editor.TextCompositionStarted += Started;
        editor.TextCompositionEnded += Ended;
        editor.LostFocus += LostFocus;
    }

    private void Started(TextBox sender, TextCompositionStartedEventArgs args) => Begin();

    internal void Begin()
    {
        Active = true;
        ++_revision;
        _owner.IsSuggestionListOpen = false;
    }

    private void Ended(TextBox sender, TextCompositionEndedEventArgs args) => Complete();
    private void LostFocus(object sender, RoutedEventArgs args) => Complete();

    internal void Complete()
    {
        if (!Active) return;
        var revision = ++_revision;
        // Enter/Escape completing a candidate belongs to the IME for this
        // dispatcher turn. Read the final text after AutoSuggestBox publishes it.
        _owner.DispatcherQueue.TryEnqueue(() =>
        {
            if (_revision != revision) return;
            Active = false;
            if (_owner.IsLoaded) _commit();
        });
    }
}
