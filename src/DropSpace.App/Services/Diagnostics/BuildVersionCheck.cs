using System.Reflection;

namespace DropSpace.App.Services.Diagnostics;

internal static class BuildVersionCheck
{
    internal static string Verify(string actual)
    {
        // FileVersion encodes both beta and historical preview numbers in the fourth field.
        // This expectation is independent of the UI's InformationalVersion parsing and formatting.
        var fileVersion = typeof(ReleaseBuildInfo).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!Version.TryParse(fileVersion, out var version) || version.Revision < 0)
            throw new InvalidOperationException($"Expected a four-part application FileVersion, got '{fileVersion}'.");

        var expected = version.Revision == 0
            ? version.ToString(3)
            : $"{version.ToString(version.Build == 0 ? 2 : 3)} Beta{version.Revision}";
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"UI version mismatch for FileVersion {fileVersion}: expected '{expected}', got '{actual}'.");

        return $"UI version '{actual}' matches FileVersion {fileVersion}";
    }
}
