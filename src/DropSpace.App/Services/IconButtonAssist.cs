using System.Numerics;
using DropSpace.App.Controls;
using DropSpace.App.ViewModels;
using DropSpace.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Services;

/// <summary>Accessible names and native pressed-state feedback for icon-only controls.</summary>
public sealed class IconButtonAssist : DependencyObject
{
    public static readonly DependencyProperty UseAccessibleToolTipProperty = DependencyProperty.RegisterAttached(
        "UseAccessibleToolTip", typeof(bool), typeof(IconButtonAssist), new PropertyMetadata(false, OnEnabledChanged));
    private static readonly Lazy<UISettings> Preferences = new(() => new UISettings());
    private static readonly DependencyProperty RegisteredProperty = DependencyProperty.RegisterAttached(
        "Registered", typeof(bool), typeof(IconButtonAssist), new PropertyMetadata(false));
    private static readonly DependencyProperty ManagedToolTipProperty = DependencyProperty.RegisterAttached(
        "ManagedToolTip", typeof(string), typeof(IconButtonAssist), new PropertyMetadata(null));

    public static bool GetUseAccessibleToolTip(DependencyObject target) => (bool)target.GetValue(UseAccessibleToolTipProperty);
    public static void SetUseAccessibleToolTip(DependencyObject target, bool value) => target.SetValue(UseAccessibleToolTipProperty, value);

    private static void OnEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element || args.NewValue is not true) return;
        if ((bool)element.GetValue(RegisteredProperty)) { Update(element); return; }
        element.SetValue(RegisteredProperty, true);
        // All registrations are owned by the element; no global event holds retired rows alive.
        if (element is ButtonBase button)
            button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, OnPressChanged);
        element.RegisterPropertyChangedCallback(AutomationProperties.NameProperty, static (sender, _) => Update(sender));
        element.Loaded += static (sender, _) => Update((DependencyObject)sender);
        Update(element);
    }

    private static void OnPressChanged(DependencyObject sender, DependencyProperty property)
    {
        if (sender is not ButtonBase { Content: DropSpaceSymbol icon } button || !button.IsLoaded ||
            !GetUseAccessibleToolTip(button)) return;

        // Animate only the artwork. The pointer target, focus ring, and tooltip
        // keep their native size. Keyboard and lost capture use the same state.
        var visual = ElementCompositionPreview.GetElementVisual(icon);
        if (!Preferences.Value.AnimationsEnabled ||
            button.XamlRoot?.Content is FrameworkElement { DataContext: OverlayViewModel { MotionPreference: OverlayMotionPreference.Reduced } })
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }

        visual.CenterPoint = new Vector3((float)(icon.ActualWidth / 2), (float)(icon.ActualHeight / 2), 0);
        if (button.IsPressed)
        {
            visual.StopAnimation("Scale");
            visual.Scale = new Vector3(.93f, .93f, 1);
            return;
        }
        using var release = visual.Compositor.CreateSpringVector3Animation();
        release.DampingRatio = .8f;
        release.Period = TimeSpan.FromMilliseconds(150);
        release.FinalValue = Vector3.One;
        visual.StartAnimation("Scale", release);
    }

    private static void Update(DependencyObject target)
    {
        if (!GetUseAccessibleToolTip(target)) return;
        if (target is FrameworkElement element && element.GetBindingExpression(ToolTipService.ToolTipProperty) is not null) return;
        var name = AutomationProperties.GetName(target);
        if (string.IsNullOrWhiteSpace(name)) return;
        var existing = ToolTipService.GetToolTip(target);
        var managed = target.GetValue(ManagedToolTipProperty) as string;
        // Explicit tooltips (including bound descriptions) remain the owning view's choice.
        if (existing is not null && (!Equals(existing, managed) || name == managed)) return;
        ToolTipService.SetToolTip(target, name);
        target.SetValue(ManagedToolTipProperty, name);
    }
}
