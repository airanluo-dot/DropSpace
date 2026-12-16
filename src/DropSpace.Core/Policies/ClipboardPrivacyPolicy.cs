namespace DropSpace.Core.Policies;

public static class ClipboardPrivacyPolicy
{
    // A copied provider token can arrive *before* the settings editor opens.
    // Skip only standalone credential shapes, never prose, snippets or
    // ordinary text mentioning a service. Do not inspect the credential vault.
    public static bool IsStandaloneServiceKey(string text)
    {
        var value = text.AsSpan().Trim();
        if (value.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) value = value[14..].TrimStart();
        var bearer = value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        if (bearer) value = value[7..].TrimStart();
        if (value.Length is < 20 or > 2560) return false;
        if (!bearer && !value.StartsWith("sk-", StringComparison.Ordinal) &&
            !value.StartsWith("AIza", StringComparison.Ordinal) &&
            !(value.Length >= 49 && value[32] == '.' && value[..32].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0))
            return false;
        foreach (var ch in value)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.' or '+' or '/' or '=')) return false;
        return true;
    }
}
