using System.Collections.Concurrent;
using System.Globalization;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Policies;
using Microsoft.Windows.ApplicationModel.Resources;

namespace DropSpace.App.Services;

/// <summary>
/// Resource-backed bridge used by App, Core, and Infrastructure user-facing status text.
/// Resources.resw remains the single translation source for XAML and imperative code.
/// </summary>
public sealed class ResourceStringLocalizer : IAppStringLocalizer
{
    private readonly AppLanguageService _language;
    private readonly ResourceManager _resourceManager;
    private readonly IReadOnlyDictionary<string, ResourceContext> _resourceContexts;
    private readonly ResourceMap _resourceMap;
    // The packaged PRI is immutable for the process lifetime. Only cache
    // successful lookups, by actual language, so fallback never masks recovery.
    private readonly ConcurrentDictionary<(string Tag, string Key), string> _values = new();

    public ResourceStringLocalizer(AppLanguageService language)
    {
        _language = language;
        var resourceIndexPath = ResolveResourceIndexPath();

        // Unpackaged WinUI apps have no default resource view. The portable build bundles this
        // PRI beside the extracted application and resolves strings through an explicit context.
        _resourceManager = new ResourceManager(resourceIndexPath);
        _resourceContexts = AppLanguageCatalog.All.Select(item => item.Tag)
            .ToDictionary(tag => tag, tag =>
            {
                var context = _resourceManager.CreateResourceContext();
                context.QualifierValues["Language"] = tag;
                return context;
            });
        _resourceMap = _resourceManager.MainResourceMap.GetSubtree("Resources");
    }

    public CultureInfo Culture => CultureInfo.GetCultureInfo(_language.EffectiveLanguageTag);

    public string Get(string key)
    {
        if (!TryGet(key, out var value))
        {
            throw new InvalidOperationException($"Missing DropSpace localized resource '{key}'.");
        }

        return value;
    }

    public bool TryGet(string key, out string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var language = _language.EffectiveLanguageTag;
        if (TryGetInLanguage(key, language, out value)) return true;
        // Runtime fallback keeps a damaged resource from producing blank UI. The release
        // completeness gate still rejects missing translations in every required resource set.
        return language != AppLanguageService.EnglishLanguageTag &&
            TryGetInLanguage(key, AppLanguageService.EnglishLanguageTag, out value);
    }

    private bool TryGetInLanguage(string key, string tag, out string value)
    {
        if (_values.TryGetValue((tag, key), out value!)) return true;
        try
        {
            // Optional XAML properties are normally absent. A missing resource must
            // not throw a COM exception for every row that enters the viewport.
            value = _resourceMap.TryGetValue(ToResourceMapPath(key), _resourceContexts[tag])?.ValueAsString ?? string.Empty;
            if (string.IsNullOrWhiteSpace(value)) return false;
            _values.TryAdd((tag, key), value);
            return true;
        }
        catch (Exception)
        {
            value = string.Empty;
            return false;
        }
    }

    public string Format(string key, params object?[] arguments)
    {
        return string.Format(Culture, Get(key), arguments);
    }

    private static string ToResourceMapPath(string key)
    {
        if (!key.Contains('.')) return key;
        // Only separators outside an attached property's type qualifier form path segments.
        return string.Create(key.Length, key, static (path, source) =>
        {
            var bracketDepth = 0;
            for (var index = 0; index < source.Length; index++)
            {
                var character = source[index];
                if (character == '[') bracketDepth++;
                else if (character == ']' && bracketDepth > 0) bracketDepth--;

                path[index] = character == '.' && bracketDepth == 0 ? '/' : character;
            }
        });
    }

    private static string ResolveResourceIndexPath()
    {
        // Do not name this explicit, app-owned PRI "resources.pri": WinUI treats that special
        // filename as its default index and would lose the framework theme resource maps.
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "DropSpace.resources.pri");
        if (File.Exists(bundledPath))
        {
            return bundledPath;
        }

        try
        {
            var packagedPath = ResourceLoader.GetDefaultResourceFilePath();
            if (!string.IsNullOrWhiteSpace(packagedPath) && File.Exists(packagedPath))
            {
                return packagedPath;
            }
        }
        catch (Exception)
        {
            // An unpackaged app has no default resource view; its bundled PRI is the authority.
        }

        throw new FileNotFoundException(
            "DropSpace's resource index was not found next to the application.",
            bundledPath);
    }
}
