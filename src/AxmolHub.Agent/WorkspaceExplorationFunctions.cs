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
    // Initialized before Catalog/HubToolNames/ReadOnlyToolNames so static declaration order is respected.
    private static readonly string[] AllToolNames =
    [
        ToolNames.ProjectList,
        ToolNames.EngineList,
        ToolNames.ToolchainStatus,
        ToolNames.SkillRead,
        ToolNames.AxmolApiQuery,
        ToolNames.MemoryRead,
        ToolNames.ListSessions,
        ToolNames.ReadSession,
        ToolNames.FsRequestAccess,
        ToolNames.FsRead,
        ToolNames.FsGrep,
        ToolNames.FsList,
        ToolNames.FsFind,
        ToolNames.WorkspaceMap,
        ToolNames.BrowserRead,
        ToolNames.BrowserScreenshot,
        ToolNames.MemoryWrite,
        ToolNames.SendToSession,
        ToolNames.BrowserOpen,
        ToolNames.BrowserAct,
        ToolNames.GitRead,
        ToolNames.UpdatePlanTask,
    ];

    public static IReadOnlyList<AIFunction> Create(
        WorkspaceToolScope scope,
        bool includePlanTasks = true,
        bool includeGitRead = false,
        bool includeWrites = true,
        bool includeWorkspaceReadOnly = true)
    {
        var tools = new WorkspaceTools(scope);
        List<AIFunction> functions = new(AllToolNames.Length);
        foreach (var name in AllToolNames)
        {
            if (TryCreate(name, scope, tools, includePlanTasks, includeGitRead, includeWrites, includeWorkspaceReadOnly) is { } fn)
                functions.Add(fn);
        }
        return functions;
    }

    /// <summary>
    /// The declarations a read-only turn may call: read-only tools plus the access request, whose card is the
    /// mechanism. When no workspace or grant exists, workspace-bound declarations (including <c>git_read</c>) are
    /// omitted up front to keep general chat requests lean.
    /// </summary>
    public static IReadOnlyList<AIFunction> ReadOnly(WorkspaceToolScope scope)
        => Create(scope,
            includePlanTasks: false,
            includeGitRead: scope.HasReadablePaths,
            includeWrites: false,
            includeWorkspaceReadOnly: scope.HasReadablePaths);

    /// <summary>
    /// Creates a single named Hub tool when allowed by the caller's gates, avoiding reflection and JSON-schema
    /// generation for every other declaration on per-call MCP dispatch.
    /// </summary>
    internal static AIFunction? TryCreate(
        string? name,
        WorkspaceToolScope scope,
        bool includePlanTasks = true,
        bool includeGitRead = false,
        bool includeWrites = true,
        bool includeWorkspaceReadOnly = true)
        => string.IsNullOrEmpty(name)
            ? null
            : TryCreate(name, scope, new WorkspaceTools(scope), includePlanTasks, includeGitRead, includeWrites, includeWorkspaceReadOnly);

    private static AIFunction? TryCreate(
        string name,
        WorkspaceToolScope scope,
        WorkspaceTools tools,
        bool includePlanTasks,
        bool includeGitRead,
        bool includeWrites,
        bool includeWorkspaceReadOnly)
        => name switch
        {
            ToolNames.ProjectList => AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Projects)),
                Options(ToolNames.ProjectList,
                    "List the Axmol projects registered in Hub — each one is a workspace with a locked engine "
                    + "version and a build target. A workspace is any directory, so being a project only adds those "
                    + "attributes.")),
            ToolNames.EngineList => AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Engines)),
                Options(ToolNames.EngineList, "List installed Axmol engine versions and channels.")),
            ToolNames.ToolchainStatus => AIFunctionFactory.Create(
                (Func<string>)(() => SnapshotJson(scope, snapshot => snapshot.Toolchains)),
                Options(ToolNames.ToolchainStatus,
                    "Read the latest already-known toolchain detection status; does not run probes or change anything.")),
            ToolNames.SkillRead => AIFunctionFactory.Create(tools.ReadSkill, Options(ToolNames.SkillRead)),
            ToolNames.AxmolApiQuery => AIFunctionFactory.Create(tools.QueryAxmolApiAsync, Options(ToolNames.AxmolApiQuery)),
            ToolNames.MemoryRead => AIFunctionFactory.Create(tools.MemoryRead, Options(ToolNames.MemoryRead)),
            ToolNames.ListSessions => AIFunctionFactory.Create(tools.ListSessions, Options(ToolNames.ListSessions)),
            ToolNames.ReadSession => AIFunctionFactory.Create(tools.ReadSession, Options(ToolNames.ReadSession)),
            // The one declaration here that changes something — and what it changes is the session's own grants,
            // under an approval card. It is in this list because that is the only way an agent blocked by the
            // workspace boundary can ask for the directory the user named.
            ToolNames.FsRequestAccess => AIFunctionFactory.Create(tools.FsRequestAccess, Options(ToolNames.FsRequestAccess)),
            ToolNames.FsRead when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.ReadFile, Options(ToolNames.FsRead)),
            ToolNames.FsGrep when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.SearchText, Options(ToolNames.FsGrep)),
            ToolNames.FsList when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.ListDirectory, Options(ToolNames.FsList)),
            ToolNames.FsFind when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.FindFiles, Options(ToolNames.FsFind)),
            ToolNames.WorkspaceMap when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.MapWorkspace, Options(ToolNames.WorkspaceMap)),
            ToolNames.BrowserRead when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.BrowserReadAsync, Options(ToolNames.BrowserRead)),
            ToolNames.BrowserScreenshot when includeWorkspaceReadOnly => AIFunctionFactory.Create(tools.BrowserScreenshotAsync, Options(ToolNames.BrowserScreenshot)),
            // Writing tools, for an agent turn only: a note, a message to another session, Hub's own browser, and
            // plan task status updates. Each keeps the tier <c>ChatTools.RiskOf</c> grades it with natively, so a
            // note, a plan task update and a browser tab cost what they cost there.
            ToolNames.MemoryWrite when includeWrites => AIFunctionFactory.Create(tools.MemoryWrite, Options(ToolNames.MemoryWrite)),
            ToolNames.SendToSession when includeWrites => AIFunctionFactory.Create(tools.SendToSession, Options(ToolNames.SendToSession)),
            ToolNames.BrowserOpen when includeWrites => AIFunctionFactory.Create(tools.BrowserOpenAsync, Options(ToolNames.BrowserOpen)),
            ToolNames.BrowserAct when includeWrites => AIFunctionFactory.Create(tools.BrowserActAsync, Options(ToolNames.BrowserAct)),
            ToolNames.GitRead when includeGitRead => AIFunctionFactory.Create(tools.GitReadAsync, Options(ToolNames.GitRead)),
            ToolNames.UpdatePlanTask when includePlanTasks => AIFunctionFactory.Create(tools.UpdatePlanTask, Options(ToolNames.UpdatePlanTask)),
            _ => null,
        };

    internal static AIFunction? TryCreateReadOnly(string? name, WorkspaceToolScope scope)
        => TryCreate(name, scope,
            includePlanTasks: false,
            includeGitRead: scope.HasReadablePaths,
            includeWrites: false,
            includeWorkspaceReadOnly: scope.HasReadablePaths);

    // Initialized first because the two name sets below are read from it — C# runs static initializers in
    // declaration order, and a field read before its initializer runs is null.
    internal static IReadOnlyList<AIFunction> Catalog { get; } =
        Create(WorkspaceToolScope.Empty, includePlanTasks: true, includeGitRead: true);

    /// <summary>Every tool name Hub serves itself, read from the declarations above so the two cannot drift.</summary>
    public static IReadOnlySet<string> HubToolNames { get; } = Catalog
        .Select(function => function.Name)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The names that only read — derived directly from the read-only declaration builder (minus
    /// <c>fs_request_access</c>) so write vs. read-only has one single source of truth.
    /// </summary>
    public static IReadOnlySet<string> ReadOnlyToolNames { get; } =
        Create(WorkspaceToolScope.Empty,
                includePlanTasks: false,
                includeGitRead: true,
                includeWrites: false,
                includeWorkspaceReadOnly: true)
            .Select(function => function.Name)
            .Where(name => name != ToolNames.FsRequestAccess)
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
