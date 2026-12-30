using System.Text.Json;
using System.Text.Json.Serialization;
using AxmolHub.Core;

namespace AxmolHub.Agent.Acp;

/// <summary>
/// Wire models and tolerant parsers for Agent Client Protocol (ACP) JSON-RPC 2.0 payloads.
/// Follows the official ACP v1 schema (initialize, session/new, session/load, session/prompt,
/// session/cancel, session/update, session/request_permission, fs/read_text_file, fs/write_text_file).
/// </summary>
public static class AcpProtocol
{
    public const int ProtocolVersion = 1;

    public const string MethodInitialize = "initialize";
    public const string MethodAuthenticate = "authenticate";
    public const string MethodLogout = "logout";
    public const string MethodSessionNew = "session/new";
    public const string MethodSessionLoad = "session/load";
    public const string MethodSessionPrompt = "session/prompt";
    public const string MethodSessionCancel = "session/cancel";
    public const string MethodSessionUpdate = "session/update";
    public const string MethodSessionSetModel = "session/set_model";
    public const string MethodSessionSetConfigOption = "session/set_config_option";
    public const string MethodSessionSetMode = "session/set_mode";
    public const string MethodSessionRequestPermission = "session/request_permission";
    public const string MethodFsReadTextFile = "fs/read_text_file";
    public const string MethodFsWriteTextFile = "fs/write_text_file";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed record AcpImplementationInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("title")] string? Title = null);

public sealed record AcpFsCapabilities(
    [property: JsonPropertyName("readTextFile")] bool ReadTextFile,
    [property: JsonPropertyName("writeTextFile")] bool WriteTextFile);

public sealed record AcpSessionCapabilities(
    [property: JsonPropertyName("notices")] object? Notices = null);

public sealed record AcpClientCapabilities(
    [property: JsonPropertyName("fs")] AcpFsCapabilities? Fs = null,
    [property: JsonPropertyName("terminal")] bool Terminal = false,
    [property: JsonPropertyName("session")] AcpSessionCapabilities? Session = null);

public sealed record AcpAgentCapabilities(
    bool LoadSession,
    bool PromptImages,
    bool PromptEmbeddedContext,
    bool SupportsLogout = false);

public sealed record AcpAuthMethod(string Id, string Name, string? Description);

public sealed record AcpInitializeResult(
    int ProtocolVersion,
    AcpImplementationInfo? AgentInfo,
    AcpAgentCapabilities AgentCapabilities,
    IReadOnlyList<AcpAuthMethod> AuthMethods);

public sealed record AcpSessionInfo(
    string SessionId,
    IReadOnlyList<string> AvailableModels,
    string? CurrentModelId,
    string? ThoughtLevelConfigId = null,
    IReadOnlyList<string>? AvailableEfforts = null,
    string? CurrentEffort = null,
    AcpSessionMode? Mode = null);

/// <summary>IDs advertised by this session, not guesses about a CLI's mode names.</summary>
public sealed class AcpSessionMode(string? configId, string planId, string? agentId, bool restoreAfterPlan = false)
{
    public string? ConfigId { get; } = configId;
    public string PlanId { get; } = planId;
    public string? AgentId { get; } = agentId;
    internal bool RestoreAfterPlan { get; set; } = restoreAfterPlan;

    internal AcpSessionMode Clone(bool restoreAfterPlan) => new(ConfigId, PlanId, AgentId, restoreAfterPlan);
}

public sealed record AcpPermissionOption(
    string OptionId,
    string Name,
    string Kind);

public sealed record AcpPermissionToolCall(
    string ToolCallId,
    string Title,
    string Kind,
    string? RawInputJson,
    IReadOnlyList<string> Locations,
    string? Name = null);

public sealed record AcpPermissionRequest(
    string SessionId,
    AcpPermissionToolCall ToolCall,
    IReadOnlyList<AcpPermissionOption> Options);

/// <summary>A single external directory whose grant resolves an out-of-workspace ACP read/edit permission.</summary>
public sealed record AcpDirectoryGrantCandidate(string DirectoryPath, bool ReadOnly);

public sealed record AcpPermissionOutcome(string? SelectedOptionId, bool Cancelled)
{
    public static AcpPermissionOutcome Selected(string optionId) => new(optionId, false);
    public static AcpPermissionOutcome Cancel() => new(null, true);

    public object ToWireResult() => Cancelled || string.IsNullOrWhiteSpace(SelectedOptionId)
        ? new { outcome = new { outcome = "cancelled" } }
        : new { outcome = new { outcome = "selected", optionId = SelectedOptionId } };
}

/// <summary>Structured file diff reported inside an ACP <c>tool_call</c> or <c>tool_call_update</c>
/// <c>content</c> array (<c>{ type: "diff", path, oldText?, newText }</c>).</summary>
public sealed record AcpToolDiff(string Path, string? OldText, string NewText);

public sealed record AcpToolCallUpdate(
    string ToolCallId,
    string? Title,
    string? Kind,
    string? Status,
    string? RawInputJson,
    string? OutputText,
    bool IsStart,
    string? Name = null,
    string? WireFields = null,
    IReadOnlyList<string>? Locations = null,
    IReadOnlyList<AcpToolDiff>? Diffs = null)
{
    /// <summary>Whether the terminal status is a failure. Only a failure marks the row failed — a completed call
    /// that carried no output is a different thing, and saying so is the difference between a report someone can
    /// act on and one that sends them looking for a fault that is not there.</summary>
    public bool Failed => Status?.Trim().ToLowerInvariant() is "failed" or "error" or "cancelled";

    /// <summary>What the transcript says when the agent reported no output at all.</summary>
    public string NoOutputText => Failed
        ? "Failed (ACP agent did not report output)."
        : "Completed (ACP agent did not report output).";
}

