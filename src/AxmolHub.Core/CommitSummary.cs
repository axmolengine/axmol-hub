namespace AxmolHub.Core;

/// <summary>Parses the explicit, single-line commit summary marker used by assistant replies.</summary>
public static class CommitSummary
{
    public const string Marker = "Commit summary:";

    public static string? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string? found = null;
        var fences = new MarkdownFenceTracker();
        foreach (var line in TextEol.ToLf(text).Split('\n'))
        {
            if (fences.Advance(line) || fences.IsInsideFence) continue;

            var trimmed = line.Trim();
            if (!trimmed.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null;
            var summary = trimmed[Marker.Length..].Trim();
            if (!IsWellFormedTitle(summary)) return null;
            found = summary;
        }
        return found;
    }

    /// <summary>Returns whether a single line is a well-formed <c>Commit summary:</c> trailer.</summary>
    public static bool IsWellFormedLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        var trimmed = line.Trim();
        return trimmed.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)
            && IsWellFormedTitle(trimmed[Marker.Length..].Trim());
    }

    /// <summary>
    /// Validates a commit title (assistant-suggested or user-entered). Commit conventions differ per
    /// project, so no prefix rule applies; only what a commit object cannot carry (empty, multi-line,
    /// control characters, stray surrounding whitespace, or excessive length) is refused.
    /// </summary>
    public static bool IsWellFormedTitle(string? title)
        => !string.IsNullOrWhiteSpace(title) && title.Length <= 120
            && !title.Any(char.IsControl)
            && string.Equals(title.Trim(), title, StringComparison.Ordinal);
}

/// <summary>Tracks CommonMark backtick/tilde code fences (up to 3 leading spaces) across lines.</summary>
internal struct MarkdownFenceTracker
{
    private char _fence;
    private int _width;
    public readonly bool IsInsideFence => _fence != '\0';

    public bool Advance(string line)
    {
        var s = line.TrimStart(' ');
        if (line.Length - s.Length > 3 || s.Length < 3 || s[0] is not ('`' or '~')) return false;
        var len = s.TakeWhile(c => c == s[0]).Count();
        if (len < 3) return false;
        if (_fence == '\0') { _fence = s[0]; _width = len; }
        else if (s[0] == _fence && len >= _width && string.IsNullOrWhiteSpace(s[len..])) _fence = '\0';
        return true;
    }
}
