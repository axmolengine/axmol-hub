using AxmolHub.Core;

internal static class NavigationHistoryChecks
{
    internal static Task RunAsync()
    {
        CheckBasicRoundTripAndBranchTruncation();
        CheckEmptyAssistantCoalescing();
        CheckDynamicInvalidSkippingAndDeduplication();
        CheckCurrentInvalidPreservesForwardBranch();
        CheckArchivedAccessRule();
        CheckHiddenPageViewOverride();
        CheckTryApplyRollbackAndFallback();
        CheckCapacityBound();
        Console.WriteLine("Navigation history checks passed.");
        return Task.CompletedTask;
    }

    private static void CheckBasicRoundTripAndBranchTruncation()
    {
        var history = new NavigationHistory();
        static bool AlwaysValid(NavigationLocation _) => true;

        Assert(history.Record(NavigationLocation.ForPage("Projects")), "Initial page should record.");
        Assert(!history.Record(NavigationLocation.ForPage("Projects", "ignored-session")),
            "Workbench pages ignore conversation id and deduplicate.");
        Assert(!history.CanGoBack(AlwaysValid) && !history.CanGoForward(AlwaysValid),
            "Single entry cannot navigate back or forward.");

        Assert(history.Record(NavigationLocation.ForPage("Assistant", "s1")), "Assistant session 1 should record.");
        Assert(history.Record(NavigationLocation.ForPage("Assistant", "s2")), "Assistant session 2 should record.");
        Assert(history.Record(NavigationLocation.ForPage("Toolchains")), "Toolchains page should record.");

        Assert(history.CanGoBack(AlwaysValid) && !history.CanGoForward(AlwaysValid),
            "Tail entry can only go back.");

        Assert(history.TryGoBack(AlwaysValid, out var target) && target == NavigationLocation.ForPage("Assistant", "s2"),
            "First back should land on session 2.");
        Assert(history.TryGoBack(AlwaysValid, out target) && target == NavigationLocation.ForPage("Assistant", "s1"),
            "Second back should land on session 1.");
        Assert(history.CanGoBack(AlwaysValid) && history.CanGoForward(AlwaysValid),
            "Middle entry can go both back and forward.");

        Assert(history.TryGoForward(AlwaysValid, out target) && target == NavigationLocation.ForPage("Assistant", "s2"),
            "Forward should return to session 2.");

        // Recording a new destination truncates the forward branch (Toolchains).
        Assert(history.Record(NavigationLocation.ForPage("Installs")), "New branch entry should record.");
        Assert(!history.CanGoForward(AlwaysValid), "Forward branch must be truncated after recording.");
        Assert(history.TryGoBack(AlwaysValid, out target) && target == NavigationLocation.ForPage("Assistant", "s2"),
            "Back from new branch should return to pivot session 2.");
    }

    private static void CheckEmptyAssistantCoalescing()
    {
        var history = new NavigationHistory();
        static bool AlwaysValid(NavigationLocation _) => true;

        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", null));
        history.Record(NavigationLocation.ForPage("Assistant", "s1"));

        Assert(history.Count == 2, "Opening a real conversation should replace the empty Assistant placeholder.");
        Assert(history.TryGoBack(AlwaysValid, out var target) && target == NavigationLocation.ForPage("Projects"),
            "Back from first opened session should return directly to Projects.");

        // Re-opening the previous session after an empty placeholder collapses adjacent duplicates.
        history.Clear();
        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", "s1"));
        history.Record(NavigationLocation.ForPage("Assistant", null));
        history.Record(NavigationLocation.ForPage("Assistant", "s1"));
        Assert(history.Count == 2 && history.Current == NavigationLocation.ForPage("Assistant", "s1"),
            "Coalescing back to the previous session should not duplicate it.");
    }

