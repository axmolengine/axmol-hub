using System.Globalization;
using AxmolHub.Core;

namespace AxmolHub;

internal enum GlobalSearchScope
{
    All,
    Files,
    Chats,
    Settings,
}

internal enum GlobalSearchGroupKind
{
    Chats,
    Messages,
    RecentFiles,
    Files,
    Settings,
    Workspaces,
    Suggestions,
}

internal enum GlobalSearchVisualKind
{
    ChatIdle,
    ChatRunning,
    ChatPendingApproval,
    ChatArchived,
    Icon,
}

internal sealed record GlobalSearchItem(
    string Id,
    GlobalSearchGroupKind Group,
    GlobalSearchVisualKind Visual,
    string? IconKey,
    string Title,
    string? SecondaryText,
    string? ShortcutHint,
    string[] Keywords,
    bool ShowWhenEmpty,
    int BasePriority,
    Action Execute,
    string? Snippet = null,
    IReadOnlyList<TextMatchSpan>? SnippetHighlights = null,
    bool KeepOpenOnExecute = false);

internal sealed record GlobalSearchGroup(
    GlobalSearchGroupKind Kind,
    string Label,
    IReadOnlyList<GlobalSearchItem> Items);

internal sealed record GlobalSearchSyncResult(
    IReadOnlyList<GlobalSearchGroup> Groups,
    IReadOnlySet<string> MatchedChatIds,
    bool NeedsContentSearch,
    bool NeedsFileSearch,
    string? BannerHint,
    string? EmptyHintOverride);

/// <summary>
/// Builds and ranks results for the shell-wide command palette and universal search overlay.
/// Phase 1 (<see cref="QuerySync"/>) stays pure and memory-only so keystrokes render instantaneously;
/// Phase 2 helpers format asynchronous conversation-content and workspace-file matches.
/// </summary>
internal static class GlobalSearchCatalog
{
    private const int EmptyQueryChatLimit = 6;
    private const int EmptyChatsScopeLimit = 20;
    private const int FilteredChatLimit = 30;
    private const int FilteredChatsScopeLimit = 40;
    private const int AllScopeFileLimit = 6;
    private const int FilesPageBase = 50;
    private const int FilesPageStep = 150;
    private const int FilesHardCap = 500;
    private const int RecentFilesEmptyLimit = 8;
    private const int FilteredSettingsLimit = 16;
    private const int FilteredWorkspacesLimit = 16;
    private const int FilteredSuggestionsLimit = 16;

    internal sealed record FileSearchPlan(
        IReadOnlyList<WorkspaceRankedFileMatch> RecentMatches,
        IReadOnlyList<WorkspaceRankedFileMatch> FileMatches,
        int TotalRemainingCount,
        int AppliedLimit,
        bool CollapsedUnderRecent,
        bool HitHardCap);

    internal static int FileLimitForLevel(int expansionLevel)
        => Math.Min(FilesHardCap, FilesPageBase + Math.Max(0, expansionLevel) * FilesPageStep);

    internal sealed record Context(
        ChatWorkspace Chat,
        HubWorkspace Workspace,
        HubPreferences Preferences,
        string CurrentPageKey,
        string? ActiveWorkspaceRoot,
        IReadOnlyList<string> RecentWorkspaceFiles,
        bool IsDarkTheme,
        bool CanToggleInspector,
        Action<string> OpenConversation,
        Action<string, int, bool> OpenConversationAtTurn,
        Action<string> OpenArchivedConversation,
        Action<string> OpenWorkspaceFolder,
        Action<string> OpenWorkspaceFileOrPreview,
        Action StartNewConversation,
        Action PickWorkspaceFolder,
        Action OpenNewWorkspaceFromProjects,
        Action OpenCloneRepository,
        Action<string> NavigateToPage,
        Action<string?, string?> OpenSettings,
        Action ToggleTheme,
        Action ToggleSidebar,
        Action ToggleInspector,
        Action CheckForUpdates);

    private sealed record SettingSpec(
        string Id,
        string Category,
        string CategoryTitleKey,
        string TitleKey,
        string? TargetControl,
        string IconKey,
        string[] Aliases,
        bool MacOsOnly = false,
        bool IsCategoryEntry = false,
        bool RequiresGitHubPushSignIn = false);

