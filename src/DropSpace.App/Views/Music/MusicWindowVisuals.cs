using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Views.Music;

internal static class MusicWindowVisuals
{
    internal static void StyleSlider(Slider slider)
    {
        slider.Height = 32;
        slider.IsThumbToolTipEnabled = false;
        slider.Resources["SliderHorizontalThumbWidth"] = 3d;
        slider.Resources["SliderHorizontalThumbHeight"] = 3d;
        slider.Resources["SliderInnerThumbWidth"] = 3d;
        slider.Resources["SliderInnerThumbHeight"] = 3d;
        slider.Resources["SliderTrackThemeHeight"] = 3d;
        slider.Resources["SliderOuterThumbBackground"] = new SolidColorBrush(Colors.Transparent);
        slider.Resources["SliderThumbBorderBrush"] = new SolidColorBrush(Colors.Transparent);
        foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            slider.Resources["SliderTrackFill" + suffix] = new SolidColorBrush(ColorHelper.FromArgb(55, 255, 255, 255));
            slider.Resources["SliderTrackValueFill" + suffix] = new SolidColorBrush(ColorHelper.FromArgb(suffix == "Disabled" ? (byte)80 : (byte)190, 255, 255, 255));
            slider.Resources["SliderThumbBackground" + suffix] = new SolidColorBrush(ColorHelper.FromArgb(suffix == "Disabled" ? (byte)80 : (byte)210, 255, 255, 255));
        }
    }

    internal static void StyleRoundToggle(ToggleButton button)
    {
        button.Width = button.Height = 44;
        button.MinWidth = button.MinHeight = 44;
        button.CornerRadius = new CornerRadius(22);
        button.Padding = new Thickness(8);
        button.BorderThickness = new Thickness(0);
        foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Checked", "CheckedPointerOver", "CheckedPressed" })
        {
            var alpha = suffix.Contains("Checked", StringComparison.Ordinal) ? (byte)40 : suffix.Length == 0 ? (byte)0 : (byte)24;
            button.Resources["ToggleButtonBackground" + suffix] = new SolidColorBrush(ColorHelper.FromArgb(alpha, 255, 255, 255));
            button.Resources["ToggleButtonBorderBrush" + suffix] = new SolidColorBrush(Colors.Transparent);
            button.Resources["ToggleButtonForeground" + suffix] = new SolidColorBrush(Colors.White);
        }
    }
}