    private static void CheckDynamicInvalidSkippingAndDeduplication()
    {
        var history = new NavigationHistory();
        var liveSessions = new HashSet<string>(StringComparer.Ordinal) { "s1", "s2" };
        var showWorkbench = true;

        bool IsValid(NavigationLocation loc)
            => loc.IsAssistant
                ? loc.ConversationId is null || liveSessions.Contains(loc.ConversationId)
                : showWorkbench;

        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", "s1"));
        history.Record(NavigationLocation.ForPage("Assistant", "s2"));
        history.Record(NavigationLocation.ForPage("Projects"));

        // Delete both sessions so going back from Projects must not stop on Projects again.
        liveSessions.Clear();
        Assert(!history.CanGoBack(IsValid),
            "Skipping invalid entries must not offer Back to a duplicate of the current page.");

        // Restore s1, then hide workbench pages (GeneralAi view).
        liveSessions.Add("s1");
        Assert(history.TryGoBack(IsValid, out var target) && target == NavigationLocation.ForPage("Assistant", "s1"),
            "Back should skip deleted s2 and land on live s1.");

        showWorkbench = false;
        Assert(!history.CanGoBack(IsValid) && !history.CanGoForward(IsValid),
            "Workbench pages hidden by the active navigation view must be skipped.");
    }

    private static void CheckCurrentInvalidPreservesForwardBranch()
    {
        var history = new NavigationHistory();
        var liveSessions = new HashSet<string>(StringComparer.Ordinal) { "s1", "s2", "s3" };

        bool IsValid(NavigationLocation loc)
            => !loc.IsAssistant || loc.ConversationId is null || liveSessions.Contains(loc.ConversationId);

        history.Record(NavigationLocation.ForPage("Assistant", "s1"));
        history.Record(NavigationLocation.ForPage("Assistant", "s2"));
        history.Record(NavigationLocation.ForPage("Assistant", "s3"));

        Assert(history.TryGoBack(IsValid, out var target) && target.ConversationId == "s2",
            "Back from s3 should land on s2.");

        // Archiving or deleting s2 invalidates the current entry without recording a new destination,
        // so both Back (s1) and Forward (s3) remain reachable.
        liveSessions.Remove("s2");
        Assert(history.CanGoBack(IsValid) && history.CanGoForward(IsValid),
            "Invalidating the current session must preserve both back and forward history.");
        Assert(history.TryGoForward(IsValid, out target) && target.ConversationId == "s3",
            "Forward from invalidated s2 should land on s3.");
        Assert(history.TryGoBack(IsValid, out target) && target.ConversationId == "s1",
            "Back from s3 should skip invalidated s2 and land on s1.");
    }

    private static void CheckHiddenPageViewOverride()
    {
        // Direction 1: Workbench mode explicitly opening a workspace on Assistant.
        var history = new NavigationHistory();
        var showWorkbench = true;
        var showAssistant = false;

        bool IsValid(NavigationLocation loc)
        {
            var visible = loc.IsAssistant ? showAssistant : showWorkbench;
            return visible || loc.AllowWhenPageHidden;
        }

        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", "ws-1", allowWhenPageHidden: true));
        history.Record(NavigationLocation.ForPage("Assistant", "chat-1", allowWhenPageHidden: false));

        // Under Workbench mode, Back from chat-1 lands on ws-1 (explicitly opened in Workbench), then Projects.
        Assert(history.TryGoBack(IsValid, out var target) && target.ConversationId == "ws-1",
            "Workspace explicitly opened under Workbench mode remains reachable.");
        Assert(history.TryGoBack(IsValid, out target) && target.PageKey == "Projects",
            "Back from Workbench workspace should return to Projects.");
        Assert(history.TryGoForward(IsValid, out target) && target.ConversationId == "ws-1",
            "Forward from Projects should return to the Workbench workspace.");
        Assert(!history.CanGoForward(IsValid),
            "Ordinary Assistant sessions without AllowWhenPageHidden remain unreachable in Workbench mode.");

        // Direction 2: General AI mode explicitly opening Installs via an engine install deeplink.
        history.Clear();
        showWorkbench = false;
        showAssistant = true;

        history.Record(NavigationLocation.ForPage("Projects", allowWhenPageHidden: false));
        history.Record(NavigationLocation.ForPage("Assistant", "chat-2"));
        history.Record(NavigationLocation.ForPage("Installs", allowWhenPageHidden: true));

        Assert(history.TryGoBack(IsValid, out target) && target.ConversationId == "chat-2",
            "Back from deeplinked Installs in General AI mode should return to chat-2.");
        Assert(!history.CanGoBack(IsValid),
            "Ordinary Workbench pages visited before switching to General AI remain unreachable.");
        Assert(history.TryGoForward(IsValid, out target) && target.PageKey == "Installs",
            "Forward from chat-2 should return to the deeplinked Installs page.");
    }

