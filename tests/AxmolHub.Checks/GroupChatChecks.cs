using AxmolHub.Core;

internal static class GroupChatChecks
{
    internal static Task RunAsync()
    {
        CheckMentionParsingAndRouting();
        CheckParallelWaveEligibility();
        CheckRelayBudgetAndLoopGuard();
        CheckHistoryProjectionAcrossProviders();
        CheckStoreRoundTripAndIndexRebuild();
        Console.WriteLine("Group chat checks passed.");
        return Task.CompletedTask;
    }

    private static void CheckMentionParsingAndRouting()
    {
        var members = new List<ChatMember>
        {
            new() { Id = "m1", DisplayName = "Claude", ProviderId = "p1", ModelName = "claude-opus" },
            new() { Id = "m2", DisplayName = "Claude Pro", ProviderId = "p2", ModelName = "claude-pro" },
            new() { Id = "m3", DisplayName = "GPT", ProviderId = "p3", ModelName = "gpt-5" },
        };

        var inCode = "Check:\n```\n@GPT\n```\nand `@Claude` then ask @Claude Pro";
        var parsed = GroupChatRules.ParseMentions(inCode, members);
        Assert(!parsed.MentionsAll && parsed.MemberIds.Count == 1 && parsed.MemberIds[0] == "m2",
            "Mentions inside code fences/inline code must be ignored and longest name must match first.");

        var fallback = GroupChatRules.ResolveUserTargets("no mentions here", members, defaultMemberId: "m3");
        Assert(fallback.Count == 1 && fallback[0].Id == "m3",
            "Messages without @mentions must target DefaultMemberId.");

        var everyone = GroupChatRules.ResolveUserTargets("hi @所有人 check this", members, defaultMemberId: "m1");
        Assert(everyone.Count == 3 && everyone[0].Id == "m1" && everyone[2].Id == "m3",
            "@所有人 must target all members in roster order.");

        var unique = GroupChatRules.UniqueName("GPT", members);
        Assert(unique == "GPT 2", "UniqueName must deduplicate case-insensitively.");
    }

    private static void CheckParallelWaveEligibility()
    {
        var ask1 = new ChatMember { Id = "a1", DisplayName = "Claude", ProviderId = "p1", ModelName = "claude", Mode = ChatModes.Ask };
        var ask2 = new ChatMember { Id = "a2", DisplayName = "GPT", ProviderId = "p2", ModelName = "gpt", Mode = ChatModes.Ask };
        var askAcp = new ChatMember { Id = "a3", DisplayName = "AcpAsk", ProviderId = "acp", ModelName = "acp-model", Mode = ChatModes.Ask };
        var plan1 = new ChatMember { Id = "p1", DisplayName = "Planner", ProviderId = "p1", ModelName = "claude", Mode = ChatModes.Plan };
        var plan2 = new ChatMember { Id = "p2", DisplayName = "Reviewer", ProviderId = "p2", ModelName = "gpt", Mode = ChatModes.Plan };
        var agent = new ChatMember { Id = "g1", DisplayName = "Builder", ProviderId = "p1", ModelName = "claude", Mode = ChatModes.Agent };
        var unsetMode = new ChatMember { Id = "u1", DisplayName = "Default", ProviderId = "p1", ModelName = "claude", Mode = "" };
        var unnormalizedAsk = new ChatMember { Id = "u2", DisplayName = "Spaced", ProviderId = "p1", ModelName = "claude", Mode = " Ask " };
        var upperPlan = new ChatMember { Id = "u3", DisplayName = "Upper", ProviderId = "p1", ModelName = "claude", Mode = "PLAN" };

        bool IsAcp(ChatMember m) => m.ProviderId == "acp";

        Assert(GroupChatRules.CanRunParallelWave([ask1, ask2], IsAcp, requireNetworkApproval: false),
            "Two or more non-ACP Ask members must run in parallel when network approval is off.");
        Assert(GroupChatRules.CanRunParallelWave([plan1, plan2], IsAcp, requireNetworkApproval: false),
            "Two or more non-ACP Plan members must run in parallel when network approval is off.");
        Assert(GroupChatRules.CanRunParallelWave([ask1, plan1], IsAcp, requireNetworkApproval: false),
            "Mixed Ask and Plan read-only non-ACP members must run in parallel when network approval is off.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1], IsAcp, requireNetworkApproval: false),
            "A single Ask member must not use parallel wave mode.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1, agent], IsAcp, requireNetworkApproval: false),
            "Waves containing Agent members must stay serial.");
        Assert(!GroupChatRules.CanRunParallelWave([plan1, agent], IsAcp, requireNetworkApproval: false),
            "Waves mixing Plan and Agent members must stay serial.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1, unsetMode], IsAcp, requireNetworkApproval: false),
            "Members with an empty mode default to Agent and must stay serial.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1, unnormalizedAsk], IsAcp, requireNetworkApproval: false)
               && !GroupChatRules.CanRunParallelWave([ask1, upperPlan], IsAcp, requireNetworkApproval: false),
            "Unnormalized modes must match ChatModes.Normalize (defaulting to Agent) and stay serial.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1, askAcp], IsAcp, requireNetworkApproval: false),
            "Waves containing ACP members must stay serial.");
        Assert(!GroupChatRules.CanRunParallelWave([ask1, ask2], IsAcp, requireNetworkApproval: true),
            "Waves under network approval mode must stay serial.");
    }

