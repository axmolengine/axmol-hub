using AxmolHub.Core;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent;

/// <summary>Shared read-only declarations for the native AI pipeline and the ACP workspace MCP server.</summary>
internal static class WorkspaceExplorationFunctions
{
    public static IReadOnlyList<AIFunction> Create(WorkspaceToolScope scope)
    {
        var tools = new WorkspaceTools(scope);
        return
        [
            AIFunctionFactory.Create(tools.ReadFile, Options(ToolNames.FsRead)),
            AIFunctionFactory.Create(tools.SearchText, Options(ToolNames.FsGrep)),
            AIFunctionFactory.Create(tools.ListDirectory, Options(ToolNames.FsList)),
            AIFunctionFactory.Create(tools.FindFiles, Options(ToolNames.FsFind)),
            AIFunctionFactory.Create(tools.MapWorkspace, Options(ToolNames.WorkspaceMap)),
            AIFunctionFactory.Create(tools.ReadAxmolSkill, Options(ToolNames.AxmolSkillRead)),
            AIFunctionFactory.Create(tools.QueryAxmolApiAsync, Options(ToolNames.AxmolApiQuery)),
            AIFunctionFactory.Create(tools.MemoryRead, Options(ToolNames.MemoryRead)),
        ];
    }

    /// <summary>
    /// The names above, for the callers that grade a call by what it is rather than by what a CLI labelled it:
    /// the ACP Plan-mode gate and the transcript's tool naming both read this one set. A tool Hub serves itself
    /// is read-only by construction, so a CLI's coarse <c>kind</c> cannot make it look like a system command.
    /// </summary>
    public static IReadOnlySet<string> ReadOnlyToolNames { get; } = Create(WorkspaceToolScope.Empty)
        .Select(function => function.Name)
        .ToHashSet(StringComparer.Ordinal);

    private static AIFunctionFactoryOptions Options(string name) => new() { Name = name };
}
