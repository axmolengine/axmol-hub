using System.Text.RegularExpressions;

namespace AxmolHub.Core;

public sealed partial class HubLog
{
    private readonly object gate = new();
    public string Folder { get; }
    public string FilePath { get; }
    internal enum Level { Info, Warning, Error }

    internal event Action<string, Level>? Written;
    private HubLog? _redirect;

    private readonly List<(string Message, Level Severity)> _pending = [];
    private int _pauses;

    /// <summary>Keep the active file stable without blocking UI writers across a background copy.
    /// Buffered lines flush to the replacement on success or the original log after cancellation.</summary>
    internal IDisposable PauseWrites()
    {
        lock (gate) _pauses++;
        return new WriteLease(this);
    }

    internal void RedirectTo(HubLog replacement)
    {
        lock (gate) _redirect = replacement;
    }

    private sealed class WriteLease(HubLog owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (owner.gate)
            {
                if (--owner._pauses != 0) return;
                foreach (var (message, level) in owner._pending) owner.Write(message, level);
                owner._pending.Clear();
            }
        }
    }
    public HubLog(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        FilePath = Path.Combine(folder, $"hub-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
    }
    public void Write(string message) => Write(message, null);

    internal void Write(string message, Level level) => Write(message, (Level?)level);

    // Strip only complete SGR sequences; other escapes and ordinary bracketed text are not styling.
    [GeneratedRegex(@"\x1B\[[0-9;:]*m")]
    private static partial Regex SgrSequence();

    public static string StripAnsi(string value) => value.Contains('\x1b') ? SgrSequence().Replace(value, "") : value;

    // Only explicit diagnostic headers from tools such as Clang, MSBuild, Ninja and CMake count.
    // Both output streams can contain diagnostics, and stderr alone does not make a line an error.
    [GeneratedRegex(@"^(?:[ \t]*[0-9]+>[ \t]*)?(?:(?:[a-z]:)?[^:\r\n]+(?::[0-9]+){0,2}[ \t]*:[ \t]+)?(?:(?<error>fatal error|error)|(?<warning>warning))(?:[ \t]+[a-z]+[0-9]+)?[ \t]*:|^CMake[ \t]+(?:(?<error>Error)|(?<warning>Warning))(?:[ \t(]|:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DiagnosticHeader();

    // Optional ISO-8601 timestamp written by HubLog.Write.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})[ \t]+",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex TimestampPrefix();

    // Optional leading whitespace and MSBuild parallel node prefix (e.g. "  1>").
    [GeneratedRegex(@"^[ \t]*(?:\d+>[ \t]*)?",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex MsBuildNodePrefix();

    // Line-start MSVC / MSBuild path with parentheses (handles spaces and parentheses in path):
    //   Origin(line | line,col | line-line | line,col-col | line,col,line,col)
    [GeneratedRegex(
        @"^(?<span_start>(?<path>(?:[a-z]:[\\/]|\\\\|/)?[^\r\n:*?""<>|]+?)\((?<line>\d+)(?:,(?<col>\d+)(?:-\d+|,\d+,\d+)?|-\d+)?\))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex LineStartParenLocation();

    // Line-start path with :line[:col] (handles spaces in path):
    //   file:line[:col]
    [GeneratedRegex(
        @"^(?<span_start>(?<path>(?:[a-z]:[\\/]|\\\\|/)?[^\r\n:*?""<>|]+?):(?<line>\d+)(?::(?<col>\d+))?)(?=$|[\s:,)\]])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex LineStartColonLocation();

    // Line-start diagnostic without line number (handles spaces in path):
    //   file : [Subcategory] fatal error|error|warning|note [Code]: message
    [GeneratedRegex(
        @"^(?<span_start>(?<path>(?:[a-z]:[\\/]|\\\\|/)?[^\r\n:*?""<>|]+?))[ \t]*:[ \t]*(?:[a-z][a-z0-9_ \t-]{0,30}[ \t]+)?(?:fatal[ \t]+error|error|warning|note)(?:[ \t]+[a-z]+[0-9]+)?[ \t]*:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex LineStartKeywordLocation();

    // Embedded file path anywhere in a log line (e.g. CMake "at /path/file.cmake:123 (message):",
    // "In file included from /path/file.cpp:9:", quoted paths, or bare file paths).
    [GeneratedRegex(
        @"(?:(?<quote>[""'])(?<qpath>(?:[a-z]:[\\/]|\\\\|/)?[^\r\n""'*?<>|]+?)\k<quote>(?:(?::(?<qline>\d+)(?::(?<qcol>\d+))?)|\((?<qline2>\d+)(?:,(?<qcol2>\d+)(?:-\d+|,\d+,\d+)?|-\d+)?\))?)|(?:(?<upath>(?:[a-z]:[\\/]|\\\\|/)?[^\s""'*?<>|()\[\]:,;]+)(?:(?::(?<uline>\d+)(?::(?<ucol>\d+))?)|\((?<uline2>\d+)(?:,(?<ucol2>\d+)(?:-\d+|,\d+,\d+)?|-\d+)?\))?(?=$|[\s""'(\[),;:]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EmbeddedFileLocation();

    /// <summary>
    /// Parses a log line into a file location with optional 1-based line and column numbers, supporting
    /// MSVC/MSBuild, Clang/GCC, CMake, and general lines containing a file path. Leading Hub timestamps
    /// and MSBuild parallel node prefixes are ignored.
    /// </summary>
    public static bool TryParseDiagnosticLocation(string? line, out LogDiagnosticLocation location)
    {
        location = default;
        if (string.IsNullOrWhiteSpace(line)) return false;

        var hasAnsi = line.Contains('\x1b');
        var text = hasAnsi ? StripAnsi(line) : line;

        var offset = 0;
        var timestamp = TimestampPrefix().Match(text);
        if (timestamp.Success) offset = timestamp.Length;

        var node = MsBuildNodePrefix().Match(text, offset);
        if (node.Success && node.Index == offset) offset += node.Length;
        if (offset >= text.Length) return false;

        var body = text[offset..];
        if (TryExtractLineStartLocation(body, LineStartParenLocation(), offset, hasAnsi, out location)) return true;
        if (TryExtractLineStartLocation(body, LineStartColonLocation(), offset, hasAnsi, out location)) return true;
        if (TryExtractLineStartLocation(body, LineStartKeywordLocation(), offset, hasAnsi, out location)) return true;
        return TryExtractEmbeddedLocation(body, offset, hasAnsi, out location);
    }

    private static bool TryExtractLineStartLocation(string body, Regex pattern, int bodyOffset, bool hasAnsi,
        out LogDiagnosticLocation location)
    {
        location = default;
        Match match;
        try
        {
            match = pattern.Match(body);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        if (!match.Success) return false;

        var path = match.Groups["path"].Value.Trim();
        // Relative paths at line start cannot contain spaces; otherwise prose prefixes like
        // "CMake Warning (author) at /path/file.txt:10" would be swallowed into the path.
        if (!IsRootedPath(path) && path.Any(char.IsWhiteSpace)) return false;

        var lineNumber = ParsePositiveInt(match.Groups["line"]);
        var columnNumber = lineNumber is not null ? ParsePositiveInt(match.Groups["col"]) : null;
        if (!LooksLikeFilePath(path, lineNumber is not null)) return false;

        var spanLength = hasAnsi ? 0 : match.Groups["span_start"].Value.TrimEnd().Length;
        location = new LogDiagnosticLocation(path, lineNumber, columnNumber, hasAnsi ? 0 : bodyOffset, spanLength);
        return true;
    }

    private static bool TryExtractEmbeddedLocation(string body, int bodyOffset, bool hasAnsi,
        out LogDiagnosticLocation location)
    {
        location = default;
        LogDiagnosticLocation? best = null;
        var bestScore = -1;

        try
        {
            foreach (Match match in EmbeddedFileLocation().Matches(body))
            {
                if (match.Index > 0 && body[match.Index - 1] is not (' ' or '\t' or '(' or '[' or '<' or '=' or ',' or ';' or '"' or '\''))
                    continue;

                var quoted = match.Groups["qpath"].Success;
                var rawPath = (quoted ? match.Groups["qpath"] : match.Groups["upath"]).Value.Trim().TrimEnd('.');
                var lineGroup = quoted
                    ? (match.Groups["qline"].Success ? match.Groups["qline"] : match.Groups["qline2"])
                    : (match.Groups["uline"].Success ? match.Groups["uline"] : match.Groups["uline2"]);
                var colGroup = quoted
                    ? (match.Groups["qcol"].Success ? match.Groups["qcol"] : match.Groups["qcol2"])
                    : (match.Groups["ucol"].Success ? match.Groups["ucol"] : match.Groups["ucol2"]);

                var lineNumber = ParsePositiveInt(lineGroup);
                var columnNumber = lineNumber is not null ? ParsePositiveInt(colGroup) : null;
                if (!LooksLikeFilePath(rawPath, lineNumber is not null)) continue;

                // Prefer matches with explicit line numbers, then rooted paths, then earlier matches.
                var score = (lineNumber is not null ? 4 : 0)
                            + (columnNumber is not null ? 2 : 0)
                            + (IsRootedPath(rawPath) ? 1 : 0);
                if (score <= bestScore) continue;

                bestScore = score;
                best = new LogDiagnosticLocation(
                    rawPath,
                    lineNumber,
                    columnNumber,
                    hasAnsi ? 0 : bodyOffset + match.Index,
                    hasAnsi ? 0 : match.Length);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        if (best is not { } found) return false;
        location = found;
        return true;
    }

    private static int? ParsePositiveInt(Group group)
        => group.Success
           && int.TryParse(group.Value, System.Globalization.NumberStyles.None,
               System.Globalization.CultureInfo.InvariantCulture, out var value)
           && value > 0
            ? value
            : null;

    private static bool IsRootedPath(string path)
        => (path.Length > 2 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
           || path.StartsWith('/')
           || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool LooksLikeFilePath(string path, bool hasLocation)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal))
            return false;
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
            return path.Length > 2 && path[2] is '\\' or '/';
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return path.Length > 2 && path.IndexOf('\\', 2) > 2;
        if (path.StartsWith('/'))
            return path.Length > 1 && (path.IndexOf('/', 1) > 1 || HasFileExtension(path));
        if (path.Contains('/') || path.Contains('\\'))
            return hasLocation || HasFileExtension(path);

        // Bare filename without a directory separator (e.g. "CMakeLists.txt", "Main.cs") must have a
        // letter-containing file extension so bare tool names like "cl", "LINK", or version numbers are skipped.
        return HasFileExtension(path);
    }

    private static bool HasFileExtension(string path)
    {
        var sep = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        var name = sep >= 0 ? path[(sep + 1)..] : path;
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1) return false;
        var ext = name[(dot + 1)..];
        if (ext.Length > 12) return false;
        var hasLetter = false;
        foreach (var ch in ext)
        {
            if (char.IsLetter(ch)) hasLetter = true;
            else if (!char.IsDigit(ch) && ch is not ('+' or '#' or '_')) return false;
        }
        return hasLetter;
    }

    private static Level ClassifyDiagnostic(string message)
    {
        if (!message.Contains("error", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("warning", StringComparison.OrdinalIgnoreCase)) return Level.Info;
        var match = DiagnosticHeader().Match(message);
        return match.Groups["error"].Success ? Level.Error
            : match.Success ? Level.Warning : Level.Info;
    }

    private void Write(string message, Level? explicitLevel)
    {
        message = StripAnsi(message);
        var level = explicitLevel ?? ClassifyDiagnostic(message);
        // Folded at the sink as well as at the source: this is a Hub file, and a log whose newline depends on
        // which host wrote it cannot be read side by side with one written on another.
        var line = $"{DateTimeOffset.Now:O} {TextEol.ToLf(message)}";
        lock (gate)
        {
            if (_pauses > 0) { _pending.Add((message, level)); return; }
            if (_redirect is { } replacement) { replacement.Write(message, level); return; }
            File.AppendAllText(FilePath, line + "\n");
        }
        Written?.Invoke(line, level);
    }
}

/// <summary>Parsed compiler diagnostic file location from a log line, with optional 1-based line and column.</summary>
public readonly record struct LogDiagnosticLocation(
    string FilePath,
    int? Line,
    int? Column,
    int StartIndex,
    int Length);
