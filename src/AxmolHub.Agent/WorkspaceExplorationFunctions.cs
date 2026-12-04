using System.Text.Json;
using AxmolHub.Core;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>
/// The read-only declarations Hub offers an assistant, in one place: the native AI pipeline and the ACP workspace
/// MCP server both serve this list, so "what Hub can look up" cannot mean two different things depending on which
/// agent is asking. The bodies are <see cref="WorkspaceTools"/> methods (Core), bound to names and a scope.
/// </summary>
internal static class WorkspaceExplorationFunctions
{
    public static IReadOnlyList<AIFunction> Create(WorkspaceToolScope scope)
    {
        var tools = new WorkspaceTools(scope);
        return
        [
            AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Projects)),
                Options(ToolNames.ProjectList,
                    "List the Axmol projects registered in Hub — each one is a workspace with a locked engine "
                    + "version and a build target. A workspace is any directory, so being a project only adds those "
                    + "attributes.")),
            AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Engines)),
                Options(ToolNames.EngineList, "List installed Axmol engine versions and channels.")),
            AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Toolchains)),
                Options(ToolNames.ToolchainStatus,
                    "Read the latest already-known toolchain detection status; does not run probes or change anything.")),
            AIFunctionFactory.Create(tools.ReadFile, Options(ToolNames.FsRead)),
            AIFunctionFactory.Create(tools.SearchText, Options(ToolNames.FsGrep)),
            AIFunctionFactory.Create(tools.ListDirectory, Options(ToolNames.FsList)),
            AIFunctionFactory.Create(tools.FindFiles, Options(ToolNames.FsFind)),
            AIFunctionFactory.Create(tools.MapWorkspace, Options(ToolNames.WorkspaceMap)),
            AIFunctionFactory.Create(tools.ReadAxmolSkill, Options(ToolNames.AxmolSkillRead)),
            AIFunctionFactory.Create(tools.QueryAxmolApiAsync, Options(ToolNames.AxmolApiQuery)),
            AIFunctionFactory.Create(tools.MemoryRead, Options(ToolNames.MemoryRead)),
            AIFunctionFactory.Create(tools.ListSessions, Options(ToolNames.ListSessions)),
            AIFunctionFactory.Create(tools.ReadSession, Options(ToolNames.ReadSession)),
            AIFunctionFactory.Create(tools.BrowserReadAsync, Options(ToolNames.BrowserRead)),
            AIFunctionFactory.Create(tools.BrowserScreenshotAsync, Options(ToolNames.BrowserScreenshot)),
            // The one declaration here that changes something — and what it changes is the session's own grants,
            // under an approval card. It is in this list because that is the only way an agent blocked by the
            // workspace boundary can ask for the directory the user named.
            AIFunctionFactory.Create(tools.FsRequestAccess, Options(ToolNames.FsRequestAccess)),
        ];
    }

    // Initialized first because the two name sets below are read from it — C# runs static initializers in
    // declaration order, and a field read before its initializer runs is null.
    private static readonly IReadOnlyList<AIFunction> Catalog = Create(WorkspaceToolScope.Empty);

    /// <summary>Every tool name Hub serves itself, read from the declarations above so the two cannot drift.</summary>
    public static IReadOnlySet<string> HubToolNames { get; } = Catalog
        .Select(function => function.Name)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The names that only read — everything above except the access request, which reaches past the sandbox and
    /// so keeps its own tier. The ACP gate grades a call by what it is rather than by what a CLI labelled it:
    /// a tool Hub serves itself is read-only by construction, and a CLI's coarse <c>kind</c> cannot make it look
    /// like a system command.
    /// </summary>
    public static IReadOnlySet<string> ReadOnlyToolNames { get; } = Catalog
        .Where(function => function.Name != ToolNames.FsRequestAccess)
        .Select(function => function.Name)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>The snapshot as JSON, or a refusal in words: an empty list would claim "none registered", which is
    /// a different claim from "this build cannot see them" and only the second is ours.</summary>
    private static string SnapshotJson<T>(WorkspaceToolScope scope, Func<HubReadOnlySnapshot, IReadOnlyList<T>> select)
        => scope.Snapshot?.Invoke() is { } snapshot
            ? JsonSerializer.Serialize(select(snapshot))
            : "Refused: Hub's project, engine and toolchain lists are unavailable in this session.";

    private static AIFunctionFactoryOptions Options(string name, string? description = null) => new()
    {
        Name = name,
        Description = description,
    };
}
