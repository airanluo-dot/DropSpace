namespace DropSpace.App.Views;
public sealed partial class MainPage
{
    internal static void RegisterProof(Microsoft.UI.Xaml.Controls.NavigationViewItem item, string name)
        => TrackNavigationSymbol(item, name, name + ".fill");
}
