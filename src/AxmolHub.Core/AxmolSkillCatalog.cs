namespace AxmolHub.Core;

/// <summary>One built-in skill. <paramref name="AxmolWorkspaceOnly"/> entries are injected only inside Axmol
/// workspaces; the rest apply to any workspace.</summary>
public sealed record AxmolSkillEntry(string Id, string Title, string Summary, bool AxmolWorkspaceOnly = true);

/// <summary>Single catalog of built-in skills embedded in Hub Core: general workflow skills plus the Axmol v2/v3 ones.</summary>
public static class AxmolSkillCatalog
{
    public static IReadOnlyList<AxmolSkillEntry> All { get; } =
    [
        new("lean-review",
            "Lean diff review (blocking bugs, bloat, missed reuse, over-defense)",
            "Review only the current git diff for blocking bugs, bloat, missed reuse of existing helpers, and over-defensive code; report [BLOCK|WARN|NIT] file:line: issue -> fix without editing code.",
            AxmolWorkspaceOnly: false),
        new("axmol-v3-migration",
            "v2 LTS to v3 migration and architecture differences",
            "Directory layout (core/ vs axmol/), RHI (ax::backend vs ax::rhi), InputSystem/PointerEventListener, JobSystem, C++23, and Lua sol2 breaking changes."),
        new("axmol-sprite-shader",
            "Sprite and custom shaders (v2 GLSL vs v3 HLSL)",
            "Sprite program-state APIs, ProgramManager, v2 GLSL (.fsh/.vsh) vs v3 HLSL (_fs.hlsl/_vs.hlsl), AXBuildHelpers.cmake discovery, -forceConfig, and packaging."),
        new("axmol-lua-input",
            "Lua bindings and input/events (v2 tolua++ vs v3 sol2)",
            "v2 auto/manual EventListenerTouchOneByOne vs v3 generated manifests/adapters PointerEventListener, Node hit-test, and Lua value-table migration."),
        new("axmol-build-cmake",
            "Build, CMake, and cross-platform Axmol CLI",
            "PowerShell axmol CLI (new/build/run/genbindings), Wasm preview via Hub local HTTP server, -forceConfig, AXGameEngineSetup/AXGameSourceSetup, CMakeOptions, RHI backend flags, and packaging pitfalls."),
    ];

    /// <summary>The built-ins a workspace sees: every entry for an Axmol workspace, only the general ones otherwise.</summary>
    public static IEnumerable<AxmolSkillEntry> ForWorkspace(bool axmolWorkspace)
        => axmolWorkspace ? All : All.Where(entry => !entry.AxmolWorkspaceOnly);

    public static bool IsAxmolWorkspaceOnly(string id)
        => All.Any(entry => string.Equals(entry.Id, id, StringComparison.Ordinal) && entry.AxmolWorkspaceOnly);

    public static bool TryRead(string id, out string content)
    {
        content = "";
        if (!All.Any(entry => string.Equals(entry.Id, id, StringComparison.Ordinal))) return false;
        using var resource = typeof(AxmolSkillCatalog).Assembly.GetManifestResourceStream(id);
        if (resource is null) return false;
        using var reader = new StreamReader(resource);
        content = TextEol.ToLf(reader.ReadToEnd());
        return true;
    }
}