    private static void CheckRelayBudgetAndLoopGuard()
    {
        var m1 = new ChatMember { Id = "m1", DisplayName = "Builder" };
        var m2 = new ChatMember { Id = "m2", DisplayName = "Reviewer" };
        var m3 = new ChatMember { Id = "m3", DisplayName = "Planner" };
        var m4 = new ChatMember { Id = "m4", DisplayName = "Tester" };
        var members = new List<ChatMember> { m1, m2, m3, m4 };

        var wakes = new Dictionary<string, int>(StringComparer.Ordinal) { ["m1"] = 1 };
        var fanOut = GroupChatRules.ResolveRelayTargets(
            "@Builder @Reviewer @Planner @Tester @所有人", m1, members, wakes, currentHop: 0);
        Assert(fanOut.Count == 2 && fanOut[0].Id == "m2" && fanOut[1].Id == "m3",
            "Relay must skip self, ignore @所有人, and cap fan-out at 2.");

        var pending = new HashSet<string>(StringComparer.Ordinal) { "m2" };
        var alreadyPending = GroupChatRules.ResolveRelayTargets("@Reviewer", m3, members, wakes, currentHop: 1,
            pendingMemberIds: pending);
        Assert(alreadyPending.Count == 0 && wakes["m2"] == 1,
            "Pending members must not be enqueued again or lose their second reply budget.");

        var secondWake = GroupChatRules.ResolveRelayTargets("@Reviewer", m1, members, wakes, currentHop: 1);
        Assert(secondWake.Count == 1 && secondWake[0].Id == "m2" && wakes["m2"] == GroupChatRules.MaxAutoRepliesPerMember,
            "A previously woken member must be allowed a second automatic reply in the same relay chain.");

        var thirdWake = GroupChatRules.ResolveRelayTargets("@Reviewer", m3, members, wakes, currentHop: 2);
        Assert(thirdWake.Count == 0,
            "A member must not be woken more than MaxAutoRepliesPerMember times in one relay chain.");

        var overHop = GroupChatRules.ResolveRelayTargets("@Tester", m3, members, wakes,
            currentHop: GroupChatRules.DefaultMaxAutoHops);
        Assert(overHop.Count == 0, "Relay must stop once MaxAutoHops is reached.");
    }

