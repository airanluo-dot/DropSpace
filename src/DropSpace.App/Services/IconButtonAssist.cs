using System.Numerics;
using DropSpace.App.Controls;
using DropSpace.App.ViewModels;
using DropSpace.Core.Models;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Services;

internal static class ButtonFeedback
{
    internal static Vector3KeyFrameAnimation Press(Compositor compositor, float target)
    {
        var scale = new Vector3(target, target, 1);
        var animation = compositor.CreateVector3KeyFrameAnimation();
        // Short clicks can end before a small-amplitude spring visibly
        // moves. Take part of the remaining distance on the very first frame.
        animation.SetVector3Parameter("pressed", scale);
        animation.InsertExpressionKeyFrame(0, "Lerp(this.StartingValue, pressed, 0.38)");
        using var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(.2f, .78f), new Vector2(.3f, 1));
        animation.InsertKeyFrame(1, scale, ease);
        animation.Duration = TimeSpan.FromMilliseconds(64);
        return animation;
    }

    // Start from the compositor's current scale. A small, bounded overshoot
    // gives way immediately to the next press, exit or cancellation.
    internal static Vector3KeyFrameAnimation Return(Compositor compositor, float target = 1)
    {
        using var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(.18f, .9f), new Vector2(.28f, 1.15f));
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, new Vector3(target, target, 1), ease);
        animation.Duration = TimeSpan.FromMilliseconds(164);
        return animation;
    }
}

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
        using var motion = button.IsPressed
            ? ButtonFeedback.Press(visual.Compositor, .93f)
            : ButtonFeedback.Return(visual.Compositor);
        visual.StartAnimation("Scale", motion);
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
