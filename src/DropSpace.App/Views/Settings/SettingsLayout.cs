using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Settings;

internal static class SettingsLayout
{
    public static void Reveal(ScrollViewer scroll, FrameworkElement target)
    {
        if (target is SettingsValueSlider slider) slider.FocusSlider();
        else if (target is Control { IsEnabled: true, IsTabStop: true } control) control.Focus(FocusState.Keyboard);
        else scroll.Focus(FocusState.Programmatic);
        // An expanding section can still have the outgoing visual transform.
        // Let XAML resolve the destination after its next arrange instead of
        // mixing today's scroll extent with an animated screen coordinate.
        target.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .35, AnimationDesired = false });
    }

    // A native thumb popup remembers its pre-scroll anchor and can obscure
    // another setting after a search jump. Keep feedback with the true value
    // (including units and nonlinear ranges), outside the slider's hit area.
    internal static Grid SliderReadout(Slider slider, TextBlock label, Func<bool> dragging, out Action refresh)
    {
        slider.IsThumbToolTipEnabled = false;
        var host = new Grid { MinWidth = 54, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center };
        var backplate = new Border
        {
            Style = (Style)Application.Current.Resources["DropSpaceSliderFeedbackStyle"],
            CornerRadius = new CornerRadius(6), Opacity = 0, IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(100) },
        };
        label.Margin = new Thickness(6, 3, 6, 3);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        host.Children.Add(backplate);
        host.Children.Add(label);
        void Highlight() => backplate.Opacity = dragging() || slider.FocusState == FocusState.Keyboard ? .16 : 0;
        refresh = Highlight;
        slider.GotFocus += (_, _) => Highlight();
        slider.LostFocus += (_, _) => Highlight();
        slider.Unloaded += (_, _) => backplate.Opacity = 0;
        return host;
    }

    public static TextBlock Heading(string title)
    {
        var heading = new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0),
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    public static Border Card(UIElement content) => new()
    {
        Style = (Style)Application.Current.Resources["DropSpaceCardStyle"],
        BorderThickness = new(1), CornerRadius = new(8), Padding = new(14, 4, 14, 4), Child = content,
    };

    public static Expander Details(string title, UIElement content)
    {
        var expander = new Expander
        {
            Header = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(expander, title);
        return expander;
    }

    // Respect the width of the actual settings pane, including a docked navigation
    // rail. Reflow instead of letting an Auto column squeeze the label to nothing.
    public static Grid Row(Grid row)
    {
        var control = (FrameworkElement)row.Children[1];
        if (row.Children[0] is StackPanel labels)
        {
            foreach (var label in labels.Children.OfType<TextBlock>()) label.TextWrapping = TextWrapping.Wrap;
            labels.VerticalAlignment = VerticalAlignment.Center;
            labels.Spacing = 3;
            if (labels.Children.Count > 1 && labels.Children[1] is TextBlock note)
            {
                note.FontSize = 12;
                AutomationProperties.SetHelpText(control, note.Text);
            }
        }
        else if (row.Children[0] is TextBlock title) title.TextWrapping = TextWrapping.Wrap;
        if (control is ToggleSwitch toggle)
        {
            toggle.MinWidth = 0;
            toggle.OnContent = toggle.OffContent = string.Empty;
        }
        control.VerticalAlignment = VerticalAlignment.Center;
        row.ColumnSpacing = 16;
        row.Padding = new(0, 6, 0, 6);
        var column = row.ColumnDefinitions[1];
        if (control is ComboBox combo)
        {
            column.Width = GridLength.Auto;
            combo.MinWidth = 180;
            combo.MaxWidth = 300;
            combo.HorizontalAlignment = HorizontalAlignment.Right;
        }
        var width = column.Width;
        var alignment = control.HorizontalAlignment;
        var stacked = false;
        row.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < (control is ToggleSwitch ? 240 : 468);
            if (stacked == narrow) return;
            stacked = narrow;
            if (narrow)
            {
                row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                row.RowSpacing = 6;
            }
            else row.RowDefinitions.Clear();
            column.Width = narrow ? new GridLength(0) : width;
            row.ColumnSpacing = narrow ? 0 : 16;
            Grid.SetColumn(control, narrow ? 0 : 1);
            Grid.SetRow(control, narrow ? 1 : 0);
            if (control is ComboBox choice)
            {
                choice.MinWidth = narrow ? 0 : 180;
                choice.MaxWidth = narrow ? double.PositiveInfinity : 300;
            }
            control.HorizontalAlignment = narrow && control is not ToggleSwitch ? HorizontalAlignment.Stretch : alignment;
        };
        return row;
    }
}
