using System.Text;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

/// <summary>Per-directory .gitignore and .git/info/exclude evaluator for shallow tree dimming and non-Git search
/// pruning. Rules are cached per directory, reset at nested repository boundaries, and inherited in order; ignored
/// parents take precedence over descendant exceptions, matching Git.</summary>
public sealed class WorkspaceIgnoreRules
{
    private sealed record Rule(string Base, Regex Pattern, bool DirectoryOnly, bool Negated);
    private sealed record PreparedRule(Regex Pattern, string Prefix, bool DirectoryOnly, bool Negated);

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static RegexOptions RuleRegexOptions => OperatingSystem.IsWindows()
        ? RegexOptions.CultureInvariant | RegexOptions.IgnoreCase : RegexOptions.CultureInvariant;

    private readonly WorkspaceToolScope _scope;
    private readonly string _root;
    private readonly object _gate = new();
    private readonly Dictionary<string, IReadOnlyList<Rule>> _rules = new(PathComparer);
    private readonly Dictionary<string, bool> _nestedGitRoot = new(PathComparer);

    public WorkspaceIgnoreRules(WorkspaceToolScope scope, string root)
    {
        _scope = scope;
        _root = Path.GetFullPath(Path.TrimEndingDirectorySeparator(root));
    }

    public bool IsIgnored(string path, bool isDirectory)
    {
        var full = Path.GetFullPath(Path.TrimEndingDirectorySeparator(path));
        if (PathComparer.Equals(full, _root)) return false;
        var relative = Path.GetRelativePath(_root, full).Replace(Path.DirectorySeparatorChar, '/');
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)) return true;
        var parts = relative.Split('/');
        var folder = _root;
        var inherited = new List<Rule>();
        lock (_gate)
        {
            for (var index = 0; index < parts.Length; index++)
            {
                if (index > 0 && IsNestedGitRootLocked(folder)) inherited.Clear();
                inherited.AddRange(RulesInLocked(folder));
                var current = Path.Combine(folder, parts[index]);
                var directory = index < parts.Length - 1 || isDirectory;
                if (MatchesLocked(inherited, current, directory)) return true;
                folder = current;
            }
        }
        return false;
    }

    /// <summary>Builds a lock-free matcher for direct children of <paramref name="directory"/> by walking ancestors
    /// once. If the directory itself sits inside an ignored parent, every child is reported as ignored.</summary>
    public Func<string, bool, bool> ForDirectory(string directory)
    {
        var full = Path.GetFullPath(Path.TrimEndingDirectorySeparator(directory));
        var relative = Path.GetRelativePath(_root, full).Replace(Path.DirectorySeparatorChar, '/');
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
            return static (_, _) => false;

        List<Rule> inherited;
        lock (_gate)
        {
            inherited = new List<Rule>(RulesInLocked(_root));
            var folder = _root;
            if (relative != ".")
            {
                var parts = relative.Split('/');
                for (var index = 0; index < parts.Length; index++)
                {
                    var current = Path.Combine(folder, parts[index]);
                    if (MatchesLocked(inherited, current, isDirectory: true))
                        return static (_, _) => true;
                    folder = current;
                    if (IsNestedGitRootLocked(folder)) inherited.Clear();
                    inherited.AddRange(RulesInLocked(folder));
                }
            }
        }

        if (inherited.Count == 0) return static (_, _) => false;

        var prepared = new PreparedRule[inherited.Count];
        for (var i = 0; i < inherited.Count; i++)
        {
            var rule = inherited[i];
            var relBase = Path.GetRelativePath(rule.Base, full).Replace(Path.DirectorySeparatorChar, '/');
            var prefix = relBase == "." ? "" : relBase + "/";
            prepared[i] = new PreparedRule(rule.Pattern, prefix, rule.DirectoryOnly, rule.Negated);
        }

        return (childPath, isDirectory) =>
        {
            var name = Path.GetFileName(childPath);
            var ignored = false;
            foreach (var rule in prepared)
            {
                if (rule.DirectoryOnly && !isDirectory) continue;
                var within = rule.Prefix.Length == 0 ? name : rule.Prefix + name;
                try
                {
                    if (rule.Pattern.IsMatch(within)) ignored = !rule.Negated;
                }
                catch (RegexMatchTimeoutException) { }
            }
            return ignored;
        };
    }

    private static bool MatchesLocked(List<Rule> inherited, string path, bool isDirectory)
    {
        var ignored = false;
        foreach (var rule in inherited)
        {
            if (rule.DirectoryOnly && !isDirectory) continue;
            var within = Path.GetRelativePath(rule.Base, path).Replace(Path.DirectorySeparatorChar, '/');
            try
            {
                if (rule.Pattern.IsMatch(within)) ignored = !rule.Negated;
            }
            catch (RegexMatchTimeoutException) { }
        }
        return ignored;
    }

    private bool IsNestedGitRootLocked(string directory)
    {
        if (PathComparer.Equals(directory, _root)) return false;
        if (_nestedGitRoot.TryGetValue(directory, out var cached)) return cached;
        var gitPath = Path.Combine(directory, ".git");
        var isRepo = Directory.Exists(gitPath) || File.Exists(gitPath);
        _nestedGitRoot[directory] = isRepo;
        return isRepo;
    }

    private IReadOnlyList<Rule> RulesInLocked(string directory)
    {
        if (_rules.TryGetValue(directory, out var cached)) return cached;
        var result = new List<Rule>();
        _rules[directory] = result;

        // Load repo-local excludes before .gitignore so .gitignore can negate them, matching Git precedence.
        if (PathComparer.Equals(directory, _root) || IsNestedGitRootLocked(directory))
            LoadGitInfoExclude(directory, result);

        var file = WorkspacePaths.ResolveRead(_scope.Sandbox, Path.Combine(directory, ".gitignore"), _scope.Guards);
        if (file.IsAllowed) LoadRuleFile(directory, file.Full, result);
        return result;
    }

    private static void LoadGitInfoExclude(string directory, List<Rule> target)
    {
        try
        {
            var gitDir = new DirectoryInfo(Path.Combine(directory, ".git"));
            if (!gitDir.Exists || gitDir.LinkTarget is not null || (gitDir.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var infoDir = new DirectoryInfo(Path.Combine(gitDir.FullName, "info"));
            if (!infoDir.Exists || infoDir.LinkTarget is not null || (infoDir.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var exclude = new FileInfo(Path.Combine(infoDir.FullName, "exclude"));
            if (!exclude.Exists || exclude.LinkTarget is not null) return;
            LoadRuleFile(directory, exclude.FullName, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void LoadRuleFile(string baseDirectory, string ruleFilePath, List<Rule> target)
    {
        try
        {
            foreach (var line in File.ReadLines(ruleFilePath))
            {
                var pattern = TrimTrailingSpaces(line);
                if (pattern.Length == 0 || pattern[0] == '#') continue;
                var negated = pattern[0] == '!';
                if (negated) pattern = pattern[1..];
                var directoryOnly = pattern.EndsWith('/');
                if (directoryOnly) pattern = pattern[..^1];
                var anchored = pattern.StartsWith('/') || pattern.Contains('/');
                pattern = pattern.TrimStart('/');
                if (pattern.Length == 0) continue;
                try
                {
                    target.Add(new(baseDirectory, new Regex((anchored ? "^" : "(?:^|/)") + Glob(pattern) + "$",
                        RuleRegexOptions, TimeSpan.FromMilliseconds(50)), directoryOnly, negated));
                }
                catch (ArgumentException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static string TrimTrailingSpaces(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ')
        {
            var escapes = 0;
            for (var at = end - 2; at >= 0 && line[at] == '\\'; at--) escapes++;
            if (escapes % 2 != 0) break;
            end--;
        }
        return line[..end];
    }

    private static string Glob(string pattern)
    {
        var text = new StringBuilder();
        for (var index = 0; index < pattern.Length; index++)
        {
            var c = pattern[index];
            if (c == '\\' && index + 1 < pattern.Length) text.Append(Regex.Escape(pattern[++index].ToString()));
            else if (c == '*')
            {
                var start = index;
                while (index + 1 < pattern.Length && pattern[index + 1] == '*') index++;
                var deep = index > start && (start == 0 || pattern[start - 1] == '/')
                    && (index + 1 == pattern.Length || pattern[index + 1] == '/');
                if (deep && index + 1 < pattern.Length) { text.Append("(?:.*/)?"); index++; }
                else text.Append(deep ? ".*" : "[^/]*");
            }
            else if (c == '?') text.Append("[^/]");
            else if (c == '[' && pattern.IndexOf(']', index + 1) is var close && close > index + 1)
            {
                var range = pattern[(index + 1)..close];
                text.Append("(?!/)[");
                if (range[0] is '!' or '^') { text.Append('^'); range = range[1..]; }
                text.Append(range.Replace("\\", "\\\\")).Append(']');
                index = close;
            }
            else text.Append(Regex.Escape(c.ToString()));
        }
        return text.ToString();
    }
}
