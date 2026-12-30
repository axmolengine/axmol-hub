using System.Text;
using System.Text.RegularExpressions;

namespace AxmolHub.Core;

public enum SkillSource { BuiltIn, Global }

public sealed record SkillEntry(
    string Id,
    string Description,
    SkillSource Source,
    string? DirectoryPath,
    bool Enabled,
    bool Shadowed,
    IReadOnlyList<string> ResourceFiles);

public sealed record SkillImportResult(bool Imported, string SkillId, string Message, bool AlreadyExists = false);

public sealed record SkillMetadata(string? Name, string Description);

/// <summary>
/// Single source of truth for pluggable Agent Skills: discovery across global
/// (<c>&lt;data-root&gt;/ai/skills/</c>) and built-in skills, frontmatter parsing,
/// read-only access to supporting text files, and safe global install/delete.
/// </summary>
public static partial class SkillStore
{
    public const string SkillFileName = "SKILL.md";
    public const int MaxSkillIdLength = 64;
    public const int MaxReadFileBytes = 128 * 1024;
    public const int MaxIndexCharacters = 3072;
    public const int MaxListedSkills = 40;
    public const int MaxResourceFiles = 50;
    public const int MaxImportFiles = 200;
    public const long MaxImportBytes = 10L * 1024 * 1024;
    private const int MaxDescriptionLength = 240;

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SkillIdRegex();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonIdCharsRegex();

    public static string? GlobalRoot(string? dataRoot)
        => string.IsNullOrWhiteSpace(dataRoot) ? null : Path.Combine(dataRoot, "ai", "skills");

    public static bool IsValidSkillId(string? id)
        => !string.IsNullOrEmpty(id)
           && id.Length <= MaxSkillIdLength
           && !string.Equals(id, "list", StringComparison.Ordinal)
           && SkillIdRegex().IsMatch(id);

