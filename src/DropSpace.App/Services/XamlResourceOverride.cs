using System.Collections.Concurrent;
using System.Reflection;
using DropSpace.Core.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;

namespace DropSpace.App.Services;

/// <summary>
/// Applies the selected language through the app's explicit MRT resource context after XAML has
/// created an element. It replaces WinUI's implicit x:Uid lookup, which has no usable default
/// resource context in the unpackaged app. Windows are applied directly after InitializeComponent
/// because they do not derive from DependencyObject.
/// </summary>
public sealed class XamlResourceOverride : DependencyObject
{
    private const string AutomationNameSuffix =
        ".[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name";

    private static readonly string[] LocalizedPropertyNames =
    [
        "Content",
        "Header",
        "Message",
        "PlaceholderText",
        "Subtitle",
        "Text",
        "Title",
    ];

    // Cache writable control metadata, never controls, language choices or misses.
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> LocalizableProperties = new();
    private static IAppStringLocalizer? _strings;

    public static readonly DependencyProperty UidProperty =
        DependencyProperty.RegisterAttached(
            "Uid",
            typeof(string),
            typeof(XamlResourceOverride),
            new PropertyMetadata(null, OnUidChanged));

    public static string GetUid(DependencyObject target) =>
        target.GetValue(UidProperty) as string ?? string.Empty;

    public static void SetUid(DependencyObject target, string value) =>
        target.SetValue(UidProperty, value);

    public static void Initialize(IAppStringLocalizer strings)
    {
        _strings = strings ?? throw new ArgumentNullException(nameof(strings));
    }

    /// <summary>
    /// Registers the attached property before WinUI parses any page that uses it.
    /// </summary>
    public static void RegisterDependencyProperties()
    {
        _ = UidProperty;
    }

    public static void Apply(object target, string uid)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);

        var strings = _strings;
        if (strings is null)
        {
            return;
        }

        if (target is FrameworkElement element)
        {
            element.Language = strings.Culture.Name;
            // Localized labels grow vertically instead of losing longer translations.
            if (element is Microsoft.UI.Xaml.Controls.TextBlock label)
                label.TextWrapping = TextWrapping.Wrap;
        }

        var properties = LocalizableProperties.GetOrAdd(target.GetType(), static type =>
            LocalizedPropertyNames.Select(name => type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public))
                .OfType<PropertyInfo>()
                .Where(property => property.CanWrite &&
                    (property.PropertyType == typeof(string) || property.PropertyType == typeof(object)))
                .ToArray());
        foreach (var property in properties)
            if (strings.TryGet($"{uid}.{property.Name}", out var value))
                property.SetValue(target, value);

        if (target is DependencyObject dependencyObject &&
            strings.TryGet($"{uid}{AutomationNameSuffix}", out var automationName))
        {
            AutomationProperties.SetName(dependencyObject, automationName);
        }
    }

    public static void ApplyTree(DependencyObject root)
    {
        var uid = GetUid(root);
        if (!string.IsNullOrEmpty(uid)) Apply(root, uid);
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); index++)
            ApplyTree(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index));
    }

    private static void OnUidChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is FrameworkElement element)
        {
            if (args.OldValue is string { Length: > 0 }) element.Loaded -= OnLocalizedElementLoaded;
            if (args.NewValue is string { Length: > 0 }) element.Loaded += OnLocalizedElementLoaded;
        }
        if (args.NewValue is string uid && !string.IsNullOrWhiteSpace(uid)) Apply(target, uid);
    }

    // XAML may finish assigning properties after the attached UID. Read the
    // current UID and language on each load, including recycled list buttons.
    private static void OnLocalizedElementLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element && GetUid(element) is { Length: > 0 } uid)
            Apply(element, uid);
    }
}
