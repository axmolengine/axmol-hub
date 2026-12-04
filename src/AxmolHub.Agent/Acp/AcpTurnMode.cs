using AxmolHub.Core;

namespace AxmolHub.Agent.Acp;

/// <summary>Hub's policy for one prompt, independent of the CLI's optional native mode selector.</summary>
public enum AcpTurnMode { Agent, Plan, ReadOnlyHelper, Ask }

internal static class AcpTurnModePolicy
{
    public static bool IsPlanning(this AcpTurnMode mode) => mode is AcpTurnMode.Plan or AcpTurnMode.ReadOnlyHelper;

    public static bool AllowsPermission(this AcpTurnMode mode, AcpToolIdentity identity) => mode switch
    {
        AcpTurnMode.Agent => true,
        AcpTurnMode.Plan or AcpTurnMode.ReadOnlyHelper => identity.AllowedWhileReadOnly,
        // Ask reads the web exactly as the native mode does — ACP's `fetch` kind is "retrieving external data" and
        // touches no workspace — while everything that could reach one (a file read, a search whose target the
        // kind cannot name, a command) stays refused.
        AcpTurnMode.Ask => identity.Kind == "fetch",
        _ => false,
    };

    public static string Instructions(this AcpTurnMode mode) => mode switch
    {
        AcpTurnMode.Agent => "Axmol Hub mode for this turn: Agent. Carry out the current request under the normal permission policy.",
        AcpTurnMode.Ask => "Axmol Hub mode for this turn: Ask. Answer from the conversation without using workspace tools or commands; reading a web page is the one thing allowed.",
        AcpTurnMode.ReadOnlyHelper => "Axmol Hub mode for this turn: read-only investigation. Do not change files or run commands. Report your findings directly; do not prepare an approval checklist.",
        AcpTurnMode.Plan => "Axmol Hub mode for this turn: Plan (read-only). Do not change files, run commands, or start implementation. Return the plan in your reply, not in a file, then stop for approval. " + ChatModes.PlanReplyInstructions,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}
