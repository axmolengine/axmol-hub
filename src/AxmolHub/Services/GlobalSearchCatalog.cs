using System.Globalization;
using AxmolHub.Core;

namespace AxmolHub;

internal enum GlobalSearchGroupKind
{
    Chats,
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
    Action Execute);

internal sealed record GlobalSearchGroup(
    GlobalSearchGroupKind Kind,
    string Label,
    IReadOnlyList<GlobalSearchItem> Items);

/// <summary>
/// Builds and ranks results for the shell-wide command palette and search overlay.
/// Keeps matching pure and memory-only (no transcript disk reads) so keystrokes stay instant.
/// </summary>
internal static class GlobalSearchCatalog
{
    private const int EmptyQueryChatLimit = 6;
    private const int FilteredChatLimit = 30;
    private const int FilteredSettingsLimit = 16;
    private const int FilteredWorkspacesLimit = 16;
    private const int FilteredSuggestionsLimit = 16;

    internal sealed record Context(
        ChatWorkspace Chat,
        HubWorkspace Workspace,
        HubPreferences Preferences,
        string CurrentPageKey,
        bool IsDarkTheme,
        bool CanToggleInspector,
        Action<string> OpenConversation,
        Action<string> OpenArchivedConversation,
        Action<string> OpenWorkspaceFolder,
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
        bool MacOsOnly = false);

    private static readonly SettingSpec[] SettingSpecs =
    [
        new("setting:appearance", "appearance", "SettingsCatAppearance", "SettingsCatAppearance", null, "Hub.Icon.Contrast",
            ["appearance", "language", "theme", "外观", "语言", "主题"]),
        new("setting:language", "appearance", "SettingsCatAppearance", "Language", "LanguagePicker", "Hub.Icon.Globe",
            ["language", "locale", "i18n", "english", "chinese", "语言", "中文", "英文"]),
        new("setting:theme", "appearance", "SettingsCatAppearance", "Appearance", "ThemePicker", "Hub.Icon.Sun",
            ["theme", "dark", "light", "system", "appearance", "color", "主题", "深色", "浅色", "外观"]),
        new("setting:thinking", "appearance", "SettingsCatAppearance", "ShowThinking", "ShowThinkingCheck", "Hub.Icon.Assistant",
            ["thinking", "reasoning", "thought", "chat display", "思考", "推理", "过程"]),

        new("setting:providers", "providers", "ModelProviders", "ModelProviders", "AddProviderButton", "Hub.Icon.Assistant",
            ["provider", "model", "api", "key", "endpoint", "openai", "claude", "anthropic", "gemini", "deepseek", "copilot", "oauth", "模型", "提供商", "密钥", "接口"]),

        new("setting:permission", "permission", "ToolPermission", "ToolPermission", "ToolApprovalPicker", "Hub.Icon.PermissionAsk",
            ["permission", "tool", "approval", "safety", "权限", "工具", "审批"]),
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
        new("setting:questions", "permission", "ToolPermission", "AllowAssistantQuestions", "AskQuestionsCheck", "Hub.Icon.ChatModeAsk",
            ["question", "ask", "clarify", "提问", "询问"]),
        new("setting:web-fetch", "permission", "ToolPermission", "AllowWebFetch", "WebFetchCheck", "Hub.Icon.Globe",
            ["web", "fetch", "url", "http", "network", "网页", "抓取", "联网"]),
        new("setting:web-search", "permission", "ToolPermission", "AllowWebSearch", "WebSearchCheck", "Hub.Icon.Search",
            ["web", "search", "duckduckgo", "internet", "联网", "搜索"]),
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
            ["update", "version", "channel", "stable", "preview", "upgrade", "更新", "版本", "通道"]),
        new("setting:auto-download", "updates", "Updates", "AutoDownloadUpdates", "AutoDownloadCheck", "Hub.Icon.ArrowDown",
            ["auto", "download", "update", "自动下载", "更新"]),

        new("setting:editors", "editors", "Editors", "Editors", "EditorPicker", "Hub.Icon.Edit",
            ["editor", "ide", "vscode", "vs code", "cursor", "rider", "visual studio", "编辑器", "代码编辑器"]),
    ];

    internal static string PrimaryShortcut(string key)
        => OperatingSystem.IsMacOS() ? "⌘" + key : "Ctrl+" + key;

    internal static IReadOnlyList<GlobalSearchGroup> Query(Context context, string rawQuery)
    {
        var query = (rawQuery ?? "").Trim();
        var tokens = query.Length == 0
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var groups = new List<GlobalSearchGroup>(4);

        var chats = FilterAndRank(BuildChatItems(context, includeArchived: tokens.Length > 0), tokens,
            tokens.Length == 0 ? EmptyQueryChatLimit : FilteredChatLimit);
        if (chats.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Chats,
                HubStrings.Get("GlobalSearchGroupChats"),
                chats));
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

            return groups;
        }

        var settings = FilterAndRank(BuildSettingItems(context), tokens, FilteredSettingsLimit);
        if (settings.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Settings,
                HubStrings.Get("GlobalSearchGroupSettings"),
                settings));
        }

        var workspaces = FilterAndRank(BuildWorkspaceItems(context), tokens, FilteredWorkspacesLimit);
        if (workspaces.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Workspaces,
                HubStrings.Get("GlobalSearchGroupWorkspaces"),
                workspaces));
        }

        var filteredSuggestions = FilterAndRank(BuildSuggestionItems(context), tokens, FilteredSuggestionsLimit);
        if (filteredSuggestions.Count > 0)
        {
            groups.Add(new GlobalSearchGroup(
                GlobalSearchGroupKind.Suggestions,
                HubStrings.Get("GlobalSearchGroupSuggestions"),
                filteredSuggestions));
        }

        return groups;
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

    private static List<GlobalSearchItem> BuildSettingItems(Context context)
    {
        var items = new List<GlobalSearchItem>(SettingSpecs.Length);
        var isMac = OperatingSystem.IsMacOS();
        var priority = 0;

        foreach (var spec in SettingSpecs)
        {
            if (spec.MacOsOnly && !isMac) continue;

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
                ShowWhenEmpty: false,
                BasePriority: priority++,
                Execute: () => context.OpenSettings(category, target)));
        }

        return items;
    }

    private static List<GlobalSearchItem> BuildWorkspaceItems(Context context)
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
                ShowWhenEmpty: false,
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
                ShowWhenEmpty: false,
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
                Title: HubStrings.Get("NewConversation"),
                SecondaryText: null,
                ShortcutHint: PrimaryShortcut("N"),
                Keywords: ["new chat", "new conversation", "chat", "新建对话", "新聊天", "新建会话"],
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
