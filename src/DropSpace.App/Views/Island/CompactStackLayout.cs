using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace DropSpace.App.Views.Island;

// Stack whole, upright items in priority order. Measuring without trimming
// avoids showing half a label or consuming space reserved for the next item.
internal sealed class CompactStackLayout(double width, double height, double gap)
{
    public double UsedHeight { get; private set; }

    public void Include(FrameworkElement item, bool enabled)
    {
        item.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;
        item.Margin = new Thickness(0);
        item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = item.DesiredSize;
        var preceding = UsedHeight > 0 ? gap : 0;
        if (size.Width > width || size.Height <= 0 || UsedHeight + preceding + size.Height > height)
        {
            item.Visibility = Visibility.Collapsed;
            return;
        }
        item.Margin = new Thickness(0, preceding, 0, 0);
        UsedHeight += preceding + size.Height;
    }
}
