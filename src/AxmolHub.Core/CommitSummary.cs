namespace AxmolHub.Core;

/// <summary>Parses the explicit, single-line commit summary marker used by assistant replies.</summary>
public static class CommitSummary
{
    public const string Marker = "Commit summary:";

    public static string? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string? found = null;
        char fence = '\0';
        var width = 0;
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var candidate = line.TrimStart(' ');
            if (line.Length - candidate.Length <= 3 && candidate.Length >= 3)
            {
                var mark = candidate[0];
                if (mark is '`' or '~')
                {
                    var length = candidate.TakeWhile(c => c == mark).Count();
                    if (length >= 3)
                    {
                        if (fence == '\0') { fence = mark; width = length; }
                        else if (mark == fence && length >= width && string.IsNullOrWhiteSpace(candidate[length..])) fence = '\0';
                        continue;
                    }
                }
            }
            if (fence != '\0') continue;

            var trimmed = line.Trim();
            if (!trimmed.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null;
            var summary = trimmed[Marker.Length..].Trim();
            if (!IsWellFormedTitle(summary)) return null;
            found = summary;
        }
        return found;
    }

    /// <summary>
    /// Validates a commit title (assistant-suggested or user-entered). Commit conventions differ per
    /// project, so no prefix rule applies; only what a commit object cannot carry (empty, multi-line,
    /// control characters, stray surrounding whitespace, or excessive length) is refused.
    /// </summary>
    public static bool IsWellFormedTitle(string? title)
        => !string.IsNullOrWhiteSpace(title) && title.Length <= 120
            && !title.Contains('\n') && !title.Contains('\r') && !title.Any(char.IsControl)
            && string.Equals(title.Trim(), title, StringComparison.Ordinal);
}