    private static readonly SettingSpec[] SettingSpecs =
    [
        new("setting:appearance", "appearance", "SettingsCatAppearance", "SettingsCatAppearance", null, "Hub.Icon.Contrast",
            ["appearance", "language", "theme", "外观", "语言", "主题"],
            IsCategoryEntry: true),
        new("setting:language", "appearance", "SettingsCatAppearance", "Language", "LanguagePicker", "Hub.Icon.Globe",
            ["language", "locale", "i18n", "english", "chinese", "语言", "中文", "英文"]),
        new("setting:theme", "appearance", "SettingsCatAppearance", "Theme", "ThemePicker", "Hub.Icon.Sun",
            ["theme", "dark", "light", "system", "appearance", "color", "主题", "深色", "浅色", "外观"]),
        new("setting:thinking", "appearance", "SettingsCatAppearance", "ShowThinking", "ShowThinkingCheck", "Hub.Icon.Assistant",
            ["thinking", "reasoning", "thought", "chat display", "思考", "推理", "过程"]),

        new("setting:providers", "providers", "ModelProviders", "ModelProviders", "AddProviderButton", "Hub.Icon.Assistant",
            ["provider", "model", "api", "key", "endpoint", "openai", "claude", "anthropic", "gemini", "deepseek", "copilot", "oauth", "模型", "提供商", "密钥", "接口"]),

        new("setting:permission", "permission", "ToolPermission", "ToolPermission", "ToolApprovalPicker", "Hub.Icon.PermissionAsk",
            ["permission", "tool", "approval", "safety", "权限", "工具", "审批"],
            IsCategoryEntry: true),
        new("setting:approval-mode", "permission", "ToolPermission", "DefaultApprovalModeTitle", "ToolApprovalPicker", "Hub.Icon.PermissionAsk",
            ["approval", "ask", "auto", "full", "mode", "审批", "默认审批", "自动"]),
        new("setting:speed-tier", "permission", "ToolPermission", "DefaultSpeedTierTitle", "DefaultSpeedTierPicker", "Hub.Icon.Speed",
            ["speed", "tier", "fast", "flex", "ultrafast", "速度", "档位"]),
        new("setting:commit-prefix", "permission", "ToolPermission", "CommitSummaryPrefixesTitle", "CommitSummaryPrefixesBox", "Hub.Icon.Branch",
            ["commit", "git", "prefix", "conventional", "提交", "前缀"]),
        new("setting:trust-grants", "permission", "ToolPermission", "TrustGrantsTitle", "TrustGrantsTitleLabel", "Hub.Icon.PermissionAuto",
            ["trust", "grant", "revoke", "always allow", "trusted", "信任", "授权", "撤销"]),
        new("setting:spawn", "permission", "ToolPermission", "AllowSpawnSessions", "SpawnCheck", "Hub.Icon.Branch",
            ["spawn", "subagent", "sub-session", "parallel", "子会话", "子代理"]),
        new("setting:spawn-limit", "permission", "ToolPermission", "MaxSpawnSessionsTitle", "SpawnLimitSlider", "Hub.Icon.Branch",
            ["spawn", "limit", "max", "subagent", "sub-session", "helper", "parallel", "子会话", "上限", "数量"]),
        new("setting:questions", "permission", "ToolPermission", "AllowAssistantQuestions", "AskQuestionsCheck", "Hub.Icon.ChatModeAsk",
            ["question", "ask", "clarify", "提问", "询问"]),
        new("setting:network-approval", "permission", "ToolPermission", "RequireNetworkApproval", "RequireNetworkApprovalCheck", "Hub.Icon.Globe",
            ["network", "approval", "outbound", "closed-source", "security", "web", "联网", "审批", "闭源", "安全"]),
        new("setting:web-allowed-domains", "permission", "ToolPermission", "WebAllowedDomainsTitle", "WebAllowedDomainsBox", "Hub.Icon.Globe",
            ["domain", "allowlist", "whitelist", "web_fetch", "fetch", "域名", "白名单", "联网"]),
        new("setting:web-fetch", "permission", "ToolPermission", "AllowWebFetch", "WebFetchCheck", "Hub.Icon.Globe",
            ["web", "fetch", "url", "http", "network", "网页", "抓取", "联网"]),
        new("setting:web-search", "permission", "ToolPermission", "AllowWebSearch", "WebSearchCheck", "Hub.Icon.Search",
            ["web", "search", "tavily", "exa", "tinyfish", "parallel", "keyless", "byok", "api key", "internet", "联网", "搜索"]),
        new("setting:web-search-provider", "permission", "ToolPermission", "WebSearchProviderTitle", "WebSearchProviderPicker", "Hub.Icon.Search",
            ["web", "search", "provider", "tavily", "exa", "tinyfish", "parallel", "byok", "api key", "搜索", "提供商"]),
        new("setting:github-push", "permission", "ToolPermission", "GitPushCredentialsTitle", "GitHubPushSignOutButton", "Hub.Icon.Branch",
            ["github", "git", "push", "credentials", "sign out", "token", "推送", "凭据", "退出"],
            RequiresGitHubPushSignIn: true),
        new("setting:mac-permissions", "permission", "ToolPermission", "MacSystemPermissionsTitle", "MacSystemPermissionsGroup", "Hub.Icon.PermissionAsk",
            ["macos", "screen", "recording", "accessibility", "notification", "tcc", "屏幕录制", "辅助功能", "通知", "系统权限"],
            MacOsOnly: true),

        new("setting:archived", "archived", "ArchivedSessionsTitle", "ArchivedSessionsTitle", "ArchivedSearchBox", "Hub.Icon.Changes",
            ["archived", "archive", "history", "restore", "归档", "历史", "恢复"]),

        new("setting:engine-source", "engine", "DownloadSource", "DownloadSource", "DownloadSourcePicker", "Hub.Icon.Installs",
            ["download", "source", "mirror", "github", "atomgit", "custom", "engine", "下载源", "镜像", "引擎"]),

        new("setting:storage-data", "storage", "Storage", "DataDirectory", "DataLocation", "Hub.Icon.Folder",
            ["storage", "data", "directory", "folder", "relocate", "migrate", "存储", "数据目录", "迁移"]),
        new("setting:storage-projects", "storage", "Storage", "DefaultProjectDirectory", "DefaultProjectLocation", "Hub.Icon.Projects",
            ["project", "directory", "folder", "default", "项目目录", "默认项目"]),
        new("setting:storage-engine", "storage", "Storage", "DefaultEngine", "DefaultEngine", "Hub.Icon.Installs",
            ["default", "engine", "默认引擎"]),

        new("setting:updates", "updates", "Updates", "Updates", "UpdateChannelPicker", "Hub.Icon.Refresh",
            ["update", "version", "channel", "stable", "preview", "upgrade", "更新", "版本", "通道"],
            IsCategoryEntry: true),
        new("setting:update-channel", "updates", "Updates", "UpdateChannel", "UpdateChannelPicker", "Hub.Icon.Refresh",
            ["update", "channel", "stable", "preview", "release", "更新通道", "稳定", "预览"]),
        new("setting:auto-download", "updates", "Updates", "AutoDownloadUpdates", "AutoDownloadCheck", "Hub.Icon.ArrowDown",
            ["auto", "download", "update", "自动下载", "更新"]),

        new("setting:editors", "editors", "Editors", "Editors", "EditorPicker", "Hub.Icon.Edit",
            ["editor", "ide", "vscode", "vs code", "cursor", "rider", "visual studio", "编辑器", "代码编辑器"]),
    ];

    internal static string PrimaryShortcut(string key)
        => OperatingSystem.IsMacOS() ? "⌘" + key : "Ctrl+" + key;

    internal static string ScopeLabel(GlobalSearchScope scope) => scope switch
    {
        GlobalSearchScope.Files => HubStrings.Get("GlobalSearchScopeFiles"),
        GlobalSearchScope.Chats => HubStrings.Get("GlobalSearchScopeChats"),
        GlobalSearchScope.Settings => HubStrings.Get("GlobalSearchScopeSettings"),
        _ => HubStrings.Get("GlobalSearchScopeAll"),
    };

    internal static string PlaceholderFor(GlobalSearchScope scope, string? activeWorkspaceRoot) => scope switch
    {
        GlobalSearchScope.Files when !string.IsNullOrWhiteSpace(activeWorkspaceRoot)
            => string.Format(CultureInfo.CurrentCulture,
                HubStrings.Get("GlobalSearchPlaceholderFilesFormat"),
                SessionGroupKey.LabelFor(activeWorkspaceRoot)),
        GlobalSearchScope.Files => HubStrings.Get("GlobalSearchPlaceholderFilesNoWorkspace"),
        GlobalSearchScope.Chats => HubStrings.Get("GlobalSearchPlaceholderChats"),
        GlobalSearchScope.Settings => HubStrings.Get("GlobalSearchPlaceholderSettings"),
        _ => HubStrings.Get("GlobalSearchPlaceholder"),
    };