    private static void CheckHistoryProjectionAcrossProviders()
    {
        var m1 = new ChatMember { Id = "m1", DisplayName = "Claude" };
        var m2 = new ChatMember { Id = "m2", DisplayName = "GPT" };

        var history = new List<ChatTurn>
        {
            ChatTurn.User("@Claude @GPT review Foo.cs"),
            ChatTurn.FunctionCall("call-1", "fs_read", "{\"path\":\"Foo.cs\"}", text: null,
                reasoning: "checking file", thoughtSignature: "sig-claude") with { SpeakerMemberId = "m1", SpeakerName = "Claude" },
            ChatTurn.FunctionResult("call-1", "int x = 1;") with { SpeakerMemberId = "m1", SpeakerName = "Claude" },
            ChatTurn.Assistant("Looks fine, @GPT please double-check.") with { SpeakerMemberId = "m1", SpeakerName = "Claude" },
            ChatTurn.FunctionCall("call-1", "fs_read", "{\"path\":\"Bar.cs\"}") with { SpeakerMemberId = "m2", SpeakerName = "GPT" },
            ChatTurn.FunctionResult("call-1", "int y = 2;") with { SpeakerMemberId = "m2", SpeakerName = "GPT" },
            ChatTurn.Assistant("Checked Bar.cs too.") with { SpeakerMemberId = "m2", SpeakerName = "GPT" },
            ChatTurn.Notice("system note"),
        };

        var forGpt = GroupChatRules.ProjectHistoryForMember(history, m2);
        Assert(forGpt.All(t => t.ThoughtSignature is null && t.SpeakerMemberId != "m1"),
            "Foreign member tool calls, results, and thought signatures must be stripped even on identical call IDs.");
        Assert(forGpt.Any(t => t.Role == ChatRoles.User && t.Text.Contains("[Claude]: Looks fine")),
            "Foreign assistant prose must be projected as attributed user context.");
        Assert(forGpt.Count(t => t.Role == ChatRoles.Assistant && t.ToolCallId == "call-1") == 1
               && forGpt.Count(t => t.Role == ChatRoles.Tool && t.ToolCallId == "call-1") == 1,
            "Speaking member's own tool call and result must be preserved intact without leaking foreign results.");
        Assert(forGpt.All(t => t.Role != ChatRoles.Notice),
            "Notice turns must be dropped during projection.");

        var forClaude = GroupChatRules.ProjectHistoryForMember(history, m1);
        Assert(forClaude.Count(t => t.Role == ChatRoles.Assistant && t.ToolCallId == "call-1") == 1
               && forClaude.Count(t => t.Role == ChatRoles.Tool && t.ToolCallId == "call-1" && t.SpeakerMemberId == "m1") == 1,
            "Colliding tool call IDs from a later member must not leak into an earlier member's projected history.");
    }

    private static void CheckStoreRoundTripAndIndexRebuild()
    {
        var dir = Path.Combine(Path.GetTempPath(), "axmolhub-group-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConversationStore(dir);
            var conv = Conversation.Create("p1");
            conv.Title = "Workspace Squad";
            conv.WorkspaceRoot = dir;
            conv.Members =
            [
                new ChatMember { Id = "m1", DisplayName = "Builder", ProviderId = "p1", ModelName = "model-a", Mode = ChatModes.Agent },
                new ChatMember { Id = "m2", DisplayName = "Reviewer", ProviderId = "p2", ModelName = "model-b", Mode = ChatModes.Ask, RolePrompt = "Review carefully" },
            ];
            conv.DefaultMemberId = "m1";
            conv.GroupAutoRelay = false;
            conv.Append(ChatTurn.User("hello"));
            conv.Append(ChatTurn.Assistant("hi") with { SpeakerMemberId = "m1", SpeakerName = "Builder" });
            store.Save(conv);

            // Simulate a legacy v1 index.json to verify schema validation rebuilds MemberCount.
            var indexPath = Path.Combine(dir, "ai", "sessions", "index.json");
            File.WriteAllText(indexPath, "{\"schema\":1,\"sessions\":[{\"id\":\"" + conv.Id + "\",\"title\":\"Old\",\"memberCount\":0}]}");

            var list = store.List();
            Assert(list.Count == 1 && list[0].MemberCount == 2 && list[0].Title == "Workspace Squad",
                "Stale v1 index must rebuild and populate MemberCount.");

            var loaded = store.Load(conv.Id);
            Assert(loaded is { IsGroup: true, GroupAutoRelay: false, DefaultMemberId: "m1" }
                   && loaded.Members?.Count == 2
                   && loaded.Messages.Last().SpeakerMemberId == "m1"
                   && loaded.Messages.Last().SpeakerName == "Builder",
                "Group conversation fields and speaker snapshots must survive round-trip.");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GroupChatChecks failed: " + message);
    }
}