public sealed record AcpNoticeUpdate(string Severity, string Title, string? Description = null);

public sealed record AcpSessionUpdateEvent(
    string SessionId,
    string Kind,
    string? Text,
    AcpToolCallUpdate? ToolCall,
    IReadOnlyList<AcpPlanEntry>? Plan = null,
    string? ModeId = null,
    AcpNoticeUpdate? Notice = null);

/// <summary>One step of an ACP <c>plan</c> update. The list is replaced whole on every update, never patched.</summary>
public sealed record AcpPlanEntry(string Content, string Status);

/// <summary>Which of Hub's own tools a call is, if any. The three differ in more than a flag: a read-only tool is
/// no-card work, an access request reaches past the sandbox and the card it shows is the decision, and a write
/// changes something and is offered to an agent turn only.</summary>
public enum AcpHubTool { None, ReadOnly, AccessRequest, Write }

/// <summary>
/// What one ACP tool call is, resolved in one place. ACP names a call three ways — a programmatic
/// <c>name</c>, a human <c>title</c> and a coarse <c>kind</c> — and any of them may be missing, so no caller
/// may grade a call from one field alone: the transcript's name and the read-only gate both read this record, and
/// the app grades a Hub tool's tier from the same identity through its own table.
/// </summary>
public sealed record AcpToolIdentity(string ToolName, string Kind, string Title, AcpHubTool HubTool)
{
    /// <summary>The MCP server name Hub advertises to the CLI.</summary>
    public const string HubServerName = "hub-workspace";

    /// <summary>Whether a read-only turn may let the call run: Hub serves it — so Hub's own gate decides, and
    /// refusing an access request here would leave no way to open a path the user named — or the kind only reads.
    /// A write is neither.</summary>
    public bool AllowedWhileReadOnly => HubTool is AcpHubTool.ReadOnly or AcpHubTool.AccessRequest
                                        || Kind is "read" or "search" or "think" or "fetch";

    public static AcpToolIdentity Resolve(string? name, string? title, string? kind, string? rawInputJson = null)
    {
        var normalizedKind = kind?.Trim().ToLowerInvariant() is { Length: > 0 } reported ? reported : "other";
        var hubTool = HubWorkspaceToolOf(name) ?? HubWorkspaceToolOf(title) ?? HubWorkspaceToolFromRawInput(rawInputJson);
        return new AcpToolIdentity(
            hubTool ?? ToolNameOf(normalizedKind),
            normalizedKind,
            string.IsNullOrWhiteSpace(title) ? "Agent action" : title.Trim(),
            hubTool is null ? AcpHubTool.None
            : WorkspaceExplorationFunctions.ReadOnlyToolNames.Contains(hubTool) ? AcpHubTool.ReadOnly
            : hubTool == ToolNames.FsRequestAccess ? AcpHubTool.AccessRequest
            : AcpHubTool.Write);
    }