    private static void CheckArchivedAccessRule()
    {
        var history = new NavigationHistory();
        var archived = new HashSet<string>(StringComparer.Ordinal) { "s-archived-explicit" };

        bool IsValid(NavigationLocation loc)
            => !loc.IsAssistant || loc.ConversationId is null
               || !archived.Contains(loc.ConversationId) || loc.AllowArchived;

        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", "s-normal"));
        history.Record(NavigationLocation.ForPage("Assistant", "s-archived-explicit", allowArchived: true));
        history.Record(NavigationLocation.ForPage("Installs"));

        // Archiving a previously normal session hides it from history navigation.
        archived.Add("s-normal");

        Assert(history.TryGoBack(IsValid, out var target)
               && target.ConversationId == "s-archived-explicit",
            "Explicitly opened archived session remains reachable via Back.");
        Assert(history.TryGoBack(IsValid, out target) && target.PageKey == "Projects",
            "Normal session that was later archived should be skipped.");
    }

    private static void CheckTryApplyRollbackAndFallback()
    {
        var history = new NavigationHistory();
        static bool AlwaysValid(NavigationLocation _) => true;

        history.Record(NavigationLocation.ForPage("Projects"));
        history.Record(NavigationLocation.ForPage("Assistant", "missing-on-disk"));
        history.Record(NavigationLocation.ForPage("Assistant", "current"));

        NavigationLocation? applied = null;
        var moved = history.TryGoBack(AlwaysValid, loc =>
        {
            if (loc.ConversationId == "missing-on-disk") return false;
            applied = loc;
            return true;
        });

        Assert(moved && applied == NavigationLocation.ForPage("Projects") && history.Index == 0,
            "TryGoBack with tryApply should skip an entry that fails to open and advance to the next valid one.");

        // If every candidate fails tryApply, cursor remains untouched.
        var failedForward = history.TryGoForward(AlwaysValid, _ => false);
        Assert(!failedForward && history.Index == 0,
            "Failed tryApply must leave the history cursor unchanged.");
    }

    private static void CheckCapacityBound()
    {
        var history = new NavigationHistory(maxEntries: 3);
        static bool AlwaysValid(NavigationLocation _) => true;

        history.Record(NavigationLocation.ForPage("Assistant", "s1"));
        history.Record(NavigationLocation.ForPage("Assistant", "s2"));
        history.Record(NavigationLocation.ForPage("Assistant", "s3"));
        history.Record(NavigationLocation.ForPage("Assistant", "s4"));

        Assert(history.Count == 3 && history.Index == 2,
            "History must cap at maxEntries and keep index aligned to the newest entry.");
        Assert(history.TryGoBack(AlwaysValid, out var target) && target.ConversationId == "s3",
            "First back under cap should land on s3.");
        Assert(history.TryGoBack(AlwaysValid, out target) && target.ConversationId == "s2",
            "Second back under cap should land on s2.");
        Assert(!history.CanGoBack(AlwaysValid), "Oldest entry s1 should have been evicted.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
