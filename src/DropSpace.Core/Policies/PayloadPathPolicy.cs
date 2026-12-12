namespace DropSpace.Core.Policies;

public static class PayloadPathPolicy
{
    public static string ResolveContainedPath(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (Path.IsPathRooted(relativePath) || relativePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new InvalidDataException("Payload paths must be valid relative paths.");
        }

        // Keep a volume root fully qualified. Trimming its last separator
        // turns a Windows drive root into a drive-relative current directory.
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(relativePath, fullRoot);
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : string.Concat(fullRoot, Path.DirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (fullPath.Length <= prefix.Length || !fullPath.StartsWith(prefix, comparison))
        {
            throw new InvalidDataException("Payload path escapes the controlled root.");
        }

        return fullPath;
    }

    public static string CreateRelativePath(string kind, Guid id, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var value = id.ToString("N");
        var safeExtension = extension.StartsWith('.') ? extension : string.Concat('.', extension);
        return Path.Combine(kind, value[..2], string.Concat(value, safeExtension));
    }
}
