using System.Text.Json;
using AxmolHub.Core;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>
/// The read-only declarations Hub offers an assistant, in one place: the native AI pipeline and the ACP workspace
/// MCP server both serve this list, so "what Hub can look up" cannot mean two different things depending on which
/// agent is asking. The bodies are <see cref="WorkspaceTools"/> methods (Core), bound to names and a scope.
///
/// <para>Approval for a call rides on the CLI's own <c>session/request_permission</c>: an MCP <c>tools/call</c>
/// carries no id Hub can match to a card, so a CLI that never asks runs the tool without one. The list is offered
/// on that understanding — Hub's gate decides when it is consulted, and is not a sandbox around the tool.</para>
/// </summary>
internal static class WorkspaceExplorationFunctions
{
    public static IReadOnlyList<AIFunction> Create(WorkspaceToolScope scope, bool includePlanTasks = true)
    {
        var tools = new WorkspaceTools(scope);
        List<AIFunction> functions =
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
            AIFunctionFactory.Create(tools.ReadSkill, Options(ToolNames.SkillRead)),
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
            // Writing tools, for an agent turn only: a note, a message to another session, Hub's own browser, and
            // plan task status updates. Each keeps the tier <c>ChatTools.RiskOf</c> grades it with natively, so a
            // note, a plan task update and a browser tab cost what they cost there.
            AIFunctionFactory.Create(tools.MemoryWrite, Options(ToolNames.MemoryWrite)),
            AIFunctionFactory.Create(tools.SendToSession, Options(ToolNames.SendToSession)),
            AIFunctionFactory.Create(tools.BrowserOpenAsync, Options(ToolNames.BrowserOpen)),
            AIFunctionFactory.Create(tools.BrowserActAsync, Options(ToolNames.BrowserAct)),
        ];
        if (includePlanTasks)
            functions.Add(AIFunctionFactory.Create(tools.UpdatePlanTask, Options(ToolNames.UpdatePlanTask)));
        return functions;
    }

    /// <summary>
    /// The declarations a read-only turn may call: the read-only tools plus the access request, whose card is the
    /// mechanism. A write is absent rather than refused, because a mode that cannot write must not offer the tool.
    /// </summary>
    public static IReadOnlyList<AIFunction> ReadOnly(WorkspaceToolScope scope)
        => Create(scope)
            .Where(function => function.Name == ToolNames.FsRequestAccess || ReadOnlyToolNames.Contains(function.Name))
            .ToList();

    // Initialized first because the two name sets below are read from it — C# runs static initializers in
    // declaration order, and a field read before its initializer runs is null.
    private static readonly IReadOnlyList<AIFunction> Catalog = Create(WorkspaceToolScope.Empty);

    /// <summary>The declarations that change something, and so are absent from a read-only turn.</summary>
    private static readonly string[] WriteToolNames =
        [ToolNames.MemoryWrite, ToolNames.SendToSession, ToolNames.BrowserOpen, ToolNames.BrowserAct, ToolNames.UpdatePlanTask];

    /// <summary>Every tool name Hub serves itself, read from the declarations above so the two cannot drift.</summary>
    public static IReadOnlySet<string> HubToolNames { get; } = Catalog
        .Select(function => function.Name)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The names that only read — everything above except the tools that write or reach past the sandbox (an access
    /// request, a note in Hub's data directory), which keep their own tiers. The ACP gate grades a call by what it
    /// is rather than by what a CLI labelled it: a tool Hub serves itself is read-only by construction, and a CLI's
    /// coarse <c>kind</c> cannot make it look like a system command.
    /// </summary>
    public static IReadOnlySet<string> ReadOnlyToolNames { get; } = Catalog
        .Where(function => function.Name != ToolNames.FsRequestAccess && !WriteToolNames.Contains(function.Name))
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
