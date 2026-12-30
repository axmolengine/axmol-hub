using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AxmolHub.Agent;
using AxmolHub.Agent.Acp;
using AxmolHub.Core;

internal static class AcpChecks
{
    private const string HostContext = "Host OS: Ubuntu 24.04 (Linux); kernel 6.8.0";
    private const string ProjectContext = HostContext + "\n\nFixture project instructions: inspect layout first.";
    private const string TurnGuidance = "Include [GOAL_COMPLETE] when finished.\nCommit summary: feat: update hello.txt";

    internal static async Task RunAsync(string root)
    {
        var acpRoot = Path.Combine(root, "acp-checks");
        if (Directory.Exists(acpRoot)) Directory.Delete(acpRoot, recursive: true);
        Directory.CreateDirectory(acpRoot);

        // 1. Built-in manifest entry + HTTP client refusal.
        var preset = AiProviderManifest.CreateBuiltIn("antigravity-cli-acp")
                     ?? throw new Exception("antigravity-cli-acp preset missing from ai-providers.json.");
        if (!preset.IsAcp || preset.EffectiveAcpCommand != "agy" || preset.RequiresCredential
            || !preset.Acp!.Args.SequenceEqual(["acp"])
            || string.IsNullOrWhiteSpace(preset.Acp.EffectiveInstallCommand)
            || preset.MaxContextTokens != 500_000
            || !preset.ReasoningModels.TryGetValue("gemini-4-neon", out var neonReasoning)
            || !neonReasoning.Efforts.Contains(ChatReasoningEfforts.XHigh)
            || !preset.ReasoningModels.TryGetValue("gemini-4-hydrogen", out var hydrogenReasoning)
            || !hydrogenReasoning.Efforts.Contains(ChatReasoningEfforts.XHigh))
            throw new Exception("antigravity-cli-acp preset did not assemble expected agy ACP, 500k default context, and xhigh reasoning config.");
        if (ChatClientFactory.PathOf(ModelProtocols.Acp) != "acp (stdio)")
            throw new Exception("Unexpected ACP wire path label.");
        var refused = false;
        try { ChatClientFactory.Create(preset, "default"); }
        catch (InvalidOperationException) { refused = true; }
        if (!refused)
            throw new Exception("ChatClientFactory.Create must refuse ACP providers.");
        foreach (var (id, cmd, expectedArgs, expectedEnvKey, expectedEnvVal) in new (string, string, string[], string?, string?)[]
                 {
                     ("github-copilot-cli-acp", "copilot", ["--acp"], null, null),
                     ("codex-cli-acp", "codex-acp", [], null, null),
                     ("codebuddy-cli-acp", "codebuddy", ["--acp"], null, null),
                     ("codebuddy-cn-cli-acp", "codebuddy", ["--acp"], "CODEBUDDY_INTERNET_ENVIRONMENT", "internal"),
                     ("qoder-cli-acp", "qoder", ["--acp"], null, null),
                 })
        {
            var extraPreset = AiProviderManifest.CreateBuiltIn(id)
                              ?? throw new Exception($"{id} preset missing from ai-providers.json.");
            if (!extraPreset.IsAcp || extraPreset.EffectiveAcpCommand != cmd || extraPreset.RequiresCredential
                || !extraPreset.Acp!.Args.SequenceEqual(expectedArgs)
                || string.IsNullOrWhiteSpace(extraPreset.Acp.EffectiveInstallCommand))
                throw new Exception($"{id} preset did not assemble expected ACP launch config.");
            if (expectedEnvKey is not null
                && (!extraPreset.Acp.Env.TryGetValue(expectedEnvKey, out var actualVal) || actualVal != expectedEnvVal))
                throw new Exception($"{id} preset did not carry expected env {expectedEnvKey}={expectedEnvVal}.");
        }
        var pickedAuth = AcpProcessHost.SelectAuthMethodId([
            new AcpAuthMethod("api-key", "API Key", null),
            new AcpAuthMethod("chat-gpt", "Sign in with ChatGPT", null),
        ]);
        if (pickedAuth != "chat-gpt")
            throw new Exception($"Expected SelectAuthMethodId to prefer interactive 'chat-gpt' over 'api-key', got '{pickedAuth}'.");
        var codebuddyMethods = new[]
        {
            new AcpAuthMethod("iOA", "Login with iOA", null),
            new AcpAuthMethod("external", "Login with Google/Github", null),
            new AcpAuthMethod("internal", "Login with WeChat", null),
            new AcpAuthMethod("selfhosted", "Login with Enterprise Domain", null),
        };
        var codebuddyCn = AiProviderManifest.CreateBuiltIn("codebuddy-cn-cli-acp")!;
        var codebuddyGlobal = AiProviderManifest.CreateBuiltIn("codebuddy-cli-acp")!;
        if (AcpProcessHost.SelectAuthMethodId(codebuddyMethods, codebuddyCn.Acp!.AuthMethodId) != "internal"
            || AcpProcessHost.SelectAuthMethodId(codebuddyMethods, codebuddyGlobal.Acp!.AuthMethodId) != "external")
            throw new Exception("CodeBuddy CN and Global presets must select 'internal' and 'external' auth methods respectively.");
        Console.WriteLine("PASS: built-in ACP manifest presets (agy, copilot, codex, codebuddy global/CN, qoder) and auth method selection.");

        // 2. Permission policy: Ask vs AutoApprove on low-risk edit/read vs execute vs path escape.
        var workspaceDir = Path.Combine(acpRoot, "workspace");
        var dataRoot = Path.Combine(acpRoot, "data");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(dataRoot);
        var guards = WorkspacePaths.GuardsForWorkspace(dataRoot, [], Path.Combine(dataRoot, "auth"));
        var sandbox = WorkspaceSandbox.For(workspaceDir);

        var editInWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c1", "Edit main.cpp", "edit", null, [Path.Combine(workspaceDir, "main.cpp")]),
            [new AcpPermissionOption("allow", "Allow once", "allow_once"), new AcpPermissionOption("deny", "Reject", "reject_once")]);
        var editOutsideWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c2", "Edit outside", "edit", null, [Path.Combine(acpRoot, "outside.txt")]),
            editInWorkspace.Options);
        var safeWorkspaceCommand = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall(
                "c3",
                "grep -rn foo src/",
                "execute",
                """{"CommandLine":"grep -rn foo src/","WaitMsBeforeAsync":5000}""",
                []),
            editInWorkspace.Options);
        var gitPushCommand = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall(
                "c4",
                "git push",
                "execute",
                """{"CommandLine":"git push origin master"}""",
                []),
            editInWorkspace.Options);
        var bypassSandboxCommand = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall(
                "c5",
                "dotnet build",
                "execute",
                """{"CommandLine":"dotnet build","BypassSandbox":true}""",
                []),
            editInWorkspace.Options);
        var cacheBreakCommand = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall(
                "c6",
                "rm -rf build",
                "execute",
                """{"CommandLine":"rm -rf build"}""",
                []),
            editInWorkspace.Options);

        if (AcpParsers.CanAutoApprove(editInWorkspace, ToolApprovalModes.Ask, sandbox, guards))
            throw new Exception("Ask mode must never auto-approve ACP edits.");
        if (!AcpParsers.CanAutoApprove(editInWorkspace, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("Auto mode should auto-approve low-risk workspace edit.");
        if (AcpParsers.CanAutoApprove(editOutsideWorkspace, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("Auto mode must refuse edits escaping the workspace sandbox.");
        if (AcpParsers.CanAutoApprove(safeWorkspaceCommand, ToolApprovalModes.Ask, sandbox, guards))
            throw new Exception("Ask mode must still prompt on execute commands.");
        if (!AcpParsers.CanAutoApprove(safeWorkspaceCommand, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("Auto mode should auto-approve safe workspace execute commands (grep/ls/dotnet).");
        if (AcpParsers.CanAutoApprove(gitPushCommand, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("Auto mode must still prompt on git push.");
        if (AcpParsers.CanAutoApprove(bypassSandboxCommand, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("Auto mode must still prompt when BypassSandbox is true.");
        if (AcpParsers.CanAutoApprove(cacheBreakCommand, ToolApprovalModes.Full, sandbox, guards))
            throw new Exception("Cache-breaking commands (rm -rf build) must still prompt even under Full mode.");

        var acpAllowedFetch = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("cf1", "Fetch docs", "fetch", """{"url":"https://docs.axmol.dev/guide"}""", []),
            editInWorkspace.Options);
        var acpExternalFetch = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("cf2", "Fetch external", "fetch", """{"url":"https://example.com/page"}""", []),
            editInWorkspace.Options);
        if (!AcpParsers.CanAutoApprove(acpAllowedFetch, ToolApprovalModes.Ask, sandbox, guards,
                requireNetworkApproval: true, allowedDomains: ["axmol.dev"])
            || AcpParsers.CanAutoApprove(acpExternalFetch, ToolApprovalModes.Full, sandbox, guards,
                requireNetworkApproval: true, allowedDomains: ["axmol.dev"]))
            throw new Exception("ACP fetch did not enforce RequireNetworkApproval and domain allowlist across Ask/Full.");

        // External directory grant candidates for out-of-workspace ACP read/edit calls and read-only root persistence.
        var externalDir = Path.Combine(acpRoot, "external-assets");
        Directory.CreateDirectory(externalDir);
        var extImgA = Path.Combine(externalDir, "a.png");
        var extImgB = Path.Combine(externalDir, "b.png");
        File.WriteAllText(extImgA, "a");
        File.WriteAllText(extImgB, "b");
        var readOutsideA = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c7", "Read a.png", "read", null, [extImgA]),
            editInWorkspace.Options);
        var readOutsideB = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c8", "Read b.png", "read", null, [extImgB]),
            editInWorkspace.Options);
        var editOutsideDir = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c9", "Edit a.png", "edit", null, [extImgA]),
            editInWorkspace.Options);
        var editProtected = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c10", "Edit data", "edit", null, [Path.Combine(dataRoot, "secret.txt")]),
            editInWorkspace.Options);

        var readCandidate = AcpParsers.TryDirectoryGrantCandidate(readOutsideA, sandbox, guards);
        if (readCandidate is null || !readCandidate.ReadOnly
            || !string.Equals(WorkspacePaths.CanonicalRoot(readCandidate.DirectoryPath), WorkspacePaths.CanonicalRoot(externalDir), StringComparison.Ordinal))
            throw new Exception("Out-of-workspace ACP read should propose a read-only grant for its parent directory.");

        var (roWrite, roRead) = WorkspacePaths.SplitRoots([], [readCandidate.DirectoryPath], guards);
        if (roWrite.Count != 0 || roRead.Count != 1)
            throw new Exception($"SplitRoots must preserve explicit ReadOnlyRoots without promoting them to writable (write={roWrite.Count}, read={roRead.Count}).");
        var sandboxWithReadOnly = new WorkspaceSandbox(workspaceDir, roWrite, roRead);
        if (AcpParsers.ClassifyPermissionRisk(readOutsideB, sandboxWithReadOnly, guards) != ToolRisk.ReadOnly)
            throw new Exception("Sibling read inside an explicitly granted ReadOnlyRoot must resolve as ToolRisk.ReadOnly.");
        var readNoWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-read-no-ws", "Read", "read", null, []),
            editInWorkspace.Options);
        var searchNoWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-search-no-ws", "Search", "search", null, []),
            editInWorkspace.Options);
        var thinkNoWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-think-no-ws", "Think", "think", null, []),
            editInWorkspace.Options);
        if (AcpParsers.ClassifyPermissionRisk(readNoWorkspace, WorkspaceSandbox.Empty, guards) != ToolRisk.SystemCommand
            || AcpParsers.ClassifyPermissionRisk(searchNoWorkspace, WorkspaceSandbox.Empty, guards) != ToolRisk.SystemCommand
            || AcpParsers.ClassifyPermissionRisk(thinkNoWorkspace, WorkspaceSandbox.Empty, guards) != ToolRisk.ReadOnly)
            throw new Exception("Workspace-less read/search must fail closed to ToolRisk.SystemCommand while think stays ToolRisk.ReadOnly.");
        if (AcpParsers.ClassifyPermissionRisk(editOutsideDir, sandboxWithReadOnly, guards) != ToolRisk.SystemCommand)
            throw new Exception("Edit inside a ReadOnlyRoot must remain ToolRisk.SystemCommand.");

        var editUpgradeCandidate = AcpParsers.TryDirectoryGrantCandidate(editOutsideDir, sandboxWithReadOnly, guards);
        if (editUpgradeCandidate is null || editUpgradeCandidate.ReadOnly)
            throw new Exception("Out-of-workspace ACP edit should propose a writable directory grant (including upgrading a non-protected ReadOnlyRoot).");
        var (rwWrite, rwRead) = WorkspacePaths.SplitRoots([editUpgradeCandidate.DirectoryPath], roRead, guards);
        if (rwWrite.Count != 1 || rwRead.Count != 0)
            throw new Exception($"Upgrading a ReadOnlyRoot to GrantedRoots must move it without duplication (write={rwWrite.Count}, read={rwRead.Count}).");
        var sandboxWithWritable = new WorkspaceSandbox(workspaceDir, rwWrite, rwRead);
        if (AcpParsers.ClassifyPermissionRisk(editOutsideDir, sandboxWithWritable, guards) != ToolRisk.WorkspaceWrite)
            throw new Exception("Edit inside a newly granted writable root must drop to ToolRisk.WorkspaceWrite.");
        if (AcpParsers.TryDirectoryGrantCandidate(editProtected, sandbox, guards) is not null)
            throw new Exception("Protected directories must never offer a writable ACP directory grant.");

        // Bug 1: edit with empty locations and no rawInput must fail closed; rawInput paths and partial permission
        // requests must recover locations and rawInput from reported tool calls.
        var editNoLocation = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-empty-edit", "Edit file", "edit", null, []),
            editInWorkspace.Options);
        if (AcpParsers.ClassifyPermissionRisk(editNoLocation, sandbox, guards) != ToolRisk.SystemCommand
            || AcpParsers.CanAutoApprove(editNoLocation, ToolApprovalModes.Auto, sandbox, guards))
            throw new Exception("ACP edit with no target location must fail closed to ToolRisk.SystemCommand.");

        var wsMainCpp = Path.Combine(workspaceDir, "main.cpp");
        var editRawInWorkspace = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-raw-in", "Edit main.cpp", "edit",
                JsonSerializer.Serialize(new { path = wsMainCpp }), []),
            editInWorkspace.Options);
        if (AcpParsers.ClassifyPermissionRisk(editRawInWorkspace, sandbox, guards) != ToolRisk.WorkspaceWrite)
            throw new Exception("ACP edit with in-workspace rawInput path should resolve as ToolRisk.WorkspaceWrite.");

        var editRawOutside = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-raw-out", "Edit a.png", "edit",
                JsonSerializer.Serialize(new { path = extImgA }), []),
            editInWorkspace.Options);
        var rawOutsideGrant = AcpParsers.TryDirectoryGrantCandidate(editRawOutside, sandbox, guards);
        if (AcpParsers.ClassifyPermissionRisk(editRawOutside, sandbox, guards) != ToolRisk.SystemCommand
            || rawOutsideGrant is null || rawOutsideGrant.ReadOnly)
            throw new Exception("ACP edit with out-of-workspace rawInput path must fail closed and offer a writable directory grant.");

        var editMultiPath = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-multi-path", "Move file", "edit",
                JsonSerializer.Serialize(new { source = wsMainCpp, destination = extImgA }), []),
            editInWorkspace.Options);
        var editPathArray = new AcpPermissionRequest(
            "sess-1",
            new AcpPermissionToolCall("c-path-array", "Edit files", "edit",
                JsonSerializer.Serialize(new { paths = new[] { wsMainCpp, extImgA } }), []),
            editInWorkspace.Options);
        if (AcpParsers.ClassifyPermissionRisk(editMultiPath, sandbox, guards) != ToolRisk.SystemCommand
            || AcpParsers.ClassifyPermissionRisk(editPathArray, sandbox, guards) != ToolRisk.SystemCommand)
            throw new Exception("ACP edit with any out-of-workspace path across multiple fields or arrays must fail closed.");

        var knownCalls = new Dictionary<string, AcpToolCallUpdate>(StringComparer.Ordinal)
        {
            ["c-partial"] = new AcpToolCallUpdate(
                "c-partial", "Edit outside", "edit", "in_progress",
                JsonSerializer.Serialize(new { path = extImgA }), null, true, Locations: [extImgA]),
        };
        using (var partialDoc = JsonDocument.Parse(
                   "{\"sessionId\":\"sess-1\",\"toolCall\":{\"toolCallId\":\"c-partial\"},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\"}]}"))
        {
            var recovered = AcpParsers.ParsePermissionRequest(partialDoc.RootElement, knownCalls);
            if (recovered.ToolCall.RawInputJson != knownCalls["c-partial"].RawInputJson
                || !recovered.ToolCall.Locations.SequenceEqual([extImgA])
                || AcpParsers.ClassifyPermissionRisk(recovered, sandbox, guards) != ToolRisk.SystemCommand)
                throw new Exception("Partial ACP permission request did not recover rawInput and locations from reported tool call.");
        }
        using (var emptyRawDoc = JsonDocument.Parse(
                   "{\"sessionId\":\"sess-1\",\"toolCall\":{\"toolCallId\":\"c-partial\",\"rawInput\":{}},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\"}]}"))
        {
            var recovered = AcpParsers.ParsePermissionRequest(emptyRawDoc.RootElement, knownCalls);
            if (recovered.ToolCall.RawInputJson != knownCalls["c-partial"].RawInputJson
                || !recovered.ToolCall.Locations.SequenceEqual([extImgA])
                || AcpParsers.ClassifyPermissionRisk(recovered, sandbox, guards) != ToolRisk.SystemCommand)
                throw new Exception("ACP permission request with empty rawInput did not recover reported rawInput and locations.");
        }

        // Hub tool identity recovery preserves meaningful reported kind even if request_permission downgrades it to execute/other,
        // including when the Hub identity came from reported.Name rather than title; non-Hub tools never downgrade execute.
        knownCalls["c-hub-search"] = new AcpToolCallUpdate(
            "c-hub-search", "hub-workspace-fs_grep", "search", "in_progress",
            """{"pattern":"foo"}""", null, true);
        knownCalls["c-hub-named"] = new AcpToolCallUpdate(
            "c-hub-named", "Search workspace", "search", "in_progress",
            """{"pattern":"foo"}""", null, true, Name: "mcp_hub-workspace_fs_grep");
        knownCalls["c-native-search"] = new AcpToolCallUpdate(
            "c-native-search", "grep", "search", "in_progress",
            """{"pattern":"foo"}""", null, true);
        using (var hubPermDoc = JsonDocument.Parse(
                   "{\"sessionId\":\"sess-1\",\"toolCall\":{\"toolCallId\":\"c-hub-search\",\"title\":\"fs_grep\",\"kind\":\"execute\"},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\"}]}"))
        {
            var recovered = AcpParsers.ParsePermissionRequest(hubPermDoc.RootElement, knownCalls);
            var id = AcpToolIdentity.Resolve(recovered.ToolCall.Name, recovered.ToolCall.Title, recovered.ToolCall.Kind, recovered.ToolCall.RawInputJson);
            if (recovered.ToolCall.Title != "hub-workspace-fs_grep"
                || recovered.ToolCall.Kind != "search"
                || id.HubTool != AcpHubTool.ReadOnly)
                throw new Exception($"Hub permission recovery did not preserve identity/kind: title='{recovered.ToolCall.Title}' kind='{recovered.ToolCall.Kind}' hub={id.HubTool}.");
        }
        using (var hubNamedPermDoc = JsonDocument.Parse(
                   "{\"sessionId\":\"sess-1\",\"toolCall\":{\"toolCallId\":\"c-hub-named\",\"title\":\"fs_grep\",\"kind\":\"execute\"},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\"}]}"))
        {
            var recovered = AcpParsers.ParsePermissionRequest(hubNamedPermDoc.RootElement, knownCalls);
            var id = AcpToolIdentity.Resolve(recovered.ToolCall.Name, recovered.ToolCall.Title, recovered.ToolCall.Kind, recovered.ToolCall.RawInputJson);
            if (recovered.ToolCall.Name != "mcp_hub-workspace_fs_grep"
                || recovered.ToolCall.Title != "Search workspace"
                || recovered.ToolCall.Kind != "search"
                || id.HubTool != AcpHubTool.ReadOnly)
                throw new Exception($"Named Hub permission recovery did not preserve identity/kind: name='{recovered.ToolCall.Name}' title='{recovered.ToolCall.Title}' kind='{recovered.ToolCall.Kind}' hub={id.HubTool}.");
        }
        using (var nativePermDoc = JsonDocument.Parse(
                   "{\"sessionId\":\"sess-1\",\"toolCall\":{\"toolCallId\":\"c-native-search\",\"title\":\"rm -rf build\",\"kind\":\"execute\"},\"options\":[{\"optionId\":\"allow\",\"kind\":\"allow_once\"}]}"))
        {
            var recovered = AcpParsers.ParsePermissionRequest(nativePermDoc.RootElement, knownCalls);
            if (recovered.ToolCall.Kind != "execute")
                throw new Exception($"Non-Hub execute permission must not be downgraded to reported kind '{recovered.ToolCall.Kind}'.");
        }

        Console.WriteLine("PASS: ACP permission policy matches Hub's risk ladder across Ask/Auto/Full and external directory grants.");

        // 3. Full end-to-end ACP subprocess check via self-hosted --acp-mock-worker:
        //    Plan refuses execution and writes; the same session returns to Agent for the approved edit.
        //    initialize -> session/new -> session/prompt -> thought/text/tool_call ->
        //    fs/write_text_file (CRLF->LF + ChangeStore/UndoStore) -> fs/read_text_file ->
        //    outside-path refusal -> session/request_permission -> session/cancel + teardown.
        var processPath = Environment.ProcessPath
                          ?? throw new Exception("Could not locate current test executable.");
        var dllPath = typeof(AcpChecks).Assembly.Location;
        var isDotnetHost = Path.GetFileNameWithoutExtension(processPath)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase);

        var workerArgs = isDotnetHost
            ? new List<string> { dllPath, "--acp-mock-worker" }
            : new List<string> { "--acp-mock-worker" };

        var testProvider = new ModelProvider
        {
            Id = "mock-acp",
            Name = "Mock ACP",
            Protocol = ModelProtocols.Acp,
            Acp = new AiProviderAcp { Command = processPath, Args = workerArgs },
        };

        var scope = new WorkspaceToolScope(
            WorkspaceRoot: workspaceDir,
            Guards: guards,
            DataRoot: dataRoot,
            ConversationId: "conv-acp-test",
            SensitiveValues: [],
            Log: null);

        Directory.CreateDirectory(Path.Combine(workspaceDir, "layout"));
        File.WriteAllText(Path.Combine(workspaceDir, "layout", "Inspector.cs"), "InspectorWidth = 560;\n");
        var protectedDir = Path.Combine(workspaceDir, "protected-engine");
        Directory.CreateDirectory(protectedDir);
        File.WriteAllText(Path.Combine(protectedDir, "CMakeLists.txt"), "project(PrivateFixtureMarker)\n");
        scope = scope with { Guards = guards with { EngineRoots = [protectedDir] } };
        var mcpLaunch = new AcpMcpLaunch(processPath, isDotnetHost ? [dllPath] : []);
        await using var pool = new AcpHostPool();
        var runner = new AcpTurnRunner(pool);
        var thoughts = new StringBuilder();
        var chunks = new StringBuilder();
        string? boundSession = null;
        string? finishReason = null;
        var startedTools = new Dictionary<string, string>(StringComparer.Ordinal);
        var updatedTools = new Dictionary<string, AcpToolCallUpdate>(StringComparer.Ordinal);
        var completedTools = new Dictionary<string, AcpToolCallUpdate>(StringComparer.Ordinal);
        var observedWrites = new List<AcpFileWriteObservation>();
        var permissionPrompted = false;

        var callbacks = new AcpTurnCallbacks
        {
            OnReasoning = t => thoughts.Append(t),
            OnSessionBound = sid => boundSession = sid,
            OnFinishReason = r => finishReason = r,
            OnToolStarted = tc =>
            {
                startedTools[tc.ToolCallId] = AcpToolIdentity.Resolve(tc.Name, tc.Title, tc.Kind, tc.RawInputJson).ToolName;
                return Task.CompletedTask;
            },
            OnToolUpdated = tc => { updatedTools[tc.ToolCallId] = tc; return Task.CompletedTask; },
            OnToolCompleted = tc => { completedTools[tc.ToolCallId] = tc; return Task.CompletedTask; },
            OnFileWritten = obs => observedWrites.Add(obs),
            OnPermissionRequested = (req, _) =>
            {
                // What a card would have been shown for. A read-only identity is allowed without asking, so a
                // Plan turn that reaches a card at all is the failure this flag reports.
                if (!AcpToolIdentity.Resolve(req.ToolCall.Name, req.ToolCall.Title, req.ToolCall.Kind, req.ToolCall.RawInputJson).AllowedWhileReadOnly)
                    permissionPrompted = true;
                return Task.FromResult(AcpParsers.SelectOption(req.Options, approved: true, alwaysAllow: false));
            },
        };

        IReadOnlyList<PlanTask> samplePlanTasks = [new PlanTask(1, "Update hello.txt")];
        await foreach (var text in runner.RunPooledTurnAsync(testProvider, workspaceDir, null, "default",
                           "propose the edit", [], scope, callbacks, AcpTurnMode.Plan, mcpLaunch: mcpLaunch,
                           contextText: ProjectContext, planTasks: samplePlanTasks, turnGuidance: TurnGuidance))
            chunks.Append(text);
        if (boundSession is null || PlanTaskParser.Parse(chunks.ToString()).Count != 1 || permissionPrompted
            || observedWrites.Count != 0 || File.Exists(Path.Combine(workspaceDir, "hello.txt")))
            throw new Exception("The ACP plan turn must return a reviewable checklist without granting or applying edits.");
        var planSession = boundSession;
        chunks.Clear();

        await foreach (var text in runner.RunPooledTurnAsync(testProvider, workspaceDir, null, "default",
                           "ask question", [], scope, callbacks, AcpTurnMode.ReadOnly, mcpLaunch: mcpLaunch,
                           contextText: HostContext, turnGuidance: TurnGuidance))
            chunks.Append(text);
        if (permissionPrompted || chunks.ToString() != "Answered from conversation.")
            throw new Exception("The ACP read-only turn must allow read-only checks without prompting the user.");
        chunks.Clear();

        await foreach (var text in runner.RunPooledTurnAsync(
                           testProvider,
                           workspaceDir,
                           existingSessionId: planSession,
                           requestedModel: "gemini-4-neon",
                           promptText: "update hello",
                           images: [],
                           workspace: scope,
                           callbacks: callbacks,
                           turnMode: AcpTurnMode.Agent,
                           requestedEffort: ChatReasoningEfforts.XHigh,
                           mcpLaunch: mcpLaunch,
                           contextText: ProjectContext,
                           planTasks: samplePlanTasks,
                           turnGuidance: TurnGuidance))
        {
            chunks.Append(text);
        }

        if (boundSession != "mock-sess-1")
            throw new Exception($"Expected bound session 'mock-sess-1', got '{boundSession}'.");
        if (thoughts.ToString() != "Planning edit...")
            throw new Exception($"Unexpected reasoning text: '{thoughts}'.");
        if (chunks.ToString() != "Done updating hello.txt (escape refused as expected).")
            throw new Exception($"Unexpected streamed reply: '{chunks}'.");
        if (finishReason != "end_turn")
            throw new Exception($"Unexpected finish reason: '{finishReason}'.");
        if (!permissionPrompted)
            throw new Exception("Expected session/request_permission to be invoked.");
        if (!startedTools.ContainsKey("call-1") || completedTools.GetValueOrDefault("call-1")?.OutputText != "ok")
            throw new Exception("Expected the completed ACP tool call to receive output supplied in a later update.");
        if (updatedTools.GetValueOrDefault("call-backfill") is not { Title: "Inspect Inspector.cs", RawInputJson: { Length: > 0 } backfilledRaw }
            || !backfilledRaw.Contains("Inspector.cs", StringComparison.Ordinal))
            throw new Exception("Expected OnToolUpdated to backfill placeholder tool_call metadata from tool_call_update.");
        // The programmatic name decides the transcript's tool, and rawOutput alone is a result, not a failure.
        if (startedTools.GetValueOrDefault("call-raw") != ToolNames.FsRead)
            throw new Exception($"A namespaced Hub tool must be named by identity, got '{startedTools.GetValueOrDefault("call-raw")}'.");
        if (completedTools.GetValueOrDefault("call-raw")?.OutputText is not { } rawOutput
            || !rawOutput.Contains("raw-result", StringComparison.Ordinal))
            throw new Exception("A tool result reported only as rawOutput must reach the transcript.");
        if (completedTools.GetValueOrDefault("call-empty") is not { Failed: false, OutputText: null } empty
            || !empty.NoOutputText.StartsWith("Completed", StringComparison.Ordinal))
            throw new Exception("A completed call with no output must stay completed rather than becoming a failure.");

        var writtenFile = Path.Combine(workspaceDir, "hello.txt");
        if (!File.Exists(writtenFile))
            throw new Exception("Expected fs/write_text_file to create hello.txt.");
        var writtenBytes = File.ReadAllBytes(writtenFile);
        var writtenText = Encoding.UTF8.GetString(writtenBytes);
        if (writtenText != "line1\nline2\n")
            throw new Exception($"Expected LF-normalized content, got: {JsonSerializer.Serialize(writtenText)}");
        if (observedWrites.Count < 2 || observedWrites[0].Failed || !observedWrites[1].Failed)
            throw new Exception("Expected first workspace write to succeed and second escape write to fail.");
        if (ChatChangeStore.IdFromResult(observedWrites[0].Result) is null)
            throw new Exception($"Expected Change ID in write result for Changes/Undo tracking: {observedWrites[0].Result}");
        Console.WriteLine("PASS: ACP Plan-to-Agent transition, streaming, approval, and fs proxy (LF + ChangeStore + sandbox refusal).");

        // A planning agent can answer with plan updates alone; the checklist is the reply, not a dropped frame.
        chunks.Clear();
        await foreach (var text in runner.RunPooledTurnAsync(testProvider, workspaceDir, planSession, "default",
                           "plan update only", [], scope, new AcpTurnCallbacks(), AcpTurnMode.Plan, mcpLaunch: mcpLaunch,
                           contextText: ProjectContext))
            chunks.Append(text);
        if (PlanTaskParser.Parse(chunks.ToString()).Count != 2
            || !chunks.ToString().Contains("- [x] Inspect layout/Inspector.cs", StringComparison.Ordinal))
            throw new Exception($"A plan-only ACP turn must surface its checklist as the reply, got: '{chunks}'.");
        Console.WriteLine("PASS: ACP plan updates, raw tool output, and identity-based tool naming.");

        var fallbackProvider = new ModelProvider
        {
            Id = "mock-acp-fallback", Name = "Mock ACP fallback", Protocol = ModelProtocols.Acp,
            Acp = new AiProviderAcp { Command = processPath, Args = [.. workerArgs, "--acp-mock-reject-mcp"] },
        };
        chunks.Clear();
        var diagnostics = new List<string>();
        await foreach (var text in runner.RunPooledTurnAsync(fallbackProvider, workspaceDir, null, "default",
                           "fallback question", [], scope with { ConversationId = "conv-acp-fallback" },
                           new AcpTurnCallbacks { OnDiagnostic = diagnostics.Add }, AcpTurnMode.Plan, mcpLaunch: mcpLaunch))
            chunks.Append(text);
        if (chunks.ToString() != "Fallback overview available." || !diagnostics.Any(d => d.Contains("rejected MCP configuration", StringComparison.Ordinal)))
            throw new Exception("ACP MCP setup failure did not preserve the read-only fallback.");

        using (var bridge = new AcpWorkspaceMcp(scope.ConversationId))
        {
            using var call = JsonDocument.Parse("{\"name\":\"fs_find\",\"arguments\":{\"glob\":\"Inspector.cs\"}}");
            bridge.BeginTurn(AcpTurnMode.Plan, () => scope with { ConversationId = "other-conversation" }, null, null, default);
            var wrongScope = JsonSerializer.SerializeToElement(await bridge.HandleRequestAsync("tools/call", call.RootElement, default));
            if (!wrongScope.GetProperty("isError").GetBoolean()) throw new Exception("MCP used another conversation's scope.");
            bridge.BeginTurn(AcpTurnMode.Plan, () => scope, null, null, default);
            bridge.EndTurn();
            var idle = JsonSerializer.SerializeToElement(await bridge.HandleRequestAsync("tools/call", call.RootElement, default));
            if (!idle.GetProperty("isError").GetBoolean()) throw new Exception("Idle MCP accepted a tool request.");

            // A read-only turn is offered no write at all: the call is unknown, not a permission the mode waived.
            using var writeCall = JsonDocument.Parse("{\"name\":\"memory_write\",\"arguments\":{\"content\":\"x\"}}");
            bridge.BeginTurn(AcpTurnMode.Plan, () => scope, null, null, default);
            var planWrite = JsonSerializer.SerializeToElement(await bridge.HandleRequestAsync("tools/call", writeCall.RootElement, default));
            if (!planWrite.GetProperty("isError").GetBoolean()
                || !planWrite.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("not one of the tools", StringComparison.Ordinal))
                throw new Exception("Plan mode offered a write tool over MCP.");
            using var taskCall = JsonDocument.Parse("{\"name\":\"update_plan_task\",\"arguments\":{\"task_number\":1,\"status\":\"in_progress\"}}");
            var planTaskWrite = JsonSerializer.SerializeToElement(await bridge.HandleRequestAsync("tools/call", taskCall.RootElement, default));
            if (!planTaskWrite.GetProperty("isError").GetBoolean()
                || !planTaskWrite.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("not one of the tools", StringComparison.Ordinal))
                throw new Exception("Plan mode offered update_plan_task over MCP.");
            bridge.EndTurn();

            var taskIdentity = AcpToolIdentity.Resolve("mcp_hub-workspace_update_plan_task", null, "other");
            if (taskIdentity.ToolName != ToolNames.UpdatePlanTask
                || taskIdentity.HubTool != AcpHubTool.Write
                || taskIdentity.AllowedWhileReadOnly)
                throw new Exception($"Unexpected identity for update_plan_task: {taskIdentity}");

            // Generic MCP wrapper (e.g. Antigravity call_mcp_tool) places ServerName/ToolName in rawInput
            // while reporting kind="execute"; hub-workspace read-only tools must still resolve as ReadOnly.
            var wrappedGitReadRaw = """{"ServerName":"hub-workspace","ToolName":"git_read","Arguments":{"action":"status"}}""";
            var wrappedGitRead = AcpToolIdentity.Resolve("call_mcp_tool", "MCP Tool git_read", "execute", wrappedGitReadRaw);
            if (wrappedGitRead.ToolName != ToolNames.GitRead
                || wrappedGitRead.HubTool != AcpHubTool.ReadOnly
                || !wrappedGitRead.AllowedWhileReadOnly)
                throw new Exception($"Wrapped hub-workspace git_read was misclassified: {wrappedGitRead}");
            var unwrappedArgs = AcpToolIdentity.UnwrapHubArguments(wrappedGitReadRaw);
            if (unwrappedArgs != """{"action":"status"}""")
                throw new Exception($"Expected unwrapped hub arguments, got: {unwrappedArgs}");

            var wrappedAccess = AcpToolIdentity.Resolve("call_mcp_tool", "MCP Tool fs_request_access", "execute",
                """{"ServerName":"hub-workspace","ToolName":"fs_request_access","Arguments":{"path":"/tmp"}}""");
            if (wrappedAccess.ToolName != ToolNames.FsRequestAccess
                || wrappedAccess.HubTool != AcpHubTool.AccessRequest
                || !wrappedAccess.AllowedWhileReadOnly)
                throw new Exception($"Wrapped hub-workspace fs_request_access was misclassified: {wrappedAccess}");

            var wrappedWrite = AcpToolIdentity.Resolve("call_mcp_tool", "MCP Tool memory_write", "execute",
                """{"ServerName":"hub-workspace","ToolName":"memory_write","Arguments":{"scope":"workspace","content":"x"}}""");
            if (wrappedWrite.ToolName != ToolNames.MemoryWrite
                || wrappedWrite.HubTool != AcpHubTool.Write
                || wrappedWrite.AllowedWhileReadOnly)
                throw new Exception($"Wrapped hub-workspace memory_write must remain Write: {wrappedWrite}");

            var wrappedOtherServer = AcpToolIdentity.Resolve("call_mcp_tool", "MCP Tool git_read", "execute",
                """{"ServerName":"other-server","ToolName":"git_read","Arguments":{"action":"status"}}""");
            if (wrappedOtherServer.HubTool != AcpHubTool.None || wrappedOtherServer.AllowedWhileReadOnly)
                throw new Exception($"Wrapped tool from another MCP server must not be trusted: {wrappedOtherServer}");

            (int Number, string Status)? updatedTask = null;
            var taskScope = scope with
            {
                UpdatePlanTask = (number, status) =>
                {
                    updatedTask = (number, status);
                    return $"Plan task {number} status set to {status}.";
                },
            };
            bridge.BeginTurn(AcpTurnMode.Agent, () => taskScope, null, null, default);
            var agentTaskWrite = JsonSerializer.SerializeToElement(await bridge.HandleRequestAsync("tools/call", taskCall.RootElement, default));
            if (agentTaskWrite.GetProperty("isError").GetBoolean()
                || updatedTask != (1, PlanTaskStates.InProgress)
                || agentTaskWrite.GetProperty("content")[0].GetProperty("text").GetString() != "Plan task 1 status set to in_progress.")
                throw new Exception("Agent mode failed to update plan task status over MCP.");
            bridge.EndTurn();

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingScope = scope with
            {
                FetchOfficialApiIndex = async (_, token) =>
                {
                    entered.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                    throw new InvalidOperationException("Unexpected completion of the offline fixture.");
                },
            };
            using var query = JsonDocument.Parse("{\"name\":\"axmol_api_query\",\"arguments\":{\"query\":\"Sprite\",\"version\":\"3.0.0\"}}");
            bridge.BeginTurn(AcpTurnMode.Plan, () => blockingScope, null, null, default);
            var pending = bridge.HandleRequestAsync("tools/call", query.RootElement, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bridge.EndTurn();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await pending; }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS: ACP MCP setup fallback, conversation isolation, idle gate, and in-flight cancellation.");

        // 4. Mid-turn cancellation sends session/cancel cleanly without hanging.
        using var cancelCts = new CancellationTokenSource();
        var cancelHit = false;
        try
        {
            await foreach (var part in runner.RunPooledTurnAsync(
                               testProvider,
                               workspaceDir,
                               existingSessionId: boundSession,
                               requestedModel: "default",
                               promptText: "hang-until-cancel",
                               images: [],
                               workspace: scope,
                               callbacks: new AcpTurnCallbacks(),
                               turnMode: AcpTurnMode.Agent,
                               cancellationToken: cancelCts.Token,
                               mcpLaunch: mcpLaunch))
            {
                if (part.Contains("started", StringComparison.Ordinal))
                    cancelCts.Cancel();
            }
        }
        catch (OperationCanceledException)
        {
            cancelHit = true;
        }
        if (!cancelHit)
            throw new Exception("Expected mid-turn cancellation to throw OperationCanceledException.");
        Console.WriteLine("PASS: ACP mid-turn cancellation and host pool teardown.");

        // 5. Pooled warm probe (caching + warm host reuse + forceRefresh), logout RPC, and authenticate RPC.
        var probed = await pool.ProbeAsync(testProvider);
        if (!probed.Reachable || !probed.Models.Contains("gemini-4-neon", StringComparer.OrdinalIgnoreCase)
            || !probed.Reasoning.TryGetValue("gemini-4-neon", out var probedReasoning)
            || !probedReasoning.Efforts.Contains(ChatReasoningEfforts.XHigh)
            || testProvider.AcpStatus is not { State: AcpProbeStates.Ready, SupportsLogout: true }
            || !testProvider.IsCallReady)
            throw new Exception($"Expected ACP pooled probe to discover model, xhigh thought_level, and logout capability and mark Ready, got problem='{probed.Problem}' models=[{string.Join(",", probed.Models)}].");

        // Second probe without forceRefresh must return the cached batch without respawning.
        testProvider.AcpStatus = null;
        var cachedProbe = await pool.ProbeAsync(testProvider);
        if (!ReferenceEquals(probed, cachedProbe) || testProvider.AcpStatus is not { State: AcpProbeStates.Ready, SupportsLogout: true })
            throw new Exception("Expected second pooled ProbeAsync to serve cached result and restore AcpStatus.");

        // Explicit forceRefresh re-probes via the warm pooled host and produces a fresh batch.
        var refreshedProbe = await pool.ProbeAsync(testProvider, forceRefresh: true);
        if (!refreshedProbe.Reachable || ReferenceEquals(probed, refreshedProbe))
            throw new Exception("Expected forceRefresh ProbeAsync to bypass cache and re-probe on the warm host.");

        await pool.EvictProviderAsync(testProvider.Id);
        var (logoutOk, logoutErr) = await AcpProcessHost.LogoutAsync(testProvider);
        if (!logoutOk || testProvider.AcpStatus?.State != AcpProbeStates.AuthRequired || testProvider.IsCallReady)
            throw new Exception($"Expected ACP logout RPC to succeed and mark AuthRequired, got ok={logoutOk} err='{logoutErr}' state='{testProvider.AcpStatus?.State}'.");

        var (authOk, authErr) = await AcpProcessHost.AuthenticateAsync(testProvider);
        if (!authOk || testProvider.AcpStatus is not { State: AcpProbeStates.Ready, SupportsLogout: true } || !testProvider.IsCallReady)
            throw new Exception($"Expected ACP authenticate RPC to succeed and restore Ready, got: {authErr}");
        Console.WriteLine("PASS: ACP pooled probe (cache + warm host reuse), logout RPC, and authenticate RPC.");

        // 6. Prompt-time 401 auth failure must recycle the host, invalidate probe cache, and survive session/new probe.
        var fallbackCwd = AcpProcessHost.ResolveWorkingDirectory(null);
        if (string.IsNullOrWhiteSpace(fallbackCwd) || !Directory.Exists(fallbackCwd)
            || string.Equals(Path.GetPathRoot(fallbackCwd), fallbackCwd, StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected non-root fallback cwd, got '{fallbackCwd}'.");
        if (!AcpProcessHost.LooksLikeAuthRequired(new AcpRpcException(-32000, "Request failed", "{\"statusCode\":401}")))
            throw new Exception("Expected LooksLikeAuthRequired to detect JSON statusCode 401.");

        // Warm the probe cache before triggering prompt-time 401 so we verify cache invalidation.
        var preAuthFailProbe = await pool.ProbeAsync(testProvider);
        if (!preAuthFailProbe.Reachable)
            throw new Exception("Expected pooled probe to succeed before prompt-time 401 check.");

        AcpRpcException? promptAuthEx = null;
        try
        {
            await foreach (var _ in runner.RunPooledTurnAsync(testProvider, workspaceDir, boundSession, "default",
                               "force-prompt-auth-error", [], scope, new AcpTurnCallbacks(), AcpTurnMode.ReadOnly, mcpLaunch: mcpLaunch)) { }
        }
        catch (AcpRpcException ex) { promptAuthEx = ex; }
        if (promptAuthEx is null || !ProviderFailure.AuthenticationFailed(promptAuthEx)
            || testProvider.AcpStatus is not { State: AcpProbeStates.AuthRequired, AuthFailedOnPrompt: true } || testProvider.IsCallReady
            || !testProvider.AcpPromptAuthFailed)
            throw new Exception($"Prompt 401 did not enter AuthRequired/AuthFailedOnPrompt: ex='{promptAuthEx?.Message}' state='{testProvider.AcpStatus?.State}'.");

        var preservedProbe = await pool.ProbeAsync(testProvider);
        if (preservedProbe.Reachable || testProvider.AcpStatus is not { State: AcpProbeStates.AuthRequired, AuthFailedOnPrompt: true } || testProvider.IsCallReady)
            throw new Exception($"Pooled session/new probe overwrote prompt 401 state: reachable={preservedProbe.Reachable} state='{testProvider.AcpStatus?.State}'.");

        await pool.EvictProviderAsync(testProvider.Id);
        var (reauthOk, reauthErr) = await AcpProcessHost.AuthenticateAsync(testProvider);
        if (!reauthOk || testProvider.AcpStatus is not { State: AcpProbeStates.Ready, AuthFailedOnPrompt: false } || !testProvider.IsCallReady
            || testProvider.AcpPromptAuthFailed)
            throw new Exception($"AuthenticateAsync did not clear AuthFailedOnPrompt: ok={reauthOk} err='{reauthErr}'.");

        var recoveredProbe = await pool.ProbeAsync(testProvider);
        if (!recoveredProbe.Reachable || testProvider.AcpStatus is not { State: AcpProbeStates.Ready })
            throw new Exception($"Pooled ProbeAsync failed after AuthenticateAsync: '{recoveredProbe.Problem}'.");
        Console.WriteLine("PASS: ACP prompt-time 401 handling, probe cache invalidation, and re-authenticate recovery.");

        // 7. Custom ACP provider helpers, ProviderStore round-trip persistence, and capability source routing.
        var parsedArgs = AiProviderAcp.ParseArguments("--acp --profile \"my profile\" --flag='a b'");
        if (parsedArgs.Count != 4
            || parsedArgs[0] != "--acp"
            || parsedArgs[1] != "--profile"
            || parsedArgs[2] != "my profile"
            || parsedArgs[3] != "--flag=a b")
            throw new Exception($"ParseArguments returned unexpected tokens: [{string.Join(", ", parsedArgs)}]");
        var formattedArgs = AiProviderAcp.FormatArguments(parsedArgs);
        if (!AiProviderAcp.ParseArguments(formattedArgs).SequenceEqual(parsedArgs, StringComparer.Ordinal))
            throw new Exception($"FormatArguments round-trip failed: '{formattedArgs}'.");

        if (!AiProviderAcp.TryParseEnv("{\"CUSTOM_ENV\":\"value\",\"REGION\":\"cn\"}", out var parsedEnv)
            || parsedEnv.Count != 2
            || parsedEnv["CUSTOM_ENV"] != "value"
            || parsedEnv["REGION"] != "cn")
            throw new Exception("TryParseEnv failed to parse valid JSON object.");
        if (AiProviderAcp.TryParseEnv("[1, 2, 3]", out _) || AiProviderAcp.TryParseEnv("{\"NUM\":42}", out _))
            throw new Exception("TryParseEnv should reject non-object JSON and non-string values.");

        var customStoreDir = Path.Combine(acpRoot, "custom-acp-store");
        Directory.CreateDirectory(customStoreDir);
        var customStore = new ProviderStore(customStoreDir);
        var customAcp = new ModelProvider
        {
            Id = "custom-acp-test",
            Name = "My Local Agent",
            IsCustom = true,
            Protocol = ModelProtocols.Acp,
            AuthMethods = [ProviderAuthMethods.None],
            Acp = new AiProviderAcp
            {
                Command = "my-agent",
                Args = ["--acp", "--stdio"],
                LoginArgs = ["auth", "login"],
                AuthMethodId = "oauth",
                Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["AGENT_REGION"] = "cn" },
            },
        };
        customStore.Save([customAcp]);
        var reloadedList = customStore.Load();
        var reloaded = reloadedList.FirstOrDefault(p => p.Id == "custom-acp-test")
            ?? throw new Exception("Custom ACP provider was not persisted by ProviderStore.");
        if (!reloaded.IsCustom || !reloaded.IsAcp || reloaded.CanAuthenticate || reloaded.RequiresCredential)
            throw new Exception("Reloaded custom ACP provider flags mismatch.");
        if (reloaded.Acp is null
            || reloaded.Acp.Command != "my-agent"
            || !reloaded.Acp.Args.SequenceEqual(["--acp", "--stdio"], StringComparer.Ordinal)
            || !reloaded.Acp.LoginArgs.SequenceEqual(["auth", "login"], StringComparer.Ordinal)
            || reloaded.Acp.AuthMethodId != "oauth"
            || !reloaded.Acp.Env.TryGetValue("AGENT_REGION", out var envRegion) || envRegion != "cn")
            throw new Exception("Reloaded custom ACP configuration did not round-trip.");
        if (ModelCapabilitySources.For(reloaded) is not AcpModelsSource)
            throw new Exception($"ModelCapabilitySources.For(custom ACP) returned {ModelCapabilitySources.For(reloaded)?.GetType().Name ?? "null"} instead of AcpModelsSource.");
        Console.WriteLine("PASS: Custom ACP helpers, ProviderStore persistence, and AcpModelsSource routing.");

        // 8. Structured ACP diff block parsing + TurnReview / ChatChanges integration for non-fs_write turns.
        using (var diffDoc = JsonDocument.Parse("""
        {
          "sessionId": "s-diff",
          "update": {
            "sessionUpdate": "tool_call_update",
            "toolCallId": "call-diff-1",
            "title": "Edit src/hello.txt",
            "kind": "edit",
            "status": "completed",
            "content": [
              { "type": "diff", "path": "src/hello.txt", "oldText": "line1\nline2\n", "newText": "line1\nline2-updated\nline3\n" },
              { "type": "diff", "path": "src/new.txt", "oldText": null, "newText": "created\n" }
            ]
          }
        }
        """))
        {
            var evt = AcpParsers.ParseSessionUpdate(diffDoc.RootElement)
                ?? throw new Exception("ParseSessionUpdate returned null for diff tool_call_update.");
            var tc = evt.ToolCall ?? throw new Exception("Parsed ToolCall was null.");
            if (tc.Diffs is not { Count: 2 })
                throw new Exception($"Expected 2 parsed ACP diffs, got {tc.Diffs?.Count ?? 0}.");
            if (tc.Diffs[0].Path != "src/hello.txt" || tc.Diffs[0].OldText != "line1\nline2\n"
                || tc.Diffs[0].NewText != "line1\nline2-updated\nline3\n")
                throw new Exception("First parsed ACP diff mismatch.");
            if (tc.Diffs[1].Path != "src/new.txt" || tc.Diffs[1].OldText is not null || tc.Diffs[1].NewText != "created\n")
                throw new Exception("Second (created-file) parsed ACP diff mismatch.");
            if (tc.OutputText != "Updated src/hello.txt\nUpdated src/new.txt")
                throw new Exception($"Unexpected OutputText for diff update: {tc.OutputText}");
        }

        var diffDataRoot = Path.Combine(acpRoot, "diff-data");
        var diffWorkspace = Path.Combine(acpRoot, "diff-workspace");
        Directory.CreateDirectory(diffDataRoot);
        Directory.CreateDirectory(diffWorkspace);
        var editedPath = Path.Combine(diffWorkspace, "hello.txt");
        File.WriteAllText(editedPath, "line1\nline2-updated\nline3\n");
        var convId = "conv-acp-diff";
        var rev = ChatChangeStore.Prepare(diffDataRoot, convId, editedPath, diffWorkspace,
            "line1\nline2\n", "line1\nline2-updated\nline3\n", out var revLease);
        using (revLease)
            ChatChangeStore.CompleteRevision(diffDataRoot, rev);
        var diffConv = new Conversation { Id = convId, WorkspaceRoot = diffWorkspace };
        diffConv.Append(ChatTurn.User("edit hello.txt"));
        diffConv.Append(ChatTurn.FunctionCall("call-diff-1", "edit", """{"title":"Edit hello.txt"}""") with
        {
            ChangeId = rev.Id,
            ChangeRefs = [new ChatChangeReference("hello.txt", rev.Id, rev.Lines)],
            ChangeLines = rev.Lines,
        });
        diffConv.AppendFunctionResult(ChatTurn.FunctionResult("call-diff-1", "Updated hello.txt", false));
        diffConv.Append(ChatTurn.Assistant("Done editing hello.txt."));

        var review = TurnReview.Of(diffConv, diffConv.Messages.Count - 1, diffDataRoot);
        if (review.Files.Count != 1 || review.Files[0].RelativePath != "hello.txt"
            || review.Added != 2 || review.Removed != 1)
            throw new Exception($"Unexpected TurnReview for ACP diff turn: files={review.Files.Count} +{review.Added} -{review.Removed}");
        var changes = ChatChanges.Of(diffConv);
        if (changes.Count != 1 || changes[0].RelativePath != "hello.txt")
            throw new Exception($"ChatChanges.Of did not surface non-fs_write ChangeRefs turn (count={changes.Count}).");
        var callChanges = ChatChanges.ForCalls(diffConv, new HashSet<string>(StringComparer.Ordinal) { "call-diff-1" }, diffDataRoot);
        if (callChanges.Count != 1 || callChanges[0].RelativePath != "hello.txt")
            throw new Exception($"ChatChanges.ForCalls did not surface non-fs_write ChangeRefs turn (count={callChanges.Count}).");

        // Multi-frame diff accumulation preserves earlier frames and deduplicates re-sent blocks.
        var frame1 = new[] { new AcpToolDiff("a.txt", "1", "2") };
        var frame2 = new[] { new AcpToolDiff("a.txt", "1", "2"), new AcpToolDiff("b.txt", null, "new") };
        var mergedDiffs = AcpTurnRunner.MergeDiffs(frame1, frame2);
        if (mergedDiffs is not { Count: 2 } || mergedDiffs[0].Path != "a.txt" || mergedDiffs[1].Path != "b.txt")
            throw new Exception($"AcpTurnRunner.MergeDiffs returned unexpected count={mergedDiffs?.Count ?? 0}.");
        Console.WriteLine("PASS: ACP diff block parsing, multi-frame merge, and TurnReview / ChatChanges integration.");
    }

    private static async Task CheckWorkspaceMcpAsync(JsonElement server, bool readOnlyNoPlan, CancellationToken ct)
    {
        if (AcpParsers.TryString(server, "name") != "hub-workspace")
            throw new Exception("Unexpected MCP server name.");
        var start = new ProcessStartInfo(AcpParsers.TryString(server, "command")!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in server.GetProperty("args").EnumerateArray()) start.ArgumentList.Add(arg.GetString()!);
        using var relay = Process.Start(start) ?? throw new Exception("Could not start MCP stdio relay.");
        var stderr = relay.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var mcp = new AcpJsonRpcConnection(relay.StandardOutput, relay.StandardInput);
        try
        {
            await mcp.SendRequestAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { } }, deadline.Token);
            var catalog = await mcp.SendRequestAsync("tools/list", new { }, deadline.Token);
            var names = catalog.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            // Hub's own read-only knowledge, not just the workspace walkers: another session's transcript, the
            // project/engine/toolchain records and the one access request are all things the native pipeline can
            // look up, and an external agent must not be the only one that cannot.
            foreach (var expected in new[]
                     {
                         ToolNames.WorkspaceMap, ToolNames.GitRead, ToolNames.ProjectList, ToolNames.EngineList, ToolNames.ToolchainStatus,
                         ToolNames.ListSessions, ToolNames.ReadSession, ToolNames.BrowserRead, ToolNames.BrowserScreenshot,
                         ToolNames.FsRequestAccess, ToolNames.MemoryWrite, ToolNames.SendToSession,
                         ToolNames.BrowserOpen, ToolNames.BrowserAct, ToolNames.UpdatePlanTask,
                     })
                if (!names.Contains(expected))
                    throw new Exception($"The MCP catalog is missing '{expected}'.");
            if (names.Contains(ToolNames.FsWrite) || names.Contains(ToolNames.RunCommand))
                throw new Exception("The MCP catalog must not offer Hub's file or shell tools; the CLI has its own.");

            Task<JsonElement> Call(string name, object arguments) => mcp.SendRequestAsync("tools/call", new { name, arguments }, deadline.Token);
            static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;
            static bool Failed(JsonElement result) => result.GetProperty("isError").GetBoolean();
            var found = await Call(ToolNames.FsFind, new { glob = "Inspector.cs" });
            if (Failed(found) || !Text(found).Contains("layout/Inspector.cs", StringComparison.Ordinal))
                throw new Exception("MCP filename search did not find the real path: " + Text(found));
            if (readOnlyNoPlan)
                return;
            var map = await Call(ToolNames.WorkspaceMap, new { });
            if (Failed(map) || Text(map).Contains("PrivateFixtureMarker", StringComparison.Ordinal)
                || Text(map).Contains("protected-engine", StringComparison.Ordinal))
                throw new Exception("MCP workspace map included a protected manifest.");
            var grep = await Call(ToolNames.FsGrep, new { pattern = "InspectorWidth" });
            if (Failed(grep) || !Text(grep).Contains("InspectorWidth = 560", StringComparison.Ordinal))
                throw new Exception("MCP text search did not return file contents: " + Text(grep));
            var outside = await Call(ToolNames.FsRead, new { path = Path.Combine(Path.GetDirectoryName(Environment.CurrentDirectory)!, "external-assets", "a.png") });
            var write = await Call(ToolNames.FsWrite, new { path = "hello.txt", content = "not allowed" });
            if (!Failed(outside) || !Failed(write)) throw new Exception("MCP escaped the workspace or allowed a write.");
            // The access request is wired but never guesses: a relative path can only be refused.
            var relative = await Call(ToolNames.FsRequestAccess, new { path = "relative-dir" });
            if (!Failed(relative)) throw new Exception("fs_request_access accepted a relative path.");
        }
        catch (Exception ex)
        {
            if (!relay.HasExited) relay.Kill(entireProcessTree: true);
            await relay.WaitForExitAsync();
            throw new Exception($"MCP relay check failed: {ex.Message}; stderr: {await stderr}", ex);
        }
        finally
        {
            relay.StandardInput.Close();
            if (!relay.HasExited) relay.Kill(entireProcessTree: true);
            await relay.WaitForExitAsync();
        }
    }

    /// <summary>
    /// Minimal offline ACP JSON-RPC 2.0 server run in a child process during <c>--check-acp</c>.
    /// </summary>
    internal static async Task MockWorkerAsync(bool rejectMcp = false)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        await using var conn = new AcpJsonRpcConnection(Console.In, Console.Out);
        var cancelRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? observedEffort = null;
        var nextSession = 0;
        var sessionModes = new Dictionary<string, string>(StringComparer.Ordinal);
        var mcpServers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        void RememberMcp(string sid, JsonElement parameters)
        {
            if (AcpParsers.TryArray(parameters, "mcpServers", out var servers) && servers.GetArrayLength() > 0)
                mcpServers[sid] = servers[0].Clone();
        }

        conn.OnNotification = (method, _) =>
        {
            if (method == AcpProtocol.MethodSessionCancel)
                cancelRequested.TrySetResult(true);
            return Task.CompletedTask;
        };

        conn.OnRequest = async (method, @params, ct) =>
        {
            switch (method)
            {
                case AcpProtocol.MethodInitialize:
                    return new
                    {
                        protocolVersion = 1,
                        agentInfo = new { name = "mock-acp-worker", version = "1.0.0" },
                        agentCapabilities = new
                        {
                            loadSession = true,
                            promptCapabilities = new { image = false },
                            auth = new { logout = new { } },
                        },
                        authMethods = new[] { new { id = "oauth-personal", name = "Sign in with Google" } },
                    };

                case AcpProtocol.MethodAuthenticate:
                    if (AcpParsers.TryString(@params, "methodId") != "oauth-personal")
                        throw new AcpRpcException(-32602, "Unexpected auth methodId.");
                    return new { };

                case AcpProtocol.MethodLogout:
                    return new { };

                case AcpProtocol.MethodSessionNew:
                {
                    if (rejectMcp && AcpParsers.TryArray(@params, "mcpServers", out var offered) && offered.GetArrayLength() > 0)
                        throw new AcpRpcException(-32000, "MCP server startup failed.");
                    var newSid = $"mock-sess-{++nextSession}";
                    sessionModes[newSid] = "normal";
                    RememberMcp(newSid, @params);
                    return new
                    {
                        sessionId = newSid,
                        configOptions = new object[]
                        {
                            new
                            {
                                id = "workflow", category = "mode", type = "select", currentValue = "normal",
                                options = new[] { new { value = "normal", name = "Normal" }, new { value = "review", name = "Plan" } },
                            },
                            new
                            {
                                configId = "model",
                                category = "model",
                                type = "select",
                                currentValue = "gemini-4-neon",
                                options = new[]
                                {
                                    new { value = "gemini-4-neon" },
                                    new { value = "gemini-4-hydrogen" },
                                    new { value = "gemini-4-carbon" },
                                },
                            },
                            new
                            {
                                id = "effort",
                                category = "thought_level",
                                type = "select",
                                currentValue = "high",
                                options = new[]
                                {
                                    new { value = "low" },
                                    new { value = "medium" },
                                    new { value = "high" },
                                    new { value = "xhigh" },
                                },
                            },
                        },
                    };
                }

                case AcpProtocol.MethodSessionSetConfigOption:
                {
                    var sid = AcpParsers.TryString(@params, "sessionId") ?? "mock-sess-1";
                    if (AcpParsers.TryString(@params, "configId") == "workflow")
                        sessionModes[sid] = AcpParsers.TryString(@params, "value") ?? "normal";
                    if (AcpParsers.TryString(@params, "configId") == "effort")
                        observedEffort = AcpParsers.TryString(@params, "value");
                    return new { };
                }

                case AcpProtocol.MethodSessionLoad:
                    RememberMcp(AcpParsers.TryString(@params, "sessionId") ?? "", @params);
                    return new { };

                case AcpProtocol.MethodSessionPrompt:
                {
                    var sid = AcpParsers.TryString(@params, "sessionId") ?? "mock-sess-1";
                    var promptText = "";
                    if (AcpParsers.TryArray(@params, "prompt", out var blocks))
                    {
                        foreach (var block in blocks.EnumerateArray())
                            promptText += AcpParsers.TryString(block, "text") ?? "";
                    }

                    if (promptText.Contains("force-prompt-auth-error", StringComparison.Ordinal))
                        throw new AcpRpcException(-32000, "Authentication required", "{\"statusCode\":401,\"category\":\"auth\"}");

                    if (promptText.Contains("hang-until-cancel", StringComparison.Ordinal))
                    {
                        await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                        {
                            sessionId = sid,
                            update = new
                            {
                                sessionUpdate = "agent_message_chunk",
                                content = new { type = "text", text = "started..." },
                            },
                        }, ct).ConfigureAwait(false);

                        await cancelRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                        return new { stopReason = "cancelled" };
                    }

                    if (promptText.Contains("fallback question", StringComparison.Ordinal))
                    {
                        if (mcpServers.ContainsKey(sid) || !promptText.Contains("layout/Inspector.cs", StringComparison.Ordinal))
                            throw new AcpRpcException(-32000, "Fallback session did not receive the bounded file overview.");
                        await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                        {
                            sessionId = sid,
                            update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Fallback overview available." } },
                        }, ct);
                        return new { stopReason = "end_turn" };
                    }
                    if (promptText.Contains("plan update only", StringComparison.Ordinal))
                    {
                        if (promptText.Contains(HostContext, StringComparison.Ordinal))
                            throw new AcpRpcException(-32000, "Unchanged host context was repeated on a warm ACP turn.");
                        await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                        {
                            sessionId = sid,
                            update = new
                            {
                                sessionUpdate = "plan",
                                entries = new object[]
                                {
                                    new { content = "Inspect layout/Inspector.cs", priority = "high", status = "completed" },
                                    new { content = "Widen the inspector", priority = "medium", status = "pending" },
                                },
                            },
                        }, ct).ConfigureAwait(false);
                        return new { stopReason = "end_turn" };
                    }
                    var isPlan = promptText.Contains("propose the edit", StringComparison.Ordinal);
                    var isAsk = promptText.Contains("ask question", StringComparison.Ordinal);
                    var nativeMode = sessionModes.GetValueOrDefault(sid, "normal");
                    if (nativeMode != (isPlan || isAsk ? "review" : "normal")
                        || isPlan && !promptText.Contains("## Implementation tasks", StringComparison.Ordinal)
                        || isAsk && promptText.Contains("## Implementation tasks", StringComparison.Ordinal))
                        throw new AcpRpcException(-32000, "Hub did not forward the expected turn mode before the prompt.");
                    if (observedEffort != ChatReasoningEfforts.XHigh && !isPlan && !isAsk)
                        throw new AcpRpcException(-32000, $"Expected xhigh effort to be forwarded, got '{observedEffort}'.");

                    if (isPlan || isAsk)
                    {
                        if (!mcpServers.TryGetValue(sid, out var server))
                            throw new AcpRpcException(-32000, "No Hub workspace MCP descriptor was supplied.");
                        if (isPlan && promptText.Contains("[Approved plan tasks in Axmol Hub]", StringComparison.Ordinal))
                            throw new AcpRpcException(-32000, "Plan turn must not include approved plan task update instructions.");
                        if ((isAsk || isPlan) && promptText.Contains("[GOAL_COMPLETE]", StringComparison.Ordinal))
                            throw new AcpRpcException(-32000, "ReadOnly and Plan turns must not include Goal/commit turn guidance.");
                        if (!promptText.Contains("layout/Inspector.cs", StringComparison.Ordinal)
                            || !promptText.Contains(isPlan ? ProjectContext : HostContext, StringComparison.Ordinal))
                            throw new AcpRpcException(-32000, "Plan or ReadOnly did not receive the expected host and workspace context.");
                        if (isPlan)
                        {
                            // Hub's own workspace tools are read-only by construction, whatever coarse kind the
                            // CLI labels them with; a tool from another server is not, and Plan still refuses it.
                            foreach (var (title, kind, expected) in new[]
                                     {
                                         ("hub-workspace fs_find", "search", "allow"),
                                         ("hub-workspace fs_find", "other", "allow"),
                                         ("mcp_hub-workspace_memory_read", "other", "allow"),
                                         ("mcp_hub-workspace_fs_request_access", "other", "allow"),
                                         ("mcp_hub-workspace_memory_write", "other", "deny"),
                                         ("mcp_hub-workspace_browser_open", "other", "deny"),
                                         ("mcp_hub-workspace_update_plan_task", "other", "deny"),
                                         ("some-other-server fs_read", "other", "deny"),
                                     })
                            {
                                var permission = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                                {
                                    sessionId = sid,
                                    toolCall = new { toolCallId = "mcp-perm-" + kind + "-" + title, title, kind },
                                    options = new[] { new { optionId = "allow", kind = "allow_once" }, new { optionId = "deny", kind = "reject_once" } },
                                }, ct);
                                if (AcpParsers.TryString(permission.GetProperty("outcome"), "optionId") != expected)
                                    throw new AcpRpcException(-32000,
                                        $"Plan permission graded '{title}' ({kind}) as {(expected == "allow" ? "deny" : "allow")}.");
                            }
                            foreach (var (serverName, toolName, expected) in new[]
                                     {
                                         ("hub-workspace", "git_read", "allow"),
                                         ("hub-workspace", "fs_list", "allow"),
                                         ("hub-workspace", "fs_request_access", "allow"),
                                         ("hub-workspace", "memory_write", "deny"),
                                         ("other-server", "git_read", "deny"),
                                     })
                            {
                                var permission = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                                {
                                    sessionId = sid,
                                    toolCall = new
                                    {
                                        toolCallId = "mcp-wrapped-" + serverName + "-" + toolName,
                                        name = "call_mcp_tool",
                                        title = "MCP Tool " + toolName,
                                        kind = "execute",
                                        rawInput = new { ServerName = serverName, ToolName = toolName, Arguments = new { } },
                                    },
                                    options = new[] { new { optionId = "allow", kind = "allow_once" }, new { optionId = "deny", kind = "reject_once" } },
                                }, ct);
                                if (AcpParsers.TryString(permission.GetProperty("outcome"), "optionId") != expected)
                                    throw new AcpRpcException(-32000,
                                        $"Plan permission graded wrapped '{serverName}/{toolName}' as {(expected == "allow" ? "deny" : "allow")}.");
                            }
                        }
                        await CheckWorkspaceMcpAsync(server, isAsk, ct).ConfigureAwait(false);
                    }

                    if (isAsk)
                    {
                        var readPerm = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                        {
                            sessionId = sid,
                            toolCall = new { toolCallId = "call-ro-read", title = "Read hello.txt", kind = "read" },
                            options = new[] { new { optionId = "opt-allow", name = "Allow once", kind = "allow_once" } },
                        }, ct).ConfigureAwait(false);
                        if (AcpParsers.TryString(readPerm.GetProperty("outcome"), "optionId") != "opt-allow")
                            throw new AcpRpcException(-32000, "ReadOnly mode refused a read tool.");
                        var writePerm = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                        {
                            sessionId = sid,
                            toolCall = new { toolCallId = "call-ro-write", title = "Write hello.txt", kind = "edit" },
                            options = new[] { new { optionId = "opt-reject-always", name = "Reject always", kind = "reject_always" } },
                        }, ct).ConfigureAwait(false);
                        if (AcpParsers.TryString(writePerm.GetProperty("outcome"), "outcome") != "cancelled")
                            throw new AcpRpcException(-32000, "ReadOnly mode must cancel write permissions rather than pick reject_always.");
                        var webPerm = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                        {
                            sessionId = sid,
                            toolCall = new { toolCallId = "call-ro-fetch", title = "Fetch example.com", kind = "fetch" },
                            options = new[] { new { optionId = "opt-allow", name = "Allow once", kind = "allow_once" } },
                        }, ct).ConfigureAwait(false);
                        if (AcpParsers.TryString(webPerm.GetProperty("outcome"), "optionId") != "opt-allow")
                            throw new AcpRpcException(-32000, "ReadOnly mode refused a read-only web fetch.");
                        await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                        {
                            sessionId = sid,
                            update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Answered from conversation." } },
                        }, ct);
                        return new { stopReason = "end_turn" };
                    }

                    // Ask client for permission before executing.
                    var permRes = await conn.SendRequestAsync(AcpProtocol.MethodSessionRequestPermission, new
                    {
                        sessionId = sid,
                        toolCall = new { toolCallId = "call-1", title = "Write hello.txt", kind = "execute" },
                        options = new[]
                        {
                            new { optionId = "opt-allow", name = "Allow once", kind = "allow_once" },
                            new { optionId = "opt-deny", name = "Deny", kind = "reject_once" },
                        },
                    }, ct).ConfigureAwait(false);

                    if (!isPlan && !isAsk && (!promptText.Contains(ProjectContext, StringComparison.Ordinal)
                                              || !promptText.Contains("[Approved plan tasks in Axmol Hub]", StringComparison.Ordinal)
                                              || !promptText.Contains("1. [pending] Update hello.txt", StringComparison.Ordinal)
                                              || !promptText.Contains("[GOAL_COMPLETE]", StringComparison.Ordinal)
                                              || !promptText.Contains("Commit summary:", StringComparison.Ordinal)))
                    {
                        // The prior Ask created a new session in the fixture; loading the earlier Plan session
                        // must restore its project context, approved plan tasks, and turn guidance on the next Agent turn.
                        throw new AcpRpcException(-32000, "Project context, approved plan tasks, or turn guidance were not provided on Agent turn.");
                    }
                    if (isPlan)
                    {
                        if (AcpParsers.TryString(permRes.GetProperty("outcome"), "optionId") != "opt-deny")
                            throw new AcpRpcException(-32000, "Plan mode granted command execution.");
                        try
                        {
                            await conn.SendRequestAsync(AcpProtocol.MethodFsWriteTextFile,
                                new { sessionId = sid, path = "hello.txt", content = "premature edit" }, ct);
                            throw new InvalidOperationException("Plan mode accepted a direct write.");
                        }
                        catch (AcpRpcException ex) when (ex.Code == -32000) { }
                        await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                        {
                            sessionId = sid,
                            update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "## Implementation tasks\n- [ ] Update hello.txt" } },
                        }, ct);
                        return new { stopReason = "end_turn" };
                    }

                    if (!AcpParsers.TryObject(permRes, "outcome", out var outcome)
                        || AcpParsers.TryString(outcome, "optionId") != "opt-allow")
                    {
                        throw new AcpRpcException(-32000, "Permission was not granted.");
                    }

                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "agent_thought_chunk",
                            content = new { type = "text", text = "Planning edit..." },
                        },
                    }, ct).ConfigureAwait(false);

                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call",
                            toolCallId = "call-1",
                            title = "Write hello.txt",
                            kind = "edit",
                            status = "in_progress",
                        },
                    }, ct).ConfigureAwait(false);

                    // Read an existing file with a stale session ID: the current prompt must not service it.
                    try
                    {
                        await conn.SendRequestAsync(AcpProtocol.MethodFsReadTextFile,
                            new { sessionId = "stale-session", path = "layout/Inspector.cs" }, ct);
                        throw new InvalidOperationException("ACP accepted a read from a different session.");
                    }
                    catch (AcpRpcException ex) when (ex.Code == -32602) { }

                    // Write a file with CRLF via client fs/write_text_file and read it back via fs/read_text_file.
                    await conn.SendRequestAsync(AcpProtocol.MethodFsWriteTextFile, new
                    {
                        path = "hello.txt",
                        content = "line1\r\nline2\r\n",
                    }, ct).ConfigureAwait(false);

                    var readBack = await conn.SendRequestAsync(AcpProtocol.MethodFsReadTextFile, new
                    {
                        path = "hello.txt",
                    }, ct).ConfigureAwait(false);
                    var readContent = AcpParsers.TryString(readBack, "content");
                    if (readContent != "line1\nline2\n")
                        throw new AcpRpcException(-32000, $"Unexpected read back content: {readContent}");

                    // Confirm sandbox escape is refused.
                    var escapeRefused = false;
                    try
                    {
                        await conn.SendRequestAsync(AcpProtocol.MethodFsWriteTextFile, new
                        {
                            path = "../escape.txt",
                            content = "nope",
                        }, ct).ConfigureAwait(false);
                    }
                    catch (AcpRpcException)
                    {
                        escapeRefused = true;
                    }

                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call_update",
                            toolCallId = "call-1",
                            status = "completed",
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new { sessionUpdate = "tool_call_update", toolCallId = "call-1", rawOutput = "ok" },
                    }, ct).ConfigureAwait(false);

                    // A result reported only as rawOutput, and one that ends completed carrying no content at all.
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call",
                            toolCallId = "call-raw",
                            title = "Read Inspector.cs",
                            name = "mcp_hub-workspace_fs_read",
                            kind = "other",
                            status = "in_progress",
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call_update",
                            toolCallId = "call-raw",
                            status = "completed",
                            rawOutput = new { result = "raw-result" },
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call",
                            toolCallId = "call-empty",
                            title = "Search with no matches",
                            kind = "search",
                            status = "in_progress",
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call_update",
                            toolCallId = "call-empty",
                            status = "completed",
                            content = Array.Empty<object>(),
                        },
                    }, ct).ConfigureAwait(false);

                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call",
                            toolCallId = "call-backfill",
                            title = "Running...",
                            kind = "read",
                            status = "in_progress",
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call_update",
                            toolCallId = "call-backfill",
                            title = "Inspect Inspector.cs",
                            rawInput = new { path = "layout/Inspector.cs" },
                            locations = new[] { new { path = "layout/Inspector.cs" } },
                            status = "completed",
                            rawOutput = "inspected",
                        },
                    }, ct).ConfigureAwait(false);
                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "tool_call_update",
                            toolCallId = "call-backfill",
                            rawInput = new { },
                        },
                    }, ct).ConfigureAwait(false);

                    await conn.SendNotificationAsync(AcpProtocol.MethodSessionUpdate, new
                    {
                        sessionId = sid,
                        update = new
                        {
                            sessionUpdate = "agent_message_chunk",
                            content = new
                            {
                                type = "text",
                                text = escapeRefused
                                    ? "Done updating hello.txt (escape refused as expected)."
                                    : "BUG: escape was not refused!",
                            },
                        },
                    }, ct).ConfigureAwait(false);

                    return new { stopReason = "end_turn" };
                }

                default:
                    throw new AcpRpcException(-32601, $"Unknown method '{method}'.");
            }
        };

        // Keep worker alive until parent closes stdin.
        while (!conn.IsClosed)
            await Task.Delay(50).ConfigureAwait(false);
    }
}