    internal static GlobalSearchSyncResult QuerySync(
        Context context,
        GlobalSearchScope scope,
        string rawQuery,
        int fileExpansionLevel = 0)
    {
        var query = (rawQuery ?? "").Trim();
        var tokens = query.Length == 0
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var groups = new List<GlobalSearchGroup>(4);
        var matchedChatIds = new HashSet<string>(StringComparer.Ordinal);
        var hasWorkspace = !string.IsNullOrWhiteSpace(context.ActiveWorkspaceRoot);

        if (scope == GlobalSearchScope.Files)
        {
            if (!hasWorkspace)
            {
                var banner = HubStrings.Get("GlobalSearchNoWorkspaceForFiles");
                var workspaces = BuildWorkspaceItems(context, showWhenEmpty: true);
                var matchedWorkspaces = FilterAndRank(workspaces, tokens, tokens.Length == 0 ? 8 : FilteredWorkspacesLimit);
                if (matchedWorkspaces.Count > 0)
                {
                    groups.Add(new GlobalSearchGroup(
                        GlobalSearchGroupKind.Workspaces,
                        HubStrings.Get("GlobalSearchGroupWorkspaces"),
                        matchedWorkspaces));
                }

                if (NavigationViews.ShowsAssistant(context.Preferences.NavigationView))
                {
                    var navView = NavigationViews.Normalize(context.Preferences.NavigationView);
                    var folderActions = new List<GlobalSearchItem>
                    {
                        new(
                            Id: "action:open-folder",
                            Group: GlobalSearchGroupKind.Suggestions,
                            Visual: GlobalSearchVisualKind.Icon,
                            IconKey: "Hub.Icon.Folder",
                            Title: HubStrings.Get("GroupNewWorkspaceTip"),
                            SecondaryText: null,
                            ShortcutHint: PrimaryShortcut("O"),
                            Keywords: ["open folder", "workspace", "folder", "打开文件夹", "工作区"],
                            ShowWhenEmpty: true,
                            BasePriority: 0,
                            Execute: context.PickWorkspaceFolder),
                    };
                    if (navView == NavigationViews.WorkbenchPlus)
                    {
                        folderActions.Add(new GlobalSearchItem(
                            Id: "action:add-from-projects",
                            Group: GlobalSearchGroupKind.Suggestions,
                            Visual: GlobalSearchVisualKind.Icon,
                            IconKey: "Hub.Icon.Projects",
                            Title: HubStrings.Get("GlobalSearchAddFromProjects"),
                            SecondaryText: null,
                            ShortcutHint: null,
                            Keywords: ["add workspace", "project", "从项目添加", "工作区"],
                            ShowWhenEmpty: true,
                            BasePriority: 1,
                            Execute: context.OpenNewWorkspaceFromProjects));
                    }

                    var matchedActions = FilterAndRank(folderActions, tokens, 4);
                    if (matchedActions.Count > 0)
                    {
                        groups.Add(new GlobalSearchGroup(
                            GlobalSearchGroupKind.Suggestions,
                            HubStrings.Get("GlobalSearchGroupSuggestions"),
                            matchedActions));
                    }
                }

                return new GlobalSearchSyncResult(
                    groups,
                    matchedChatIds,
                    NeedsContentSearch: false,
                    NeedsFileSearch: false,
                    BannerHint: banner,
                    EmptyHintOverride: tokens.Length == 0 ? banner : null);
            }

            if (tokens.Length == 0 && context.RecentWorkspaceFiles.Count > 0)
            {
                var recentItems = BuildRecentFileItems(context, context.ActiveWorkspaceRoot!, fileExpansionLevel > 0 ? 30 : RecentFilesEmptyLimit);
                if (recentItems.Count > 0)
                {
                    groups.Add(new GlobalSearchGroup(
                        GlobalSearchGroupKind.RecentFiles,
                        HubStrings.Get("GlobalSearchGroupRecentFiles"),
                        recentItems));
                }
            }

            return new GlobalSearchSyncResult(
                groups,
                matchedChatIds,
                NeedsContentSearch: false,
                NeedsFileSearch: true,
                BannerHint: null,
                EmptyHintOverride: null);
        }

        if (scope == GlobalSearchScope.Chats)
        {
            var chatLimit = tokens.Length == 0 ? EmptyChatsScopeLimit : FilteredChatsScopeLimit;
            var chats = FilterAndRank(BuildChatItems(context, includeArchived: tokens.Length > 0), tokens, chatLimit);
            if (chats.Count > 0)
            {
                groups.Add(new GlobalSearchGroup(
                    GlobalSearchGroupKind.Chats,
                    HubStrings.Get("GlobalSearchGroupChats"),
                    chats));
                CollectChatIds(chats, matchedChatIds);
            }

            return new GlobalSearchSyncResult(
                groups,
                matchedChatIds,
                NeedsContentSearch: ConversationSearchIndex.ShouldSearchContent(query),
                NeedsFileSearch: false,
                BannerHint: null,
                EmptyHintOverride: null);
        }

        if (scope == GlobalSearchScope.Settings)
        {
            var settingItems = BuildSettingItems(context, showWhenEmpty: true);
            var matchedSettings = FilterAndRank(settingItems, tokens, settingItems.Count);
            if (matchedSettings.Count > 0)
            {
                groups.Add(new GlobalSearchGroup(
                    GlobalSearchGroupKind.Settings,
                    HubStrings.Get("GlobalSearchGroupSettings"),
                    matchedSettings));
            }

            return new GlobalSearchSyncResult(
                groups,
                matchedChatIds,
                NeedsContentSearch: false,
                NeedsFileSearch: false,
                BannerHint: null,
                EmptyHintOverride: null);
        }

        // GlobalSearchScope.All
        var allChats = FilterAndRank(BuildChatItems(context, includeArchived: tokens.Length > 0), tokens,
            tokens.Length == 0 ? EmptyQueryChatLimit : FilteredChatLimit);
        if (allChats.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Chats,
                HubStrings.Get("GlobalSearchGroupChats"),
                allChats));
            CollectChatIds(allChats, matchedChatIds);
        }

        if (tokens.Length == 0)
        {
            var suggestions = FilterAndRank(BuildSuggestionItems(context), tokens, FilteredSuggestionsLimit);
            if (suggestions.Count > 0)
            {
                groups.Add(new GlobalSearchGroup(
                    GlobalSearchGroupKind.Suggestions,
                    HubStrings.Get("GlobalSearchGroupSuggestions"),
                    suggestions));
            }

            return new GlobalSearchSyncResult(
                groups,
                matchedChatIds,
                NeedsContentSearch: false,
                NeedsFileSearch: false,
                BannerHint: null,
                EmptyHintOverride: null);
        }

        var settings = FilterAndRank(BuildSettingItems(context), tokens, FilteredSettingsLimit);
        if (settings.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Settings,
                HubStrings.Get("GlobalSearchGroupSettings"),
                settings));
        }

        var workspacesAll = FilterAndRank(BuildWorkspaceItems(context), tokens, FilteredWorkspacesLimit);
        if (workspacesAll.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Workspaces,
                HubStrings.Get("GlobalSearchGroupWorkspaces"),
                workspacesAll));
        }

        var filteredSuggestions = FilterAndRank(BuildSuggestionItems(context), tokens, FilteredSuggestionsLimit);
        if (filteredSuggestions.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Suggestions,
                HubStrings.Get("GlobalSearchGroupSuggestions"),
                filteredSuggestions));
        }

        return new GlobalSearchSyncResult(
            groups,
            matchedChatIds,
            NeedsContentSearch: ConversationSearchIndex.ShouldSearchContent(query),
            NeedsFileSearch: hasWorkspace,
            BannerHint: null,
            EmptyHintOverride: null);
    }

    internal static GlobalSearchGroup? BuildContentGroup(
        Context context,
        IReadOnlyList<ConversationContentMatch> matches)
    {
        if (matches.Count == 0) return null;

        var activeById = context.Chat.Conversations
            .Where(s => s.SpawnedBy is null)
            .ToDictionary(s => s.Id, StringComparer.Ordinal);
        var archivedById = context.Chat.ArchivedConversations
            .Where(s => s.SpawnedBy is null)
            .ToDictionary(s => s.Id, StringComparer.Ordinal);
        var archivedBadge = HubStrings.Get("GlobalSearchArchivedBadge");

        var items = new List<GlobalSearchItem>(matches.Count);
        var priority = 0;

        foreach (var match in matches)
        {
            var isArchived = false;
            if (!activeById.TryGetValue(match.ConversationId, out var summary))
            {
                if (!archivedById.TryGetValue(match.ConversationId, out summary)) continue;
                isArchived = true;
            }

            var workspaceLabel = string.IsNullOrWhiteSpace(summary.WorkspaceRoot)
                ? null
                : SessionGroupKey.LabelFor(summary.WorkspaceRoot);
            var secondary = isArchived
                ? (string.IsNullOrWhiteSpace(workspaceLabel) ? archivedBadge : workspaceLabel + " · " + archivedBadge)
                : workspaceLabel;
            var visual = isArchived
                ? GlobalSearchVisualKind.ChatArchived
                : summary.PendingApprovals > 0
                    ? GlobalSearchVisualKind.ChatPendingApproval
                    : context.Chat.IsRunning(summary.Id) || context.Chat.IsWakeQueued(summary.Id)
                        ? GlobalSearchVisualKind.ChatRunning
                        : GlobalSearchVisualKind.ChatIdle;

            var convId = summary.Id;
            var turnIndex = match.TurnSourceIndex;
            var archivedFlag = isArchived;
            items.Add(new GlobalSearchItem(
                Id: "msg:" + convId + ":" + turnIndex,
                Group: GlobalSearchGroupKind.Messages,
                Visual: visual,
                IconKey: null,
                Title: summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation"),
                SecondaryText: secondary,
                ShortcutHint: null,
                Keywords: [],
                ShowWhenEmpty: false,
                BasePriority: priority++,
                Execute: () => context.OpenConversationAtTurn(convId, turnIndex, archivedFlag),
                Snippet: match.Snippet,
                SnippetHighlights: match.Highlights));
        }

        return items.Count == 0
            ? null
            : new GlobalSearchGroup(
                GlobalSearchGroupKind.Messages,
                HubStrings.Get("GlobalSearchGroupMessages"),
                items);
    }

    /// <summary>
    /// Runs workspace file filtering, relative-path computation, and fuzzy ranking off the UI thread
    /// while honoring cancellation so large repositories never stall typing or Escape.
    /// </summary>
    internal static FileSearchPlan ComputeFileSearch(
        GlobalSearchScope scope,
        string root,
        string rawQuery,
        IReadOnlyList<string> recentWorkspaceFiles,
        IReadOnlyList<WorkspaceDirectoryEntry> allFiles,
        int fileExpansionLevel,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(root) || allFiles.Count == 0)
            return new FileSearchPlan([], [], 0, 0, false, false);

        var query = (rawQuery ?? "").Trim();
        if (scope == GlobalSearchScope.Files && query.Length == 0)
        {
            var recentLimit = fileExpansionLevel > 0 ? 30 : RecentFilesEmptyLimit;
            var recentMatches = new List<WorkspaceRankedFileMatch>(Math.Min(recentLimit, recentWorkspaceFiles.Count));
            var recentPaths = new HashSet<string>(WorkspaceExplorer.WorkspacePathComparer);
            foreach (var path in recentWorkspaceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recentMatches.Count >= recentLimit) break;
                if (string.IsNullOrWhiteSpace(path)) continue;
                var name = Path.GetFileName(path);
                if (name.Length == 0 || !recentPaths.Add(path)) continue;
                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                var slash = rel.LastIndexOf('/');
                recentMatches.Add(new WorkspaceRankedFileMatch(name, path, rel, slash > 0 ? rel[..slash] : "", 0));
            }

            var remaining = new List<WorkspaceDirectoryEntry>(allFiles.Count);
            for (var i = 0; i < allFiles.Count; i++)
            {
                if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!recentPaths.Contains(allFiles[i].Path)) remaining.Add(allFiles[i]);
            }

            if (remaining.Count == 0)
                return new FileSearchPlan(recentMatches, [], 0, 0, false, false);

            // Empty Files view with recent files starts collapsed to "Recent Files + Show N more..."
            // until the user clicks expand (level 1 -> 50, level 2 -> 200, level 3 -> 350, level 4 -> 500).
            if (fileExpansionLevel == 0 && recentMatches.Count > 0)
            {
                return new FileSearchPlan(recentMatches, [], remaining.Count, 0, CollapsedUnderRecent: true, HitHardCap: false);
            }

            var effectiveLevel = recentMatches.Count > 0 ? Math.Max(0, fileExpansionLevel - 1) : fileExpansionLevel;
            var limit = FileLimitForLevel(effectiveLevel);
            var take = Math.Min(limit, remaining.Count);
            var fileMatches = new WorkspaceRankedFileMatch[take];
            for (var i = 0; i < take; i++)
            {
                if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                var entry = remaining[i];
                var rel = Path.GetRelativePath(root, entry.Path).Replace('\\', '/');
                var slash = rel.LastIndexOf('/');
                fileMatches[i] = new WorkspaceRankedFileMatch(entry.Name, entry.Path, rel, slash > 0 ? rel[..slash] : "", 0);
            }

            return new FileSearchPlan(
                recentMatches,
                fileMatches,
                remaining.Count,
                limit,
                CollapsedUnderRecent: false,
                HitHardCap: limit >= FilesHardCap && remaining.Count > take);
        }

        var searchLimit = scope == GlobalSearchScope.All
            ? AllScopeFileLimit
            : FileLimitForLevel(fileExpansionLevel);
        var ranked = WorkspaceFileCatalog.SearchRanked(allFiles, root, query, cancellationToken, searchLimit);
        return new FileSearchPlan(
            [],
            ranked.Matches,
            ranked.TotalMatches,
            searchLimit,
            CollapsedUnderRecent: false,
            HitHardCap: scope == GlobalSearchScope.Files && searchLimit >= FilesHardCap && ranked.TotalMatches > ranked.Matches.Count);
    }

    internal static (IReadOnlyList<GlobalSearchGroup> Groups, string? FooterHint) BuildFileGroups(
        Context context,
        GlobalSearchScope scope,
        FileSearchPlan plan,
        Action expandMoreAction,
        Action switchToFilesScopeAction)
    {
        var groups = new List<GlobalSearchGroup>(2);

        if (plan.RecentMatches.Count > 0)
        {
            var recentItems = new List<GlobalSearchItem>(plan.RecentMatches.Count);
            for (var i = 0; i < plan.RecentMatches.Count; i++)
            {
                var match = plan.RecentMatches[i];
                recentItems.Add(BuildFileItem(context, match.Name, match.FullPath, match.DirectoryLabel, i, GlobalSearchGroupKind.RecentFiles));
            }
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.RecentFiles,
                HubStrings.Get("GlobalSearchGroupRecentFiles"),
                recentItems));
        }

        if (plan.CollapsedUnderRecent && plan.TotalRemainingCount > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Files,
                "",
                [
                    new GlobalSearchItem(
                        Id: "action:files-show-more",
                        Group: GlobalSearchGroupKind.Files,
                        Visual: GlobalSearchVisualKind.Icon,
                        IconKey: "Hub.Icon.Folder",
                        Title: string.Format(CultureInfo.CurrentCulture,
                            HubStrings.Get("GlobalSearchShowMoreFilesFormat"), plan.TotalRemainingCount),
                        SecondaryText: null,
                        ShortcutHint: null,
                        Keywords: [],
                        ShowWhenEmpty: true,
                        BasePriority: 0,
                        Execute: expandMoreAction,
                        KeepOpenOnExecute: true),
                ]));
            return (groups, null);
        }

        if (plan.FileMatches.Count == 0) return (groups, null);

        var items = new List<GlobalSearchItem>(plan.FileMatches.Count + 1);
        for (var i = 0; i < plan.FileMatches.Count; i++)
        {
            var match = plan.FileMatches[i];
            items.Add(BuildFileItem(context, match.Name, match.FullPath, match.DirectoryLabel, i));
        }

        string? footerHint = null;
        var overflow = plan.TotalRemainingCount - plan.FileMatches.Count;
        if (overflow > 0)
        {
            if (scope == GlobalSearchScope.All)
            {
                items.Add(new GlobalSearchItem(
                    Id: "action:switch-to-files",
                    Group: GlobalSearchGroupKind.Files,
                    Visual: GlobalSearchVisualKind.Icon,
                    IconKey: "Hub.Icon.Folder",
                    Title: string.Format(CultureInfo.CurrentCulture,
                        HubStrings.Get("GlobalSearchShowMoreFilesFormat"), overflow),
                    SecondaryText: null,
                    ShortcutHint: PrimaryShortcut("P"),
                    Keywords: [],
                    ShowWhenEmpty: false,
                    BasePriority: items.Count,
                    Execute: switchToFilesScopeAction,
                    KeepOpenOnExecute: true));
            }
            else if (!plan.HitHardCap)
            {
                items.Add(new GlobalSearchItem(
                    Id: "action:files-show-more",
                    Group: GlobalSearchGroupKind.Files,
                    Visual: GlobalSearchVisualKind.Icon,
                    IconKey: "Hub.Icon.Folder",
                    Title: string.Format(CultureInfo.CurrentCulture,
                        HubStrings.Get("GlobalSearchShowMoreFilesFormat"), overflow),
                    SecondaryText: null,
                    ShortcutHint: null,
                    Keywords: [],
                    ShowWhenEmpty: true,
                    BasePriority: items.Count,
                    Execute: expandMoreAction,
                    KeepOpenOnExecute: true));
            }
            else
            {
                // At the hard cap, show a quiet refine-query hint instead of a dead "Show more" button.
                footerHint = string.Format(
                    CultureInfo.CurrentCulture,
                    HubStrings.Get("GlobalSearchFileLimitHintFormat"),
                    plan.AppliedLimit);
            }
        }

        groups.Add(new GlobalSearchGroup(
            GlobalSearchGroupKind.Files,
            HubStrings.Get("GlobalSearchGroupFiles"),
            items));
        return (groups, footerHint);
    }

    internal static IReadOnlyList<GlobalSearchGroup> MergeGroups(
        IReadOnlyList<GlobalSearchGroup> syncGroups,
        GlobalSearchGroup? contentGroup,
        IReadOnlyList<GlobalSearchGroup> fileGroups)
    {
        var byKind = new Dictionary<GlobalSearchGroupKind, List<GlobalSearchGroup>>();

        void Add(GlobalSearchGroup group)
        {
            if (group.Items.Count == 0) return;
            if (!byKind.TryGetValue(group.Kind, out var list))
                list = byKind[group.Kind] = [];
            list.Add(group);
        }

        foreach (var g in syncGroups) Add(g);
        if (contentGroup is not null) Add(contentGroup);
        if (fileGroups.Count > 0)
        {
            // Async file groups supersede the preliminary RecentFiles sync snapshot so there is no duplication.
            byKind.Remove(GlobalSearchGroupKind.RecentFiles);
            byKind.Remove(GlobalSearchGroupKind.Files);
            foreach (var g in fileGroups) Add(g);
        }

        GlobalSearchGroupKind[] order =
        [
            GlobalSearchGroupKind.Chats,
            GlobalSearchGroupKind.Messages,
            GlobalSearchGroupKind.RecentFiles,
            GlobalSearchGroupKind.Files,
            GlobalSearchGroupKind.Settings,
            GlobalSearchGroupKind.Workspaces,
            GlobalSearchGroupKind.Suggestions,
        ];

        var merged = new List<GlobalSearchGroup>();
        foreach (var kind in order)
        {
            if (byKind.TryGetValue(kind, out var list)) merged.AddRange(list);
        }

        return merged;
    }

    private static List<GlobalSearchItem> BuildRecentFileItems(Context context, string root, int limit)
    {
        var items = new List<GlobalSearchItem>();
        var priority = 0;
        foreach (var path in context.RecentWorkspaceFiles)
        {
            if (items.Count >= limit) break;
            if (string.IsNullOrWhiteSpace(path)) continue;
            var name = Path.GetFileName(path);
            if (name.Length == 0) continue;
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            var slash = rel.LastIndexOf('/');
            var dir = slash > 0 ? rel[..slash] : "";
            items.Add(BuildFileItem(context, name, path, dir, priority++, GlobalSearchGroupKind.RecentFiles));
        }
        return items;
    }

    private static GlobalSearchItem BuildFileItem(
        Context context,
        string name,
        string fullPath,
        string directoryLabel,
        int priority,
        GlobalSearchGroupKind group = GlobalSearchGroupKind.Files)
    {
        var filePath = fullPath;
        var iconKey = MainWindow.IsPreviewableImagePath(filePath) ? "Hub.Icon.Image" : "Hub.Icon.File";
        return new GlobalSearchItem(
            Id: "file:" + filePath,
            Group: group,
            Visual: GlobalSearchVisualKind.Icon,
            IconKey: iconKey,
            Title: name,
            SecondaryText: directoryLabel.Length > 0 ? directoryLabel : null,
            ShortcutHint: null,
            Keywords: [],
            ShowWhenEmpty: true,
            BasePriority: priority,
            Execute: () => context.OpenWorkspaceFileOrPreview(filePath));
    }

    private static void CollectChatIds(IReadOnlyList<GlobalSearchItem> items, HashSet<string> target)
    {
        foreach (var item in items)
        {
            if (item.Id.StartsWith("chat:", StringComparison.Ordinal))
                target.Add(item.Id["chat:".Length..]);
            else if (item.Id.StartsWith("archived-chat:", StringComparison.Ordinal))
                target.Add(item.Id["archived-chat:".Length..]);
        }
    }

    private static List<GlobalSearchItem> BuildChatItems(Context context, bool includeArchived)
    {
        var items = new List<GlobalSearchItem>();
        var priority = 0;

        foreach (var summary in context.Chat.Conversations)
        {
            if (summary.SpawnedBy is not null) continue;
            var workspaceLabel = string.IsNullOrWhiteSpace(summary.WorkspaceRoot)
                ? null
                : SessionGroupKey.LabelFor(summary.WorkspaceRoot);
            var visual = summary.PendingApprovals > 0
                ? GlobalSearchVisualKind.ChatPendingApproval
                : context.Chat.IsRunning(summary.Id) || context.Chat.IsWakeQueued(summary.Id)
                    ? GlobalSearchVisualKind.ChatRunning
                    : GlobalSearchVisualKind.ChatIdle;

            var keywords = string.IsNullOrWhiteSpace(summary.WorkspaceRoot)
                ? Array.Empty<string>()
                : [workspaceLabel ?? "", summary.WorkspaceRoot];

            var conversationId = summary.Id;
            items.Add(new GlobalSearchItem(
                Id: "chat:" + conversationId,
                Group: GlobalSearchGroupKind.Chats,
                Visual: visual,
                IconKey: null,
                Title: summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation"),
                SecondaryText: workspaceLabel,
                ShortcutHint: null,
                Keywords: keywords,
                ShowWhenEmpty: true,
                BasePriority: priority++,
                Execute: () => context.OpenConversation(conversationId)));
        }

        if (includeArchived)
        {
            var archivedBadge = HubStrings.Get("GlobalSearchArchivedBadge");
            foreach (var summary in context.Chat.ArchivedConversations)
            {
                if (summary.SpawnedBy is not null) continue;
                var workspaceLabel = string.IsNullOrWhiteSpace(summary.WorkspaceRoot)
                    ? null
                    : SessionGroupKey.LabelFor(summary.WorkspaceRoot);
                var secondary = string.IsNullOrWhiteSpace(workspaceLabel)
                    ? archivedBadge
                    : workspaceLabel + " · " + archivedBadge;

                var keywords = new List<string> { archivedBadge, "archived", "归档" };
                if (!string.IsNullOrWhiteSpace(workspaceLabel)) keywords.Add(workspaceLabel);
                if (!string.IsNullOrWhiteSpace(summary.WorkspaceRoot)) keywords.Add(summary.WorkspaceRoot);

                var conversationId = summary.Id;
                items.Add(new GlobalSearchItem(
                    Id: "archived-chat:" + conversationId,
                    Group: GlobalSearchGroupKind.Chats,
                    Visual: GlobalSearchVisualKind.ChatArchived,
                    IconKey: null,
                    Title: summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation"),
                    SecondaryText: secondary,
                    ShortcutHint: null,
                    Keywords: [.. keywords],
                    ShowWhenEmpty: false,
                    BasePriority: 10000 + priority++,
                    Execute: () => context.OpenArchivedConversation(conversationId)));
            }
        }

        return items;
    }

    private static List<GlobalSearchItem> BuildSettingItems(Context context, bool showWhenEmpty = false)
    {
        var items = new List<GlobalSearchItem>(SettingSpecs.Length);
        var isMac = OperatingSystem.IsMacOS();
        var hasGitHubPushSignIn = context.Chat.HasGitHubPushSignIn();
        var priority = 0;

        foreach (var spec in SettingSpecs)
        {
            if (spec.MacOsOnly && !isMac) continue;
            if (spec.RequiresGitHubPushSignIn && !hasGitHubPushSignIn) continue;

            var title = HubStrings.Get(spec.TitleKey);
            var categoryLabel = HubStrings.Get(spec.CategoryTitleKey);
            var secondary = string.Equals(spec.TitleKey, spec.CategoryTitleKey, StringComparison.Ordinal)
                ? HubStrings.Get("Settings")
                : categoryLabel;

            var keywords = new List<string>(spec.Aliases.Length + 6)
            {
                HubTexts.Get(spec.TitleKey, "en-US"),
                HubTexts.Get(spec.TitleKey, "zh-CN"),
                HubTexts.Get(spec.CategoryTitleKey, "en-US"),
                HubTexts.Get(spec.CategoryTitleKey, "zh-CN"),
                "settings",
                "设置",
            };
            keywords.AddRange(spec.Aliases);

            var category = spec.Category;
            var target = spec.TargetControl;
            items.Add(new GlobalSearchItem(
                Id: spec.Id,
                Group: GlobalSearchGroupKind.Settings,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: spec.IconKey,
                Title: title,
                SecondaryText: secondary,
                ShortcutHint: null,
                Keywords: [.. keywords],
                ShowWhenEmpty: showWhenEmpty && !spec.IsCategoryEntry,
                BasePriority: priority++,
                Execute: () => context.OpenSettings(category, target)));
        }

        return items;
    }

    private static List<GlobalSearchItem> BuildWorkspaceItems(Context context, bool showWhenEmpty = false)
    {
        var items = new List<GlobalSearchItem>();
        // CanonicalRoot already folds case on Windows only and preserves case on case-sensitive filesystems.
        var byCanonical = new Dictionary<string, int>(StringComparer.Ordinal);
        var priority = 0;

        foreach (var root in Enumerable.Reverse(context.Chat.Workspaces))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var canonical = WorkspacePaths.CanonicalRoot(root) ?? root;
            if (byCanonical.ContainsKey(canonical)) continue;
            var label = SessionGroupKey.LabelFor(root);
            var path = root;
            byCanonical[canonical] = items.Count;
            items.Add(new GlobalSearchItem(
                Id: "workspace:" + canonical,
                Group: GlobalSearchGroupKind.Workspaces,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.Folder",
                Title: label,
                SecondaryText: CompactPath(path),
                ShortcutHint: null,
                Keywords: [path, "workspace", "folder", "工作区", "目录"],
                ShowWhenEmpty: showWhenEmpty,
                BasePriority: priority++,
                Execute: () => context.OpenWorkspaceFolder(path)));
        }

        foreach (var project in context.Workspace.State.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.Path)) continue;
            var canonical = WorkspacePaths.CanonicalRoot(project.Path) ?? project.Path;
            var projectPath = project.Path;
            if (byCanonical.TryGetValue(canonical, out var existingIndex))
            {
                // Merge project name and keywords into the existing workspace entry so searches by project name still hit.
                var existing = items[existingIndex];
                var mergedKeywords = new List<string>(existing.Keywords);
                foreach (var kw in new[] { project.Name, projectPath, "project", "axmol", "项目" })
                {
                    if (!string.IsNullOrWhiteSpace(kw)
                        && !mergedKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
                    {
                        mergedKeywords.Add(kw);
                    }
                }
                items[existingIndex] = existing with { Keywords = [.. mergedKeywords] };
                continue;
            }

            byCanonical[canonical] = items.Count;
            items.Add(new GlobalSearchItem(
                Id: "project:" + canonical,
                Group: GlobalSearchGroupKind.Workspaces,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.Projects",
                Title: project.Name,
                SecondaryText: CompactPath(projectPath),
                ShortcutHint: null,
                Keywords: [projectPath, "project", "axmol", "项目"],
                ShowWhenEmpty: showWhenEmpty,
                BasePriority: priority++,
                Execute: () => context.OpenWorkspaceFolder(projectPath)));
        }

        return items;
    }

    private static List<GlobalSearchItem> BuildSuggestionItems(Context context)
    {
        var navView = NavigationViews.Normalize(context.Preferences.NavigationView);
        var showsWorkbench = NavigationViews.ShowsWorkbench(navView);
        var showsAssistant = NavigationViews.ShowsAssistant(navView);
        var items = new List<GlobalSearchItem>();
        var priority = 0;

        if (showsAssistant)
        {
            items.Add(new GlobalSearchItem(
                Id: "action:new-chat",
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.NewChat",
                Title: HubStrings.Get("GroupNewSessionTip"),
                SecondaryText: null,
                ShortcutHint: PrimaryShortcut("N"),
                Keywords: ["new chat", "new session", "new conversation", "chat", "新建会话", "新建对话", "新聊天"],
                ShowWhenEmpty: true,
                BasePriority: priority++,
                Execute: context.StartNewConversation));

            items.Add(new GlobalSearchItem(
                Id: "action:open-folder",
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.Folder",
                Title: HubStrings.Get("GroupNewWorkspaceTip"),
                SecondaryText: null,
                ShortcutHint: PrimaryShortcut("O"),
                Keywords: ["open folder", "workspace", "directory", "打开文件夹", "添加工作区"],
                ShowWhenEmpty: true,
                BasePriority: priority++,
                Execute: context.PickWorkspaceFolder));
        }

        if (navView == NavigationViews.WorkbenchPlus)
        {
            items.Add(new GlobalSearchItem(
                Id: "action:add-from-projects",
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.Projects",
                Title: HubStrings.Get("GlobalSearchAddFromProjects"),
                SecondaryText: null,
                ShortcutHint: null,
                Keywords: ["add workspace", "project", "从项目添加", "工作区"],
                ShowWhenEmpty: true,
                BasePriority: priority++,
                Execute: context.OpenNewWorkspaceFromProjects));
        }

        if (showsAssistant)
        {
            items.Add(new GlobalSearchItem(
                Id: "action:clone-repo",
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.Branch",
                Title: HubStrings.Get("GlobalSearchCloneRepo"),
                SecondaryText: null,
                ShortcutHint: null,
                Keywords: ["clone", "git", "repository", "repo", "克隆", "仓库"],
                ShowWhenEmpty: false,
                BasePriority: priority++,
                Execute: context.OpenCloneRepository));
        }

        items.Add(new GlobalSearchItem(
            Id: "action:open-settings",
            Group: GlobalSearchGroupKind.Suggestions,
            Visual: GlobalSearchVisualKind.Icon,
            IconKey: "Hub.Icon.Settings",
            Title: HubStrings.Get("GlobalSearchOpenSettings"),
            SecondaryText: null,
            ShortcutHint: PrimaryShortcut(","),
            Keywords: ["settings", "preferences", "config", "设置", "偏好"],
            ShowWhenEmpty: true,
            BasePriority: priority++,
            Execute: () => context.OpenSettings(null, null)));

        items.Add(new GlobalSearchItem(
            Id: "action:toggle-theme",
            Group: GlobalSearchGroupKind.Suggestions,
            Visual: GlobalSearchVisualKind.Icon,
            IconKey: "Hub.Icon.Sun",
            Title: HubStrings.Get(context.IsDarkTheme
                ? "GlobalSearchSwitchLightTheme"
                : "GlobalSearchSwitchDarkTheme"),
            SecondaryText: null,
            ShortcutHint: null,
            Keywords: ["theme", "dark", "light", "appearance", "toggle theme", "主题", "浅色", "深色", "外观"],
            ShowWhenEmpty: true,
            BasePriority: priority++,
            Execute: context.ToggleTheme));

        items.Add(new GlobalSearchItem(
            Id: "action:toggle-sidebar",
            Group: GlobalSearchGroupKind.Suggestions,
            Visual: GlobalSearchVisualKind.Icon,
            IconKey: "Hub.Icon.Panel",
            Title: HubStrings.Get("GlobalSearchToggleSidebar"),
            SecondaryText: null,
            ShortcutHint: null,
            Keywords: ["sidebar", "panel", "drawer", "侧栏", "收起", "展开"],
            ShowWhenEmpty: false,
            BasePriority: priority++,
            Execute: context.ToggleSidebar));

        if (context.CanToggleInspector)
        {
            items.Add(new GlobalSearchItem(
                Id: "action:toggle-inspector",
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: "Hub.Icon.PanelRight",
                Title: HubStrings.Get("GlobalSearchToggleInspector"),
                SecondaryText: null,
                ShortcutHint: null,
                Keywords: ["inspector", "changes", "plan", "diff", "files", "检查器", "文件", "变更", "计划"],
                ShowWhenEmpty: true,
                BasePriority: priority++,
                Execute: context.ToggleInspector));
        }

        items.Add(new GlobalSearchItem(
            Id: "action:check-updates",
            Group: GlobalSearchGroupKind.Suggestions,
            Visual: GlobalSearchVisualKind.Icon,
            IconKey: "Hub.Icon.Refresh",
            Title: HubStrings.Get("CheckForUpdates"),
            SecondaryText: null,
            ShortcutHint: null,
            Keywords: ["update", "check for updates", "version", "更新", "检查更新"],
            ShowWhenEmpty: false,
            BasePriority: priority++,
            Execute: context.CheckForUpdates));

        if (showsWorkbench)
        {
            AddPageNavigation("Projects", "Projects", "Hub.Icon.Projects", ["projects", "项目"]);
            AddPageNavigation("Installs", "Installs", "Hub.Icon.Installs", ["engines", "installs", "引擎", "安装"]);
            AddPageNavigation("Toolchains", "Toolchains", "Hub.Icon.Toolchains", ["toolchains", "sdk", "ndk", "cmake", "工具链"]);
        }

        if (showsAssistant)
        {
            AddPageNavigation("Assistant", "Assistant", "Hub.Icon.Assistant", ["assistant", "ai", "chat", "助手", "对话"]);
        }

        return items;

        void AddPageNavigation(string pageKey, string titleKey, string iconKey, string[] aliases)
        {
            if (string.Equals(context.CurrentPageKey, pageKey, StringComparison.Ordinal)) return;
            var pageName = HubStrings.Get(titleKey);
            items.Add(new GlobalSearchItem(
                Id: "action:page:" + pageKey,
                Group: GlobalSearchGroupKind.Suggestions,
                Visual: GlobalSearchVisualKind.Icon,
                IconKey: iconKey,
                Title: string.Format(CultureInfo.CurrentCulture, HubStrings.Get("GlobalSearchOpenPageFormat"), pageName),
                SecondaryText: null,
                ShortcutHint: null,
                Keywords: [pageName, HubTexts.Get(titleKey, "en-US"), HubTexts.Get(titleKey, "zh-CN"), .. aliases],
                ShowWhenEmpty: false,
                BasePriority: priority++,
                Execute: () => context.NavigateToPage(pageKey)));
        }
    }

    private static List<GlobalSearchItem> FilterAndRank(List<GlobalSearchItem> source, string[] tokens, int limit)
    {
        if (tokens.Length == 0)
        {
            return source
                .Where(item => item.ShowWhenEmpty)
                .OrderBy(item => item.BasePriority)
                .Take(limit)
                .ToList();
        }

        var scored = new List<(GlobalSearchItem Item, int Score)>();
        foreach (var item in source)
        {
            var score = ScoreItem(item, tokens);
            if (score > 0) scored.Add((item, score));
        }

        return scored
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Item.BasePriority)
            .Take(limit)
            .Select(entry => entry.Item)
            .ToList();
    }

    private static int ScoreItem(GlobalSearchItem item, string[] tokens)
    {
        var total = 0;
        foreach (var token in tokens)
        {
            var tokenScore = ScoreToken(item, token);
            if (tokenScore == 0) return 0;
            total += tokenScore;
        }

        return total;
    }

    private static int ScoreToken(GlobalSearchItem item, string token)
    {
        if (item.Title.StartsWith(token, StringComparison.CurrentCultureIgnoreCase)) return 100;
        if (ContainsWordBoundary(item.Title, token)) return 85;
        if (item.Title.Contains(token, StringComparison.CurrentCultureIgnoreCase)) return 70;
        if (item.SecondaryText is { Length: > 0 } secondary
            && secondary.Contains(token, StringComparison.CurrentCultureIgnoreCase))
        {
            return 45;
        }

        foreach (var keyword in item.Keywords)
        {
            if (string.IsNullOrEmpty(keyword)) continue;
            if (keyword.StartsWith(token, StringComparison.CurrentCultureIgnoreCase)) return 55;
            if (keyword.Contains(token, StringComparison.CurrentCultureIgnoreCase)) return 35;
        }

        return 0;
    }

    private static bool ContainsWordBoundary(string text, string token)
    {
        var index = text.IndexOf(token, StringComparison.CurrentCultureIgnoreCase);
        while (index >= 0)
        {
            if (index == 0 || !char.IsLetterOrDigit(text[index - 1])) return true;
            index = text.IndexOf(token, index + 1, StringComparison.CurrentCultureIgnoreCase);
        }

        return false;
    }

    private static string CompactPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.OrdinalIgnoreCase))
        {
            var rest = path[home.Length..];
            if (rest.Length == 0 || rest[0] == Path.DirectorySeparatorChar || rest[0] == Path.AltDirectorySeparatorChar)
            {
                return "~" + rest;
            }
        }

        return path;
    }
}