    public static string? SanitizeSkillId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var slug = NonIdCharsRegex().Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > MaxSkillIdLength) slug = slug[..MaxSkillIdLength].TrimEnd('-');
        return IsValidSkillId(slug) ? slug : null;
    }

    public static List<string> NormalizeDisabledIds(IEnumerable<string>? ids)
    {
        if (ids is null) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var raw in ids)
        {
            var id = raw?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(id) && seen.Add(id)) result.Add(id);
        }
        return result;
    }

    public static SkillMetadata ParseSkillMarkdown(string markdown)
    {
        var text = TextEol.ToLf(markdown);
        string? name = null;
        var description = "";
        var body = text;

        if (text.StartsWith("---\n", StringComparison.Ordinal))
        {
            var closeIdx = FindFrontmatterEnd(text);
            if (closeIdx >= 0)
            {
                var frontmatter = closeIdx > 4 ? text[4..closeIdx] : "";
                body = text[(closeIdx + 4)..].TrimStart('\n');
                (name, description) = ParseFrontmatter(frontmatter);
            }
        }

        description = description.Length == 0 ? FirstParagraph(body) : CollapseWhitespace(description);
        return new SkillMetadata(name, description);
    }

    /// <summary>Scans the global skills directory; pass <paramref name="includeResources"/> only for management UI.</summary>
    public static IReadOnlyList<SkillEntry> ScanGlobal(string? dataRoot, bool includeResources = false)
        => GlobalRoot(dataRoot) is { } root ? [.. ScanDirectory(root, includeResources)] : [];

    public static IReadOnlyList<SkillEntry> DiscoverEffective(WorkspaceToolScope scope, bool includeAxmolBuiltIns)
        => EffectiveOf(ApplyState(
            ScanGlobal(scope.DataRoot),
            includeAxmolBuiltIns,
            scope.DisabledSkills?.Invoke()));

    public static IReadOnlyList<SkillEntry> ApplyState(
        IReadOnlyList<SkillEntry> globalEntries, bool includeAxmolBuiltIns, IReadOnlyList<string>? disabledIds)
    {
        var disabled = disabledIds is { Count: > 0 }
            ? new HashSet<string>(disabledIds, StringComparer.OrdinalIgnoreCase)
            : [];
        var claimedIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<SkillEntry>(globalEntries.Count + AxmolSkillCatalog.All.Count);

        void Add(SkillEntry entry)
        {
            // Shadowing reflects source precedence (Global > BuiltIn) independently of enable/disable state.
            var enabled = !disabled.Contains(entry.Id);
            var shadowed = !claimedIds.Add(entry.Id);
            result.Add(entry with { Enabled = enabled, Shadowed = shadowed });
        }

        foreach (var entry in globalEntries) Add(entry);
        // General built-ins apply to every workspace; the Axmol workflows only to an Axmol workspace.
        foreach (var builtIn in AxmolSkillCatalog.ForWorkspace(includeAxmolBuiltIns).OrderBy(e => e.Id, StringComparer.Ordinal))
            Add(new SkillEntry(builtIn.Id, builtIn.Summary, SkillSource.BuiltIn, null, true, false, []));
        return result;
    }

    public static string BuildPromptSection(WorkspaceToolScope scope, bool includeAxmolBuiltIns)
        => BuildPromptSection(ScanGlobal(scope.DataRoot), includeAxmolBuiltIns, scope.DisabledSkills?.Invoke());

    public static string BuildPromptSection(
        IReadOnlyList<SkillEntry> globalEntries, bool includeAxmolBuiltIns, IReadOnlyList<string>? disabledIds)
    {
        var skills = EffectiveOf(ApplyState(globalEntries, includeAxmolBuiltIns, disabledIds));
        if (skills.Count == 0) return "";

        var builder = new StringBuilder("\n\n# Available skills\n")
            .Append("Call `skill_read(id=\"<id>\")` when a task matches a skill below; ")
            .Append("call `skill_read(id=\"<id>\", path=\"<relative-path>\")` to read supporting text files listed by that skill.\n");

        var shown = 0;
        var baseLen = builder.Length;
        foreach (var skill in skills)
        {
            if (shown >= MaxListedSkills) break;
            var line = $"- {skill.Id} ({SourceLabel(skill.Source)}): {Truncate(skill.Description, MaxDescriptionLength)}\n";
            if (shown > 0 && builder.Length - baseLen + line.Length > MaxIndexCharacters) break;
            builder.Append(line);
            shown++;
        }

        if (shown < skills.Count)
            builder.Append($"…(+{skills.Count - shown} more; call skill_read(id=\"list\"))");
        return builder.ToString().TrimEnd();
    }

    public static string FormatList(IReadOnlyList<SkillEntry> entries)
        => entries.Count == 0
            ? "No skills are currently enabled."
            : "Available skills (pass exact ID to skill_read):\n"
              + string.Join('\n', entries.Select(e => $"- {e.Id} ({SourceLabel(e.Source)}): {Truncate(e.Description, MaxDescriptionLength)}"));

    public static bool TryRead(
        WorkspaceToolScope scope,
        bool includeAxmolBuiltIns,
        string id,
        string? relativePath,
        out SkillEntry? matched,
        out string content,
        out string error,
        out IReadOnlyList<SkillEntry>? availableOnUnknown)
    {
        matched = null;
        content = "";
        availableOnUnknown = null;
        var normalizedId = (id ?? "").Trim();
        var all = ApplyState(
            ScanGlobal(scope.DataRoot),
            includeAxmolBuiltIns,
            scope.DisabledSkills?.Invoke());

        var candidate = all.FirstOrDefault(e => string.Equals(e.Id, normalizedId, StringComparison.Ordinal) && !e.Shadowed)
            ?? all.FirstOrDefault(e => string.Equals(e.Id, normalizedId, StringComparison.OrdinalIgnoreCase));
        if (candidate is null)
        {
            error = $"Refused: unknown skill '{normalizedId}'.";
            availableOnUnknown = EffectiveOf(all);
            return false;
        }
        if (!candidate.Enabled)
        {
            error = $"Refused: skill '{candidate.Id}' is disabled in Settings.";
            return false;
        }
        if (!string.Equals(candidate.Id, normalizedId, StringComparison.Ordinal))
        {
            error = $"Refused: unknown skill '{normalizedId}'. Pass exact lowercase ID '{candidate.Id}'.";
            availableOnUnknown = EffectiveOf(all);
            return false;
        }

        matched = candidate;
        var rel = NormalizeRelativePath(relativePath);
        if (matched.Source == SkillSource.BuiltIn)
        {
            if (rel.Length > 0)
            {
                error = $"Refused: built-in skill '{matched.Id}' has no supporting subfile '{rel}'.";
                return false;
            }
            if (!AxmolSkillCatalog.TryRead(matched.Id, out content))
            {
                error = $"Refused: could not read built-in skill '{matched.Id}'.";
                return false;
            }
            error = "";
            return true;
        }

        var skillDir = matched.DirectoryPath!;
        if (!Directory.Exists(skillDir) || HasReparsePoint(skillDir, skillDir))
        {
            error = $"Refused: skill directory for '{matched.Id}' is unavailable or linked.";
            return false;
        }

        if (rel.Length == 0)
        {
            var skillFile = Path.Combine(skillDir, SkillFileName);
            if (!TryReadSafeText(skillDir, skillFile, out content, out error)) return false;
            var resources = ListResourceFiles(skillDir);
            if (resources.Count > 0)
            {
                content += "\n\nSupporting files (read via skill_read(id=\"" + matched.Id + "\", path=\"...\")):\n"
                    + string.Join('\n', resources.Select(f => "- " + f));
            }
            return true;
        }

        string fullPath;
        try
        {
            fullPath = PackageInstaller.SafePath(skillDir, rel);
        }
        catch (InvalidDataException)
        {
            error = $"Refused: '{rel}' escapes the skill directory.";
            return false;
        }

        if (!WorkspacePaths.IsTextFile(Path.GetFileName(fullPath)))
        {
            error = $"Refused: '{rel}' is not a supported text file.";
            return false;
        }

        return TryReadSafeText(skillDir, fullPath, out content, out error);
    }

    internal sealed record ImportCandidateInspection(
        string SkillId,
        string Description,
        string NormalizedSkillMarkdown,
        string CandidateRoot,
        IReadOnlyList<(string Full, string Relative)> Files,
        long TotalBytes);

    internal static bool TryInspectImportDirectory(
        string sourceDirectory,
        string? fallbackIdSource,
        out ImportCandidateInspection? inspection,
        out string error,
        bool allowUnwrapSingleChild = true)
    {
        inspection = null;
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            error = "Selected folder does not exist.";
            return false;
        }

        var sourceFull = Path.GetFullPath(sourceDirectory);
        if (IsReparsePoint(sourceFull))
        {
            error = "Symlinked folders are not supported.";
            return false;
        }

        var candidate = allowUnwrapSingleChild
            ? ResolveSkillRoot(sourceFull)
            : File.Exists(Path.Combine(sourceFull, SkillFileName)) ? sourceFull : null;
        if (candidate is null)
        {
            error = $"Selected folder must contain {SkillFileName}.";
            return false;
        }

        var skillFile = Path.Combine(candidate, SkillFileName);
        if (IsReparsePoint(skillFile))
        {
            error = $"{SkillFileName} cannot be a symlink.";
            return false;
        }

        var snapshot = TextFile.Read(skillFile, MaxReadFileBytes);
        if (snapshot.State != TextFileState.Text)
        {
            error = $"{SkillFileName} must be readable text under {MaxReadFileBytes / 1024} KiB.";
            return false;
        }

        var normalizedSkill = TextEol.ToLf(snapshot.Text);
        if (Encoding.UTF8.GetByteCount(normalizedSkill) > MaxReadFileBytes)
        {
            error = $"{SkillFileName} exceeds {MaxReadFileBytes / 1024} KiB after UTF-8 conversion.";
            return false;
        }

        var meta = ParseSkillMarkdown(normalizedSkill);
        var idFallback = string.Equals(candidate, sourceFull, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(fallbackIdSource)
            ? fallbackIdSource
            : Path.GetFileName(candidate);
        var resolvedId = IsValidSkillId(meta.Name) ? meta.Name : SanitizeSkillId(idFallback);
        if (resolvedId is null)
        {
            error = "Could not derive a valid kebab-case skill ID from frontmatter name or folder name.";
            return false;
        }

        var files = new List<(string Full, string Relative)>();
        if (!CollectImportFiles(candidate, files, out var totalBytes, out error))
            return false;

        inspection = new ImportCandidateInspection(resolvedId, meta.Description, normalizedSkill, candidate, files, totalBytes);
        error = "";
        return true;
    }

    public static SkillImportResult ImportFolder(
        string dataRoot, string sourceDirectory, string? expectedOverwriteId = null, string? fallbackIdSource = null)
        => ImportFolderCore(dataRoot, sourceDirectory, expectedOverwriteId, fallbackIdSource, protectedSourcePath: null);

    private static SkillImportResult ImportFolderCore(
        string dataRoot, string sourceDirectory, string? expectedOverwriteId, string? fallbackIdSource, string? protectedSourcePath)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return new(false, "", "No data root configured.");

        string? staging = null;
        var skillId = "";
        try
        {
            if (!TryInspectImportDirectory(sourceDirectory, fallbackIdSource, out var inspected, out var inspectError))
                return new(false, "", inspectError);

            var sourceFull = Path.GetFullPath(sourceDirectory);
            var candidate = inspected!.CandidateRoot;
            var normalizedSkill = inspected.NormalizedSkillMarkdown;
            var files = inspected.Files;
            skillId = inspected.SkillId;

            var skillsRoot = GlobalRoot(dataRoot)!;
            Directory.CreateDirectory(skillsRoot);
            if (IsReparsePoint(skillsRoot))
                return new(false, skillId, "Global skills directory cannot be a symlink.");

            var target = PackageInstaller.SafePath(skillsRoot, skillId);
            if (IsSameOrInside(candidate, target)
                || IsSameOrInside(sourceFull, target)
                || (protectedSourcePath is not null && IsSameOrInside(protectedSourcePath, target)))
                return new(false, skillId, $"Skill '{skillId}' is already installed in this folder. Move the source outside the target directory or refresh instead.");

            var allowOverwrite = expectedOverwriteId is not null
                && string.Equals(expectedOverwriteId, skillId, StringComparison.Ordinal);
            if (expectedOverwriteId is not null && !allowOverwrite)
                return new(false, skillId, $"Skill ID changed from '{expectedOverwriteId}' to '{skillId}' before overwrite. Retry the import.");
            if (Directory.Exists(target) && !allowOverwrite)
                return new(false, skillId, $"Skill '{skillId}' already exists.", AlreadyExists: true);

            staging = Path.Combine(skillsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            // Always write the validated SKILL.md snapshot directly so a concurrent deletion cannot publish a skill without SKILL.md.
            File.WriteAllText(Path.Combine(staging, SkillFileName), normalizedSkill, new UTF8Encoding(false));
            foreach (var (full, relative) in files)
            {
                if (string.Equals(relative, SkillFileName, StringComparison.OrdinalIgnoreCase)) continue;
                var dest = PackageInstaller.SafePath(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(full, dest, overwrite: false);
            }

            if (allowOverwrite && Directory.Exists(target))
            {
                var backup = Path.Combine(skillsRoot, ".backup-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, backup);
                try { Directory.Move(staging, target); }
                catch { Directory.Move(backup, target); throw; }
                TryDeleteDirectory(backup);
            }
            else
            {
                // Atomic no-replace rename prevents overwriting a skill created concurrently after the check above.
                FileOperation.RenameNoReplace(staging, target, directory: true);
            }

            return new(true, skillId, $"Installed skill '{skillId}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return new(false, skillId, $"Failed to install skill: {ex.Message}");
        }
        finally
        {
            if (staging is not null) TryDeleteDirectory(staging);
        }
    }

    public static SkillImportResult ImportZip(string dataRoot, string zipPath, string? expectedOverwriteId = null)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            return new(false, "", "Selected ZIP archive does not exist.");

        var tempDir = Path.Combine(Path.GetTempPath(), "axmolhub-skill-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            PackageInstaller.ExtractSafely(
                zipPath,
                tempDir,
                maxExpandedBytes: MaxImportBytes,
                maxEntries: MaxImportFiles,
                skipEntry: IsIgnoredArchiveEntry,
                skipSymlinks: true);
            return ImportFolderCore(dataRoot, tempDir, expectedOverwriteId, Path.GetFileNameWithoutExtension(zipPath), protectedSourcePath: zipPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(false, "", $"Failed to extract skill archive: {ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public static async Task<FileOperationResult> DeleteGlobalAsync(
        string dataRoot, string skillId, bool useRecycleBin = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !IsValidSkillId(skillId))
            return new(FileOperationResultKind.Failed, "Invalid skill ID or data root.");

        var skillsRoot = GlobalRoot(dataRoot)!;
        var target = PackageInstaller.SafePath(skillsRoot, skillId);
        if (!Directory.Exists(target))
            return new(FileOperationResultKind.Failed, $"Skill '{skillId}' was not found.");
        if (HasReparsePoint(skillsRoot, target))
            return new(FileOperationResultKind.Failed, "Refused: skill path contains a symlink.");

        return await FileOperation.DeleteAsync(target, useRecycleBin, cancellationToken);
    }

    public static IReadOnlyList<string> ListResourceFiles(string skillDir)
    {
        if (!Directory.Exists(skillDir) || IsReparsePoint(skillDir)) return [];

        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(skillDir);

        while (pending.Count > 0 && files.Count < MaxResourceFiles)
        {
            var dir = pending.Pop();
            IEnumerable<string> subDirs;
            IEnumerable<string> dirFiles;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir).OrderByDescending(v => v, StringComparer.OrdinalIgnoreCase);
                dirFiles = Directory.EnumerateFiles(dir).OrderBy(v => v, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || WorkspacePaths.IsExcludedDirectory(name) || IsReparsePoint(sub)) continue;
                pending.Push(sub);
            }

            foreach (var file in dirFiles)
            {
                if (files.Count >= MaxResourceFiles) break;
                var name = Path.GetFileName(file);
                if (name.StartsWith('.') || IsReparsePoint(file) || !WorkspacePaths.IsTextFile(name)) continue;
                var relative = Path.GetRelativePath(skillDir, file).Replace('\\', '/');
                if (string.Equals(relative, SkillFileName, StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(relative);
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static IReadOnlyList<SkillEntry> EffectiveOf(IReadOnlyList<SkillEntry> all)
        => all.Where(e => e.Enabled && !e.Shadowed).ToArray();

    private static IEnumerable<SkillEntry> ScanDirectory(string root, bool includeResources)
    {
        if (!Directory.Exists(root) || IsReparsePoint(root)) yield break;

        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            var id = Path.GetFileName(dir);
            if (!IsValidSkillId(id)) continue;

            SkillEntry? entry;
            try
            {
                if (IsReparsePoint(dir)) continue;
                var skillFile = Path.Combine(dir, SkillFileName);
                if (!File.Exists(skillFile) || IsReparsePoint(skillFile)) continue;

                var snapshot = TextFile.Read(skillFile, MaxReadFileBytes);
                if (snapshot.State != TextFileState.Text) continue;

                var meta = ParseSkillMarkdown(snapshot.Text);
                var resources = includeResources ? ListResourceFiles(dir) : [];
                entry = new SkillEntry(id, meta.Description, SkillSource.Global, dir, true, false, resources);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                continue;
            }
            yield return entry;
        }
    }

    private static bool TryReadSafeText(string root, string fullPath, out string content, out string error)
    {
        content = "";
        if (!File.Exists(fullPath))
        {
            error = $"Refused: file not found '{Path.GetRelativePath(root, fullPath).Replace('\\', '/')}'.";
            return false;
        }
        if (HasReparsePoint(root, fullPath))
        {
            error = "Refused: symlinks are not allowed inside skill directories.";
            return false;
        }

        var snapshot = TextFile.Read(fullPath, MaxReadFileBytes);
        switch (snapshot.State)
        {
            case TextFileState.Text:
                content = TextEol.ToLf(snapshot.Text);
                error = "";
                return true;
            case TextFileState.TooLarge:
                error = $"Refused: file exceeds {MaxReadFileBytes / 1024} KiB limit.";
                return false;
            default:
                error = "Refused: file is not readable UTF-8 text.";
                return false;
        }
    }

    private static string? ResolveSkillRoot(string sourceFull)
    {
        if (File.Exists(Path.Combine(sourceFull, SkillFileName))) return sourceFull;

        var children = Directory.GetFileSystemEntries(sourceFull)
            .Where(p => !Path.GetFileName(p).StartsWith('.') && !string.Equals(Path.GetFileName(p), "__MACOSX", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (children.Length == 1 && Directory.Exists(children[0]) && !IsReparsePoint(children[0])
            && File.Exists(Path.Combine(children[0], SkillFileName)))
            return children[0];
        return null;
    }

    private static bool CollectImportFiles(string root, List<(string Full, string Relative)> files, out long totalBytes, out string error)
    {
        totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsReparsePoint(sub)) { error = $"Symlinked directory '{name}' is not supported."; return false; }
                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsReparsePoint(file)) { error = $"Symlinked file '{name}' is not supported."; return false; }
                if (files.Count >= MaxImportFiles) { error = $"Skill exceeds maximum file count ({MaxImportFiles})."; return false; }
                totalBytes = checked(totalBytes + new FileInfo(file).Length);
                if (totalBytes > MaxImportBytes) { error = $"Skill exceeds maximum size ({MaxImportBytes / (1024 * 1024)} MiB)."; return false; }
                files.Add((file, Path.GetRelativePath(root, file).Replace('\\', '/')));
            }
        }

        error = "";
        return true;
    }

    private static bool IsSameOrInside(string candidatePath, string targetPath)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var cand = ResolveRealPath(candidatePath);
        var targ = ResolveRealPath(targetPath);
        return string.Equals(cand, targ, comparison)
               || cand.StartsWith(targ + Path.DirectorySeparatorChar, comparison);
    }

    private static string ResolveRealPath(string path, int linkDepth = 0)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent) || parent == full) return full;

        var combined = Path.Combine(ResolveRealPath(parent, linkDepth), Path.GetFileName(full));
        if (linkDepth >= 16) return combined;
        try
        {
            FileSystemInfo? info = Directory.Exists(combined)
                ? new DirectoryInfo(combined)
                : File.Exists(combined) ? new FileInfo(combined) : null;
            if (info?.ResolveLinkTarget(returnFinalTarget: true) is { FullName: var linkTarget })
                return ResolveRealPath(linkTarget, linkDepth + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        return combined;
    }

    private static bool HasReparsePoint(string root, string path)
        => IsReparsePoint(path) || WorkspacePaths.ContainsReparsePoint(path, root);

    internal static bool IsIgnoredArchiveEntry(string normalizedName)
        => normalizedName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
           || string.Equals(Path.GetFileName(normalizedName.TrimEnd('/')), ".DS_Store", StringComparison.OrdinalIgnoreCase)
           || normalizedName.Split('/').Any(seg => string.Equals(seg, ".git", StringComparison.OrdinalIgnoreCase));

    internal static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string SourceLabel(SkillSource source) => source == SkillSource.Global ? "global" : "built-in";

    private static string NormalizeRelativePath(string? path)
    {
        var p = (path ?? "").Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p;
    }

    private static int FindFrontmatterEnd(string text)
    {
        var idx = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var after = idx + 4;
            if (after >= text.Length || text[after] == '\n') return idx;
            idx = text.IndexOf("\n---", after, StringComparison.Ordinal);
        }
        return -1;
    }

    private static (string? Name, string Description) ParseFrontmatter(string frontmatter)
    {
        string? name = null;
        var description = "";
        var lines = frontmatter.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (value is ">" or ">-" or "|" or "|-" or "|+")
            {
                var block = new List<string>();
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    var trimmed = lines[++i].Trim();
                    if (trimmed.Length > 0) block.Add(trimmed);
                }
                value = string.Join(' ', block);
            }
            else
            {
                value = Unquote(value);
            }

            if (key == "name") name = value.Trim();
            else if (key == "description") description = value.Trim();
        }
        return (name, description);
    }

    private static string Unquote(string value)
        => value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            ? value[1..^1]
            : value;

    private static string FirstParagraph(string body)
    {
        var para = new List<string>();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (para.Count > 0) break;
                continue;
            }
            if (line.StartsWith('#') && para.Count == 0) continue;
            para.Add(line);
        }
        return Truncate(CollapseWhitespace(string.Join(' ', para)), MaxDescriptionLength);
    }

    private static string Truncate(string text, int max)
        => text.Length > max ? text[..(max - 1)] + "…" : text;

    private static string CollapseWhitespace(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