    /// <summary>
    /// Unwraps the inner <c>Arguments</c> object when a CLI (such as Antigravity's <c>call_mcp_tool</c>)
    /// envelopes a <c>hub-workspace</c> MCP call as <c>{"ServerName":"hub-workspace","ToolName":"...","Arguments":{...}}</c>,
    /// so native risk graders see the tool's actual parameters instead of the wrapper.
    /// </summary>
    public static string? UnwrapHubArguments(string? rawInputJson)
    {
        if (string.IsNullOrWhiteSpace(rawInputJson)) return rawInputJson;
        try
        {
            using var doc = JsonDocument.Parse(rawInputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return rawInputJson;
            if (!IsHubServerEnvelope(doc.RootElement)) return rawInputJson;
            if (TryEnvelopeProperty(doc.RootElement, "Arguments", "arguments", out var args)
                && args.ValueKind == JsonValueKind.Object)
                return args.GetRawText();
        }
        catch (JsonException)
        {
            // Keep the raw input untouched when it is not valid JSON.
        }
        return rawInputJson;
    }

    /// <summary>
    /// The Hub tool a namespaced CLI call refers to (<c>hub-workspace/fs_read</c>,
    /// <c>mcp_hub-workspace_fs_read</c>, <c>mcp__hub-workspace__fs_read</c>), or null. A bare name is not
    /// evidence: another server is free to expose a tool called <c>fs_read</c>, and a read-only mode may not hand it
    /// the trust this server earned. A name continues with more name (<c>fs_read_all</c> is a different tool); a
    /// title continues with prose ("… (scope: global)"), which is the one continuation accepted here.
    /// </summary>
    private static string? HubWorkspaceToolOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var at = value.IndexOf(HubServerName, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var rest = value[(at + HubServerName.Length)..].TrimStart('_', '-', '/', '.', ':', ' ');
        return WorkspaceExplorationFunctions.HubToolNames.FirstOrDefault(tool =>
            rest.Equals(tool, StringComparison.OrdinalIgnoreCase)
            || (rest.Length > tool.Length && rest.StartsWith(tool, StringComparison.OrdinalIgnoreCase)
                                        && rest[tool.Length] == ' '));
    }

    /// <summary>
    /// Recognizes generic MCP wrapper calls (e.g. <c>name="call_mcp_tool"</c>, <c>title="MCP Tool git_read"</c>,
    /// <c>kind="execute"</c>) whose <c>rawInput</c> carries <c>ServerName: "hub-workspace"</c> and <c>ToolName</c>.
    /// </summary>
    private static string? HubWorkspaceToolFromRawInput(string? rawInputJson)
    {
        if (string.IsNullOrWhiteSpace(rawInputJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawInputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!IsHubServerEnvelope(doc.RootElement)) return null;
            if (!TryEnvelopeProperty(doc.RootElement, "ToolName", "toolName", "tool_name", "tool", out var toolProp)
                || toolProp.ValueKind != JsonValueKind.String)
                return null;
            var toolName = toolProp.GetString()?.Trim();
            if (string.IsNullOrEmpty(toolName)) return null;
            return WorkspaceExplorationFunctions.HubToolNames.FirstOrDefault(tool =>
                tool.Equals(toolName, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsHubServerEnvelope(JsonElement root)
        => TryEnvelopeProperty(root, "ServerName", "serverName", "server_name", "server", out var serverProp)
           && serverProp.ValueKind == JsonValueKind.String
           && string.Equals(serverProp.GetString()?.Trim(), HubServerName, StringComparison.OrdinalIgnoreCase);

    private static bool TryEnvelopeProperty(JsonElement obj, string k1, string k2, out JsonElement value)
        => obj.TryGetProperty(k1, out value) || obj.TryGetProperty(k2, out value);

    private static bool TryEnvelopeProperty(JsonElement obj, string k1, string k2, string k3, string k4, out JsonElement value)
        => obj.TryGetProperty(k1, out value)
           || obj.TryGetProperty(k2, out value)
           || obj.TryGetProperty(k3, out value)
           || obj.TryGetProperty(k4, out value);

    private static string ToolNameOf(string kind) => kind switch
    {
        "read" => ToolNames.FsRead,
        "search" => ToolNames.FsGrep,
        "edit" => ToolNames.FsWrite,
        "delete" => ToolNames.FsDelete,
        "move" => ToolNames.FsMove,
        "execute" => ToolNames.RunCommand,
        "fetch" => ToolNames.WebFetch,
        _ => "acp_tool",
    };
}

/// <summary>Raised when an ACP peer returns a JSON-RPC error object.</summary>
public sealed class AcpRpcException(int code, string message, string? data = null)
    : InvalidOperationException(message)
{
    public int Code { get; } = code;
    public string? ErrorData { get; } = data;
}

/// <summary>Raised when the hosted ACP CLI subprocess exits unexpectedly.</summary>
public sealed class AcpProcessExitedException(string message, int? exitCode = null, string? stderrTail = null)
    : InvalidOperationException(message)
{
    public int? ExitCode { get; } = exitCode;
    public string? StderrTail { get; } = stderrTail;
}

/// <summary>Tolerant parsers for ACP payloads across protocol revisions.</summary>
public static class AcpParsers
{
    public static AcpInitializeResult ParseInitializeResult(JsonElement root)
    {
        var version = TryInt(root, "protocolVersion") ?? AcpProtocol.ProtocolVersion;
        AcpImplementationInfo? info = null;
        if (TryObject(root, "agentInfo", out var agentInfo))
        {
            info = new AcpImplementationInfo(
                TryString(agentInfo, "name") ?? "acp-agent",
                TryString(agentInfo, "version") ?? "",
                TryString(agentInfo, "title"));
        }

        var loadSession = false;
        var promptImages = false;
        var promptEmbedded = false;
        var supportsLogout = false;
        if (TryObject(root, "agentCapabilities", out var caps))
        {
            loadSession = TryBool(caps, "loadSession") ?? false;
            if (TryObject(caps, "promptCapabilities", out var promptCaps))
            {
                promptImages = TryBool(promptCaps, "image") ?? false;
                promptEmbedded = TryBool(promptCaps, "embeddedContext") ?? false;
            }
            if (TryObject(caps, "auth", out var authCaps)
                && authCaps.TryGetProperty("logout", out var logoutCap)
                && logoutCap.ValueKind is JsonValueKind.Object or JsonValueKind.True)
            {
                supportsLogout = true;
            }
        }

        var authMethods = new List<AcpAuthMethod>();
        if (TryArray(root, "authMethods", out var methods))
        {
            foreach (var entry in methods.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = TryString(entry, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                authMethods.Add(new AcpAuthMethod(
                    id,
                    TryString(entry, "name") ?? id,
                    TryString(entry, "description")));
            }
        }

        return new AcpInitializeResult(
            version,
            info,
            new AcpAgentCapabilities(loadSession, promptImages, promptEmbedded, supportsLogout),
            authMethods);
    }

    public static AcpSessionInfo ParseSessionResult(JsonElement root, string? loadedSessionId = null)
    {
        var sessionId = loadedSessionId ?? TryString(root, "sessionId")
            ?? throw new InvalidOperationException("ACP session/new response did not include a sessionId.");

        var models = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? currentModel = null;

        if (TryObject(root, "models", out var modelsObj))
        {
            currentModel = TryString(modelsObj, "currentModelId");
            if (TryArray(modelsObj, "availableModels", out var available))
            {
                foreach (var item in available.EnumerateArray())
                {
                    var id = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : TryString(item, "modelId") ?? TryString(item, "id");
                    if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) models.Add(id);
                }
            }
        }

        AcpSessionMode? mode = null;
        string? thoughtLevelConfigId = null;
        var efforts = new List<string>();
        var seenEfforts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? currentEffort = null;

        // Also inspect configOptions with configId/category/id "model" and "thought_level" (newer ACP schema).
        if (TryArray(root, "configOptions", out var configOptions))
        {
            foreach (var opt in configOptions.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                var configId = TryString(opt, "configId") ?? TryString(opt, "id");
                var category = TryString(opt, "category") ?? configId;
                if (string.Equals(category, "model", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(configId, "model", StringComparison.OrdinalIgnoreCase))
                {
                    currentModel ??= TryString(opt, "currentValue");
                    if (TryArray(opt, "options", out var choices))
                    {
                        foreach (var id in EnumerateOptionIds(choices))
                            if (seen.Add(id)) models.Add(id);
                    }
                }
                else if (string.Equals(category, "mode", StringComparison.OrdinalIgnoreCase)
                         && configId is { Length: > 0 } && TryArray(opt, "options", out var modeChoices))
                {
                    mode ??= FindPlanningMode(configId, TryString(opt, "currentValue"), modeChoices);
                }
                else if (string.Equals(category, "thought_level", StringComparison.OrdinalIgnoreCase)
                         || configId is "effort" or "thought_level" or "thinking_level" or "reasoning_effort")
                {
                    thoughtLevelConfigId ??= configId ?? "effort";
                    var currentVal = TryString(opt, "currentValue");
                    if (currentEffort is null && ChatReasoningEfforts.IsTier(currentVal))
                        currentEffort = currentVal!.ToLowerInvariant();
                    if (TryArray(opt, "options", out var effortChoices))
                    {
                        foreach (var level in EnumerateOptionIds(effortChoices))
                        {
                            var normalized = level.ToLowerInvariant();
                            if (ChatReasoningEfforts.IsTier(normalized) && seenEfforts.Add(normalized))
                                efforts.Add(normalized);
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(currentModel))
        {
            var existingIndex = models.FindIndex(id => string.Equals(id, currentModel, StringComparison.OrdinalIgnoreCase));
            var preferred = existingIndex >= 0 ? models[existingIndex] : currentModel;
            if (existingIndex > 0) models.RemoveAt(existingIndex);
            if (existingIndex != 0) models.Insert(0, preferred);
        }

        if (mode is null && TryObject(root, "modes", out var legacy) && TryArray(legacy, "availableModes", out var availableModes))
            mode = FindPlanningMode(null, TryString(legacy, "currentModeId"), availableModes);

        return new AcpSessionInfo(sessionId, models, currentModel, thoughtLevelConfigId, efforts, currentEffort, mode);
    }

    private static IEnumerable<string> EnumerateOptionIds(JsonElement choices)
    {
        foreach (var choice in choices.EnumerateArray())
        {
            if (TryArray(choice, "options", out var group))
            {
                foreach (var nested in EnumerateOptionIds(group))
                    yield return nested;
                continue;
            }
            var id = TryOptionId(choice);
            if (!string.IsNullOrWhiteSpace(id)) yield return id;
        }
    }

    private static string? TryOptionId(JsonElement choice, string primaryKey = "value")
    {
        if (choice.ValueKind == JsonValueKind.String) return choice.GetString();
        var secondaryKey = primaryKey == "value" ? "id" : "value";
        return TryString(choice, primaryKey) ?? TryString(choice, secondaryKey);
    }

    private static AcpSessionMode? FindPlanningMode(string? configId, string? current, JsonElement choices)
    {
        static bool IsPlanToken(string? value)
            => value is "plan" or "planning" or "plan_mode" or "plan-mode" or "plan mode";
        static bool IsAgentToken(string? value)
            => value is "agent" or "default" or "normal" or "standard" or "code" or "build" or "fast";

        string? plan = null, agent = null;
        void Inspect(JsonElement choice)
        {
            if (TryArray(choice, "options", out var group))
            {
                foreach (var entry in group.EnumerateArray()) Inspect(entry);
                return;
            }
            var id = TryOptionId(choice, configId is null ? "id" : "value");
            if (string.IsNullOrWhiteSpace(id)) return;
            var name = TryString(choice, "name")?.Trim().ToLowerInvariant();
            var key = id.Trim().ToLowerInvariant();
            if (IsPlanToken(key) || IsPlanToken(name)) plan ??= id;
            else if (IsAgentToken(key) || IsAgentToken(name)) agent ??= id;
        }
        foreach (var choice in choices.EnumerateArray()) Inspect(choice);
        if (plan is null) return null;
        // Keep the CLI's original permission policy when returning from Plan; never pick a bypass mode.
        return new AcpSessionMode(
            configId,
            plan,
            current is { Length: > 0 } && current != plan ? current : agent,
            restoreAfterPlan: current == plan);
    }

    public static AcpSessionUpdateEvent? ParseSessionUpdate(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object) return null;
        var sessionId = TryString(@params, "sessionId") ?? "";
        if (!TryObject(@params, "update", out var update)) return null;
        var kind = TryString(update, "sessionUpdate") ?? "";
        if (kind.Length == 0) return null;

        switch (kind)
        {
            case "agent_message_chunk":
            case "agent_thought_chunk":
                return new AcpSessionUpdateEvent(sessionId, kind, ExtractContentText(update), null);

            case "tool_call":
            case "tool_call_update":
            {
                var callId = TryString(update, "toolCallId") ?? "";
                if (callId.Length == 0) return null;
                var title = TryString(update, "title");
                var toolKind = TryString(update, "kind");
                var status = TryString(update, "status");
                var rawInput = TryRawJson(update, "rawInput");
                var output = ExtractToolOutput(update);
                var locations = ParseLocations(update);
                var diffs = ExtractToolDiffs(update);
                // Kept so a terminal update with no output can say what the frame did carry. It is the one
                // question a report of "the agent did not report output" cannot answer on its own.
                var wireFields = string.Join(",", update.EnumerateObject().Select(property => property.Name));
                return new AcpSessionUpdateEvent(
                    sessionId,
                    kind,
                    null,
                    new AcpToolCallUpdate(callId, title, toolKind, status, rawInput, output, kind == "tool_call",
                        TryString(update, "name"), wireFields,
                        locations.Count > 0 ? locations : null,
                        diffs.Count > 0 ? diffs : null));
            }

            // A plan is how an agent in a planning mode delivers its answer; dropping it leaves the turn silent.
            case "plan":
                return new AcpSessionUpdateEvent(sessionId, kind, null, null, ParsePlanEntries(update));

            case "current_mode_update":
                return new AcpSessionUpdateEvent(sessionId, kind, null, null, ModeId: TryString(update, "currentModeId"));

            case "notice":
            {
                var severity = TryString(update, "severity")?.Trim();
                if (string.IsNullOrEmpty(severity)) severity = "info";
                var description = TryString(update, "description")?.Trim();
                var title = TryString(update, "title")?.Trim();
                if (string.IsNullOrEmpty(title))
                    title = !string.IsNullOrEmpty(description) ? description : TryString(update, "message")?.Trim();
                if (string.IsNullOrEmpty(title)) return null;
                if (string.Equals(description, title, StringComparison.Ordinal)) description = null;
                return new AcpSessionUpdateEvent(sessionId, kind, null, null,
                    Notice: new AcpNoticeUpdate(severity, title, string.IsNullOrEmpty(description) ? null : description));
            }

            default:
                return new AcpSessionUpdateEvent(sessionId, kind, null, null);
        }
    }

    private static List<AcpPlanEntry> ParsePlanEntries(JsonElement update)
    {
        var entries = new List<AcpPlanEntry>();
        if (!TryArray(update, "entries", out var raw)) return entries;
        foreach (var entry in raw.EnumerateArray())
        {
            if (TryString(entry, "content") is not { Length: > 0 } content) continue;
            entries.Add(new AcpPlanEntry(content, TryString(entry, "status") ?? "pending"));
        }
        return entries;
    }

    /// <summary>
    /// A permission request is a <c>ToolCallUpdate</c>, so it may carry nothing but the id. Everything it omits is
    /// read from the call the session already reported: grading a partial request on its own missing fields is how
    /// a read-only tool ends up looking like an unknown command.
    /// </summary>
    public static AcpPermissionRequest ParsePermissionRequest(JsonElement @params,
        IReadOnlyDictionary<string, AcpToolCallUpdate>? known = null)
    {
        var sessionId = TryString(@params, "sessionId") ?? "";
        TryObject(@params, "toolCall", out var tc);
        var toolCallId = TryString(tc, "toolCallId") ?? Guid.NewGuid().ToString("N");
        AcpToolCallUpdate? reported = null;
        if (known is not null) known.TryGetValue(toolCallId, out reported);

        var rawTitle = TryString(tc, "title");
        var rawKind = TryString(tc, "kind");
        var rawName = TryString(tc, "name");
        var name = rawName ?? reported?.Name;
        var title = rawTitle ?? reported?.Title ?? "Agent action";
        var kind = !string.IsNullOrWhiteSpace(rawKind) && !string.Equals(rawKind, "other", StringComparison.OrdinalIgnoreCase)
            ? rawKind
            : !string.IsNullOrWhiteSpace(reported?.Kind) && !string.Equals(reported.Kind, "other", StringComparison.OrdinalIgnoreCase)
                ? reported.Kind
                : rawKind ?? reported?.Kind ?? "other";

        var tcRawInput = TryRawJson(tc, "rawInput");
        var rawInput = !IsMeaningfulRawInput(tcRawInput) && IsMeaningfulRawInput(reported?.RawInputJson)
            ? reported!.RawInputJson
            : tcRawInput;

        // Some CLIs (e.g. GitHub Copilot) strip the "hub-workspace-" prefix in request_permission
        // after announcing the namespaced tool in tool_call. Preserve the earlier identity.
        if (reported is not null
            && AcpToolIdentity.Resolve(rawName, rawTitle, rawKind, tcRawInput).HubTool == AcpHubTool.None
            && AcpToolIdentity.Resolve(reported.Name, reported.Title, reported.Kind, reported.RawInputJson).HubTool != AcpHubTool.None)
        {
            name = reported.Name ?? name;
            title = reported.Title ?? title;
            if (!string.IsNullOrWhiteSpace(reported.Kind)
                && !string.Equals(reported.Kind, "other", StringComparison.OrdinalIgnoreCase))
            {
                kind = reported.Kind;
            }
        }

        var locations = ParseLocations(tc);
        if (locations.Count == 0 && reported?.Locations is { Count: > 0 } reportedLocations)
            locations.AddRange(reportedLocations);

        var options = new List<AcpPermissionOption>();
        if (TryArray(@params, "options", out var opts))
        {
            foreach (var opt in opts.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                var optId = TryString(opt, "optionId");
                if (string.IsNullOrWhiteSpace(optId)) continue;
                options.Add(new AcpPermissionOption(
                    optId,
                    TryString(opt, "name") ?? optId,
                    TryString(opt, "kind") ?? "allow_once"));
            }
        }

        return new AcpPermissionRequest(
            sessionId,
            new AcpPermissionToolCall(toolCallId, title, kind, rawInput, locations, name),
            options);
    }

    private static List<string> ParseLocations(JsonElement element)
    {
        var locations = new List<string>();
        if (TryArray(element, "locations", out var locs))
        {
            foreach (var loc in locs.EnumerateArray())
            {
                var path = loc.ValueKind == JsonValueKind.String ? loc.GetString() : TryString(loc, "path");
                if (!string.IsNullOrWhiteSpace(path)) locations.Add(path);
            }
        }
        return locations;
    }

    private static readonly string[] TargetPathKeys =
    [
        "path", "file_path", "filePath", "target_file", "targetFile",
        "TargetFile", "AbsolutePath", "absolute_path", "file", "Path",
        "source", "destination", "from", "to",
        "search_path", "searchPath", "SearchPath", "dir", "directory",
        "DirectoryPath", "root", "cwd", "Cwd", "folder", "base_dir",
        "baseDir", "workingDirectory", "WorkingDirectory",
    ];

    private static readonly string[] TargetPathArrayKeys = ["paths", "files"];

    internal static bool IsMeaningfulRawInput(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return false;
        var trimmed = rawJson.Trim();
        return trimmed is not ("{}" or "[]");
    }

    private static string? TryRawJson(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var prop)
           && prop.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? prop.GetRawText()
            : null;

    private static bool IsReadLocationAllowed(WorkspaceSandbox sandbox, string loc, WorkspaceGuards guards)
        => Directory.Exists(loc)
            ? WorkspacePaths.ResolveDirectory(sandbox, loc, guards).IsAllowed
            : WorkspacePaths.ResolveRead(sandbox, loc, guards).IsAllowed;

    private static IReadOnlyList<string> ExtractTargetLocations(AcpPermissionToolCall toolCall)
    {
        if (toolCall.Locations.Count > 0)
            return toolCall.Locations;
        if (string.IsNullOrWhiteSpace(toolCall.RawInputJson))
            return [];
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                found.Add(value);
        }
        try
        {
            using var doc = JsonDocument.Parse(toolCall.RawInputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];
            foreach (var key in TargetPathKeys)
                Add(TryString(doc.RootElement, key));
            foreach (var key in TargetPathArrayKeys)
            {
                if (!TryArray(doc.RootElement, key, out var array)) continue;
                foreach (var item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                        Add(item.GetString());
            }
        }
        catch (JsonException)
        {
            // Ignore malformed rawInput JSON; callers fail closed when no location is resolved.
        }
        return found;
    }

    /// <summary>
    /// Chooses an ACP optionId matching the user's decision (Allow / Always allow / Deny).
    /// </summary>
    public static AcpPermissionOutcome SelectOption(
        IReadOnlyList<AcpPermissionOption> options,
        bool approved,
        bool alwaysAllow)
    {
        if (options.Count == 0)
            return approved ? AcpPermissionOutcome.Selected("allow_once") : AcpPermissionOutcome.Cancel();

        if (approved)
        {
            if (alwaysAllow)
            {
                var always = options.FirstOrDefault(o => string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase));
                if (always is not null) return AcpPermissionOutcome.Selected(always.OptionId);
            }
            var once = options.FirstOrDefault(o => string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))
                       ?? options.FirstOrDefault(o => o.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase));
            return once is not null
                ? AcpPermissionOutcome.Selected(once.OptionId)
                : AcpPermissionOutcome.Selected(options[0].OptionId);
        }

        var reject = options.FirstOrDefault(o => string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase))
                     ?? options.FirstOrDefault(o => o.Kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase));
        return reject is not null
            ? AcpPermissionOutcome.Selected(reject.OptionId)
            : AcpPermissionOutcome.Cancel();
    }

    /// <summary>
    /// Extracts Hub-compatible <c>{"command":"...","cwd":"..."}</c> JSON and sandbox-bypass intent from an ACP
    /// <c>execute</c> permission request (supporting both <c>command</c>/<c>cmd</c> and <c>CommandLine</c> schemas).
    /// </summary>
    public static (string NormalizedArgsJson, string CommandText, string? Summary, bool BypassSandbox)
        ExtractCommandInput(AcpPermissionToolCall toolCall)
    {
        string? command = null;
        string cwd = "";
        string? summary = null;
        var bypassSandbox = false;

        if (!string.IsNullOrWhiteSpace(toolCall.RawInputJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(toolCall.RawInputJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            if (command is null && prop.Name is "command" or "CommandLine" or "commandLine" or "cmd")
                                command = prop.Value.GetString();
                            else if (cwd.Length == 0 && prop.Name is "cwd" or "Cwd" or "workingDirectory" or "WorkingDirectory")
                                cwd = prop.Value.GetString() ?? "";
                            else if (summary is null && prop.Name is "toolSummary" or "summary" or "description")
                                summary = prop.Value.GetString();
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.True
                                 && prop.Name is "BypassSandbox" or "bypassSandbox" or "unsafe")
                        {
                            bypassSandbox = true;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to Title below.
            }
        }

        command ??= toolCall.Title;
        var normalized = JsonSerializer.Serialize(new { command, cwd });
        return (normalized, command, summary, bypassSandbox);
    }

    /// <summary>
    /// Grades an ACP permission request on Hub's shared <see cref="ToolRisk"/> ladder so ACP tools obey
    /// the exact same approval boundaries as Hub's native tools. A tool Hub serves itself never reaches here: the
    /// app grades it from <c>ChatTools.RiskOf</c>, the table native gating reads, so a note and a browser tab cost
    /// what they cost there.
    /// </summary>
    public static ToolRisk ClassifyPermissionRisk(
        AcpPermissionRequest request,
        WorkspaceSandbox? sandbox,
        WorkspaceGuards? guards,
        IReadOnlyList<string>? trustedCommands = null,
        bool requireNetworkApproval = false,
        IEnumerable<string>? allowedDomains = null)
    {
        var identity = AcpToolIdentity.Resolve(request.ToolCall.Name, request.ToolCall.Title, request.ToolCall.Kind,
            request.ToolCall.RawInputJson);
        switch (identity.Kind)
        {
            case "fetch" when requireNetworkApproval:
                return WebDomainAllowlist.IsAllowedFetchJson(request.ToolCall.RawInputJson, allowedDomains)
                    ? ToolRisk.ReadOnly
                    : ToolRisk.OutboundNetwork;

            case "think":
                return ToolRisk.ReadOnly;

            case "read":
            case "search":
            {
                // Without a workspace or grant, read/search cannot be verified inside any sandbox root.
                if (sandbox is null || !sandbox.HasReadablePaths)
                    return ToolRisk.SystemCommand;
                var targets = ExtractTargetLocations(request.ToolCall);
                if (guards is not null && targets.Count > 0)
                {
                    foreach (var loc in targets)
                    {
                        if (!IsReadLocationAllowed(sandbox, loc, guards))
                            return ToolRisk.SystemCommand;
                    }
                }
                return ToolRisk.ReadOnly;
            }

            case "edit":
            {
                var targets = ExtractTargetLocations(request.ToolCall);
                if (sandbox is null || guards is null || targets.Count == 0) return ToolRisk.SystemCommand;
                foreach (var loc in targets)
                    if (!WorkspacePaths.ResolveWrite(sandbox, loc, guards).IsAllowed)
                        return ToolRisk.SystemCommand;
                return ToolRisk.WorkspaceWrite;
            }

            case "execute":
            {
                if (sandbox is null || guards is null) return ToolRisk.SystemCommand;
                var (normalizedArgs, commandText, _, bypassSandbox) = ExtractCommandInput(request.ToolCall);
                if (string.IsNullOrWhiteSpace(commandText)) return ToolRisk.SystemCommand;

                // Read cwd back out of the normalized payload and verify it stays inside the sandbox.
                var cwd = "";
                try
                {
                    using var doc = JsonDocument.Parse(normalizedArgs);
                    cwd = TryString(doc.RootElement, "cwd") ?? "";
                }
                catch (JsonException) { return ToolRisk.SystemCommand; }

                if (WorkspacePaths.VerifyCommandRoot(sandbox, cwd, guards) != WorkspacePathVerdict.Allowed)
                    return ToolRisk.SystemCommand;
                if (BuildCommandGrades.CommandOf(normalizedArgs) == BuildGrade.CacheBreak)
                    return ToolRisk.CacheBreak;
                if (bypassSandbox)
                    return ToolRisk.SystemCommand;
                if (GitCommandGrades.LocalWritesOnly(normalizedArgs))
                    return ToolRisk.RepositoryWrite;
                return GitCommandGrades.AllWritesAllowed(normalizedArgs, CommandTrust.VerbsOf(trustedCommands))
                    ? ToolRisk.WorkspaceCommand
                    : ToolRisk.SystemCommand;
            }

            default:
                return ToolRisk.SystemCommand;
        }
    }

    /// <summary>
    /// Determines whether an ACP permission request can auto-reply <c>allow_once</c> under Hub's
    /// <paramref name="approvalMode"/> using the shared <see cref="ToolApprovalPolicy"/> ladder.
    /// </summary>
    public static bool CanAutoApprove(
        AcpPermissionRequest request,
        string approvalMode,
        WorkspaceSandbox? sandbox,
        WorkspaceGuards? guards,
        IReadOnlyList<string>? trustedCommands = null,
        bool requireNetworkApproval = false,
        IEnumerable<string>? allowedDomains = null)
    {
        var risk = ClassifyPermissionRisk(request, sandbox, guards, trustedCommands,
            requireNetworkApproval, allowedDomains);
        return !ToolApprovalPolicy.RequiresApproval(approvalMode, risk);
    }

    /// <summary>
    /// Resolves a single external directory whose session grant moves an out-of-workspace ACP <c>read</c>,
    /// <c>search</c>, or <c>edit</c> request out of <see cref="ToolRisk.SystemCommand"/>. Returns null whenever
    /// locations span multiple directories, the grant cap is reached, or the simulated grant would still be
    /// refused (e.g., symlinked files, protected edit targets, or excluded directories).
    /// </summary>
    public static AcpDirectoryGrantCandidate? TryDirectoryGrantCandidate(
        AcpPermissionRequest request,
        WorkspaceSandbox? sandbox,
        WorkspaceGuards? guards)
    {
        var targets = ExtractTargetLocations(request.ToolCall);
        if (sandbox is null || guards is null || targets.Count == 0)
            return null;

        var kind = request.ToolCall.Kind.Trim().ToLowerInvariant();
        bool readOnly;
        if (kind is "read" or "search")
            readOnly = true;
        else if (kind == "edit")
            readOnly = false;
        else
            return null;

        if (ClassifyPermissionRisk(request, sandbox, guards) != ToolRisk.SystemCommand)
            return null;

        string? commonDir = null;
        string? commonKey = null;
        foreach (var loc in targets)
        {
            var allowed = readOnly
                ? IsReadLocationAllowed(sandbox, loc, guards)
                : WorkspacePaths.ResolveWrite(sandbox, loc, guards).IsAllowed;
            if (allowed) continue;

            if (string.IsNullOrWhiteSpace(loc) || !Path.IsPathRooted(loc)) return null;
            string full;
            try
            {
                full = Path.GetFullPath(loc.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return null;
            }

            var dir = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            if (WorkspacePaths.CanonicalRoot(dir) is not { } key) return null;

            if (commonKey is null)
            {
                commonKey = key;
                commonDir = dir;
            }
            else if (!string.Equals(commonKey, key, StringComparison.Ordinal))
            {
                return null;
            }
        }

        if (commonDir is null) return null;

        var (verdict, normalizedDir, _) = WorkspacePaths.ClassifyGrant(sandbox, guards, commonDir);
        if (readOnly)
        {
            if (verdict is not (GrantVerdict.Granted or GrantVerdict.GrantedReadOnly))
                return null;
        }
        else
        {
            // An edit inside a previously read-only non-protected directory can upgrade that grant to read/write.
            var upgradableReadOnly = verdict is GrantVerdict.AlreadyGranted or GrantVerdict.InsideGrant
                && !WorkspacePaths.IsProtected(normalizedDir, guards);
            if (verdict != GrantVerdict.Granted && !upgradableReadOnly)
                return null;
        }

        var (nextWrite, nextRead) = WorkspacePaths.SplitRoots(
            readOnly ? sandbox.Granted : [.. sandbox.Granted, normalizedDir],
            readOnly ? [.. sandbox.ReadOnlyRoots, normalizedDir] : sandbox.ReadOnlyRoots,
            guards);
        var landed = (readOnly ? nextRead : nextWrite)
            .Any(root => string.Equals(WorkspacePaths.CanonicalRoot(root), commonKey, StringComparison.Ordinal));
        if (!landed) return null;

        var simulated = new WorkspaceSandbox(sandbox.Primary, nextWrite, nextRead) { Files = sandbox.Files };
        if (ClassifyPermissionRisk(request, simulated, guards) == ToolRisk.SystemCommand)
            return null;

        return new AcpDirectoryGrantCandidate(normalizedDir, readOnly);
    }

    /// <summary>
    /// The text a <c>content</c> field carries, in every block shape ACP revisions use: a bare string, a
    /// <c>{text}</c> object, or an array of blocks — including the ones that wrap a block one level down
    /// (<c>{type:"content",content:{…}}</c>) and the ones whose text is elsewhere (<c>{type:"diff",path}</c>).
    /// A <c>terminal</c> block names a terminal rather than carrying a result, so it contributes nothing.
    /// </summary>
    private static string? ExtractContentText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind == JsonValueKind.Object) return TryString(content, "text");
        if (content.ValueKind != JsonValueKind.Array) return null;

        var parts = new List<string>();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.String)
            {
                if (block.GetString() is { Length: > 0 } bare) parts.Add(bare);
                continue;
            }
            if (block.ValueKind != JsonValueKind.Object) continue;
            var text = TryString(block, "type") switch
            {
                "content" when TryObject(block, "content", out var inner) => TryString(inner, "text"),
                "diff" when TryString(block, "path") is { } path => $"Updated {path}",
                _ => TryString(block, "text"),
            };
            if (text is { Length: > 0 }) parts.Add(text);
        }
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static List<AcpToolDiff> ExtractToolDiffs(JsonElement update)
    {
        var diffs = new List<AcpToolDiff>();
        if (!TryArray(update, "content", out var content)) return diffs;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(TryString(block, "type"), "diff", StringComparison.Ordinal)) continue;
            if (TryString(block, "path") is not { Length: > 0 } path) continue;
            if (!block.TryGetProperty("newText", out var newTextProp) || newTextProp.ValueKind != JsonValueKind.String)
                continue;
            string? oldText = null;
            if (block.TryGetProperty("oldText", out var oldTextProp) && oldTextProp.ValueKind == JsonValueKind.String)
                oldText = oldTextProp.GetString();
            diffs.Add(new AcpToolDiff(path, oldText, newTextProp.GetString()!));
        }
        return diffs;
    }

    /// <summary>A tool result: its content blocks first, then the raw output a CLI may report instead.</summary>
    private static string? ExtractToolOutput(JsonElement update)
    {
        if (ExtractContentText(update) is { Length: > 0 } content) return content;
        if (!update.TryGetProperty("rawOutput", out var raw) || raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.GetRawText();
    }

    internal static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object)
            return true;
        value = default;
        return false;
    }

    internal static bool TryArray(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Array)
            return true;
        value = default;
        return false;
    }

    internal static string? TryString(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static int? TryInt(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    internal static bool? TryBool(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v)
           && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;
}
