using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace AxmolHub;

/// <summary>
/// The conversation-history section of the shell sidebar. It used to live inside <see cref="ChatPanel"/>
/// as a fixed 250px rail; moving it into the shell makes the conversation list a child of the
/// "AI 助手" navigation item (visible only while the assistant page is shown) and lets the whole
/// sidebar collapse.
///
/// Owns: the grouped conversation rows and their rename/pin/archive/delete flyout, and the workspace groups
/// those rows are sorted into — each group with its own fold and actions menu; the Workspace heading offers a
/// unified ＋ menu to add a workspace. Search lives in the shell's global search overlay rather than inline here.
///
/// <para>The list is grouped by the directory a session works in rather than by when it last moved: several
/// chats about one project are one job, and a sidebar that splits them across "today" and "older" shows a
/// pile of messages instead of the work. Sessions with no directory land in one plain-chats bucket at the
/// bottom; archived sessions move out of the sidebar into Settings → Archived sessions.</para>
///
/// <para>A group is a place somebody named, not a count of the chats inside it. A workspace that runs out of
/// sessions keeps its header and says so in one muted line, because the ＋ that starts the next chat and the ⋯ that
/// repairs a moved directory both live on that header — hiding the group would hide the only ways back. An empty
/// session is the other half of the same rule: it is not a conversation, so it no longer buys itself a row.</para>
/// </summary>
public partial class ChatSidebar : UserControl
{
    private readonly ChatWorkspace _chat;
    private readonly PreferencesStore _preferencesStore;
    private readonly HubPreferences _preferences;

    /// <summary>Which sessions were answering the last time this list was painted. See
    /// <see cref="RefreshRunDots"/>.</summary>
    private string _runsSignature = "";

    /// <summary>
    /// Thinking glyphs dropped off the tree by a rebuild. Kept only while one of them is still ticking: a detached
    /// control's <c>IsVisible</c> is still true, so a glyph whose clock was not stood down before its row was torn
    /// away would tick forever on a control nothing holds on screen — invisible in every screenshot, and the one
    /// leak this list can produce. Pruned to the ticking ones after every rebuild, so a healthy list is always
    /// empty here and a broken one grows.
    /// </summary>
    private readonly List<ActivityGlyph> _droppedGlyphs = [];
    private List<SidebarRow> _sidebarRows = [];
    private bool _layoutPendingForCheck;

    /// <summary>
    /// Where a refusal lands. Re-pointing a workspace can fail on a fact about the disk — the folder the user
    /// typed is not there — and the bottom strip is where the shell says such a thing without interrupting with
    /// a card. Left unsettable because a sidebar built without a shell still has to work.
    /// </summary>
    internal Action<UserFeedback>? StatusReporter { get; init; }
    internal Action<string>? FindRequested { get; init; }
    internal Action? OpenFolderRequested { get; init; }
    internal Action? CloneRepositoryRequested { get; init; }
    internal Action? WorkspaceProjectsRequested { get; set; }

    /// <summary>
    /// Where a text copy lands, when a check wants it. <see cref="CopySidebarTextAsync"/> writes the real clipboard
    /// unless this is set, so the suite can drive the menu item's own click handler — which is the only way to catch a
    /// row menu built in a loop that handed every row the same id — without throwing away what the person last copied.
    /// </summary>
    internal Func<string, System.Threading.Tasks.Task>? TestClipboardWriter { get; set; }

    public ChatSidebar()
    {
        _chat = null!;
        _preferencesStore = null!;
        _preferences = new HubPreferences();
        InitializeComponent();
    }

    public ChatSidebar(
        ChatWorkspace chat,
        PreferencesStore preferencesStore,
        HubPreferences preferences,
        Action<UserFeedback>? statusReporter = null,
        Action? openFolderRequested = null,
        Action? cloneRepositoryRequested = null,
        Action? workspaceProjectsRequested = null)
    {
        _chat = chat;
        _preferencesStore = preferencesStore;
        _preferences = preferences;
        StatusReporter = statusReporter;
        OpenFolderRequested = openFolderRequested;
        CloneRepositoryRequested = cloneRepositoryRequested;
        WorkspaceProjectsRequested = workspaceProjectsRequested;
        InitializeComponent();

        ConversationList.ItemTemplate = new FuncDataTemplate<SidebarRow>(
            (row, _) => row is null ? new Border() : BuildSidebarRow(row),
            supportsRecycling: false);
        ConversationList.ContainerClearing += (_, e) => StandDownGlyphs(e.Container);
        ConversationList.LayoutUpdated += (_, _) => _layoutPendingForCheck = false;
        ConversationScrollViewer.SizeChanged += (_, _) => UpdateIdleScrollThumb();
        ConversationScrollViewer.ScrollChanged += (_, _) => UpdateIdleScrollThumb();
        _chat.Changed += Reload;
        _chat.RunsChanged += _ => RefreshRunDots();

        Reload();
    }

    /// <summary>Re-reads everything after a <see cref="ChatWorkspace.Changed"/> notification.</summary>
    public void Reload()
    {
        if (_chat is null) return;
        RefreshConversationList();
    }

    internal void StartNewConversationFromNavigation() => _chat.StartOrOpenEmptyConversation();

    // ───────────────────────── Session list ─────────────────────────

    /// <summary>
    /// Repaints only when the set of running sessions actually changed. A run flips at start and finish, never
    /// per chunk, and rebuilding a list whose dots are identical is how a reload and a change event end up
    /// chasing each other. A queued wake is part of the signature for the same reason: it is a dot on a row.
    /// </summary>
    private void RefreshRunDots()
    {
        var conversations = _chat.Conversations;
        if (RunSignature(conversations) == _runsSignature) return;
        RefreshConversationList(conversations);
    }

    private string RunSignature(IReadOnlyList<ConversationSummary>? conversations = null)
        => string.Join(",", (conversations ?? _chat.Conversations)
            .Where(summary => _chat.IsRunning(summary.Id) || _chat.IsWakeQueued(summary.Id))
            .Select(summary => summary.Id + ":" + (_chat.IsRunning(summary.Id) ? "running" : "queued")));

    /// <summary>
    /// One group of the list. <c>WorkspaceRoot</c> is the directory the group is made of, and the only thing that
    /// can be acted on: <see cref="SessionGroupKey.Recent"/> and <see cref="SessionGroupKey.Workspaces"/> are
    /// buckets of no directory or a heading over other groups, so they get no path to edit. <c>Depth</c> is how far
    /// the header and its rows sit in from the edge. <c>Registered</c> says the group exists because somebody named
    /// the directory, not because a session is in it — which is the difference between an empty bucket that means
    /// 「暂无会话」 and one that means nothing to show.
    /// </summary>
    private sealed record SessionBucket(
        string Key,
        string Label,
        string? WorkspaceRoot,
        ConversationSummary[] Sessions,
        int Depth = 0,
        bool Registered = false);

    private abstract record SidebarRow;
    private sealed record GroupHeaderRow(SessionBucket Bucket, ConversationSummary[]? CollapsedScope) : SidebarRow;
    private sealed record SessionItemRow(ConversationSummary Summary, string? ActiveId, int Depth, string GroupKey) : SidebarRow;
    private sealed record EmptyGroupRow(SessionBucket Bucket) : SidebarRow;
    private sealed record EmptyListRow(string Message) : SidebarRow;

    private Control BuildSidebarRow(SidebarRow row) => row switch
    {
        GroupHeaderRow header => BuildGroupHeader(header.Bucket, header.CollapsedScope),
        SessionItemRow session => BuildSessionRow(session.Summary, session.ActiveId, session.Depth),
        EmptyGroupRow emptyGroup => BuildEmptyGroupNotice(emptyGroup.Bucket),
        EmptyListRow emptyList => BuildEmptyListNotice(emptyList.Message),
        _ => new Border(),
    };

    private static TextBlock BuildEmptyListNotice(string message) => new()
    {
        Text = message,
        Classes = { "muted" },
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12, 6, 12, 8),
    };

    private void StandDownGlyphs(Control root)
    {
        // Stand down every thinking glyph before its row is torn away or recycled off-screen. A detached control
        // keeps IsVisible == true, so the glyph's own clock guard would never see the row leave and would tick
        // forever on a control nothing is looking at. ApplyPhase is the glyph's own public way to end motion
        // (it hides and stops the clock in the same call), so the sidebar does not reach into the glyph to do
        // this — the animation stays exactly what the transcript uses.
        var dropped = root.GetLogicalDescendants().OfType<ActivityGlyph>()
            .Concat(root.GetVisualDescendants().OfType<ActivityGlyph>())
            .Distinct()
            .ToList();
        if (dropped.Count == 0) return;
        _droppedGlyphs.AddRange(dropped);
        foreach (var glyph in dropped) glyph.ApplyPhase(ActivityPhase.ShowingText);
        _droppedGlyphs.RemoveAll(glyph => !glyph.IsTicking);
    }

    private void RefreshConversationList(IReadOnlyList<ConversationSummary>? conversations = null)
    {
        if (_chat is null) return;
        conversations ??= _chat.Conversations;
        _runsSignature = RunSignature(conversations);
        var activeId = _chat.ActiveConversation?.Id;
        // Spawned child sessions stay out of the left sidebar and are surfaced in the parent's Subagents panel.
        // Archived sessions live under Settings -> Archived sessions so the sidebar stays focused on active work.
        var live = conversations.Where(summary => summary.SpawnedBy is null).ToArray();

        StandDownGlyphs(ConversationList);

        var rows = new List<SidebarRow>();

        // The workspace groups hang under one heading, and the plain chats are its sibling rather than a bucket
        // among them: "is this row about a project or just a chat" is the first thing the list answers, and it
        // answers it by shape rather than by making a folder name readable in small type. Within a group the order is
        // the store's own — pinned rows stay at the front, then most recently engaged (a person acting or a run
        // ending, never mid-run model/tool writes, so parallel answers do not reshuffle the list) — and grouping a
        // list that is already sorted keeps that order without sorting twice. A pinned session pulls its own
        // workspace to the front of the heading, which is all pinning can mean now there is no separate list for it.
        var workspaces = WorkspaceBuckets(live);
        rows.Add(new GroupHeaderRow(
            new SessionBucket(SessionGroupKey.Workspaces, HubStrings.Get("GroupWorkspaces"), null, []),
            workspaces.SelectMany(bucket => bucket.Sessions).ToArray()));
        if (workspaces.Count > 0)
        {
            // Folding the heading takes the groups with it: they are what it is a heading over, and a folded
            // section that still lists its contents is not folded.
            if (!IsGroupCollapsed(SessionGroupKey.Workspaces))
            {
                foreach (var bucket in workspaces) AddGroup(bucket, activeId);
            }
        }

        AddGroup(new SessionBucket(SessionGroupKey.Recent, HubStrings.Get("GroupChats"), null,
            [.. live.Where(summary => string.IsNullOrWhiteSpace(summary.WorkspaceRoot))]), activeId);

        void AddGroup(SessionBucket bucket, string? openId)
        {
            // A workspace the user named keeps its group with nothing in it; every other bucket is a reading of the
            // sessions that fill it, and an empty reading has nothing to show.
            if (bucket.Sessions.Length == 0 && !bucket.Registered) return;
            rows.Add(new GroupHeaderRow(bucket, bucket.Sessions));
            // Collapsed means the rows are omitted from the flat source completely. Hiding them with IsVisible would
            // leave their height in the scroll extent and a folded sidebar that still scrolls like an open one — and
            // every accessor that counts rows would be counting a lie. The placeholder goes with them for the same
            // reason: a folded group shows neither.
            if (IsGroupCollapsed(bucket.Key)) return;
            if (bucket.Sessions.Length == 0)
            {
                rows.Add(new EmptyGroupRow(bucket));
                return;
            }

            foreach (var summary in bucket.Sessions)
            {
                rows.Add(new SessionItemRow(summary, openId, bucket.Depth, bucket.Key));
            }
        }

        // Nothing anywhere to look at: no group is painted, and no workspace section is folded away hiding one.
        // Every group already says what it holds, so this sentence must not appear beside one — and a fold is not
        // the same as emptiness, which is why the workspace list is part of the test and not only the live session
        // list (a group exists here only with a session in it or a designation behind it).
        if (live.Length == 0 && workspaces.Count == 0)
        {
            rows.Add(new EmptyListRow(HubStrings.Get("NoConversations")));
        }

        _sidebarRows = rows;
        _layoutPendingForCheck = true;
        ConversationList.ItemsSource = rows;
    }

    private void UpdateIdleScrollThumb()
    {
        IdleScrollThumb.IsVisible = ConversationScrollViewer.Bounds.Height > 1
                                    && !ListIsScrollable;
    }

    /// <summary>
    /// The live sessions split by the directory they work in, in the order they first appear in the list — so a
    /// group is placed by its most recent session rather than by an alphabet that nobody chose. Two spellings of
    /// one directory are one bucket (<see cref="WorkspacePaths.CanonicalRoot"/>), which is the whole reason the
    /// key is a key and not the path itself.
    ///
    /// <para>A designated workspace with no sessions left joins the list after every group that has work in it,
    /// newest designation first: it cannot be placed by recency (nothing has happened there) and it must never
    /// outrank a directory that is busy.</para>
    /// </summary>
    private List<SessionBucket> WorkspaceBuckets(ConversationSummary[] live)
    {
        // The order the groups are painted in, and where each one's members are. Collected in one pass and read
        // back in the second, so a group's <i>reason for existing</i> (a session named the directory, or somebody
        // designated it) is a separate fact from the members it happens to have — conflating them is how a
        // designation with no sessions behind it reaches for a bucket that was never filled.
        var order = new List<(string Key, string Label, string? Root, bool Registered)>();
        var byKey = new Dictionary<string, List<ConversationSummary>>(StringComparer.Ordinal);
        foreach (var summary in live.Where(s => !string.IsNullOrWhiteSpace(s.WorkspaceRoot)))
        {
            var key = SessionGroupKey.Workspace(summary.WorkspaceRoot);
            if (key is null) continue;
            if (!byKey.TryGetValue(key, out var members))
            {
                members = byKey[key] = [];
                order.Add((key, SessionGroupKey.LabelFor(summary.WorkspaceRoot), summary.WorkspaceRoot, false));
            }

            members.Add(summary);
        }

        foreach (var root in Enumerable.Reverse(_chat.Workspaces))
        {
            var key = SessionGroupKey.Workspace(root);
            if (key is null || byKey.ContainsKey(key)) continue;
            order.Add((key, SessionGroupKey.LabelFor(root), root, Registered: true));
        }

        return [.. order.Select(entry => new SessionBucket(entry.Key, entry.Label, entry.Root,
            byKey.TryGetValue(entry.Key, out var members) ? [.. members] : [], Depth: 1, entry.Registered))];
    }

    /// <summary>
    /// The single line a workspace with no sessions shows under its header. A text block rather than a row, because
    /// it is the group's state and not something to open: the list's counters read rows, menus and titles off the
    /// elements that carry them, and an empty group has to say so without any of them learning a new meaning.
    /// </summary>
    private static TextBlock BuildEmptyGroupNotice(SessionBucket bucket) => new()
    {
        Text = HubStrings.Get("NoWorkspaceSessions"),
        Classes = { "session-empty" },
        TextWrapping = TextWrapping.Wrap,
        // Aligns directly beneath the workspace header label (depth * 10 + 10 toggle margin + 2 frame + 10 arrow + 8 gap).
        Margin = new Thickness(bucket.Depth * 10 + 30, 1, 16, 5),
    };

    /// <summary>
    /// A group's own line: the fold on the left, then ⋯ and ＋ on the right — creating is the more common act of
    /// the two, so it takes the outer edge. Nothing else: the count is left off, because a group is as big as the
    /// rows under it and the rows are one scroll away. When collapsed, a quiet dot beside the label surfaces any
    /// hidden pending approval or active run so folded groups never hide blocked work.
    ///
    /// <para>The header is a <see cref="ToggleButton"/> wearing the shell's expander-header theme rather than a
    /// styled default one: the default paints a checked toggle with a solid accent plate, which turns a quiet row
    /// label into a block of colour, and that is decided by style precedence rather than by any line here. The
    /// theme also owns the arrow, which is what makes the fold readable as a state rather than as a guess.</para>
    /// </summary>
    private Control BuildGroupHeader(SessionBucket bucket, IEnumerable<ConversationSummary>? collapsedScope = null)
    {
        var collapsed = IsGroupCollapsed(bucket.Key);
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            Background = Brushes.Transparent,
            // One indent step per level, so the heading and the groups under it are one shape rather than a
            // list of names that happen to be related.
            Margin = new Thickness(bucket.Depth * 10, bucket.Depth == 0 ? 6 : 4, 0, 4),
        };
        row.Classes.Add("group-row");
        // Named workspace rows use this plate to keep their labels and actions visually tied.
        var plate = new Border { Classes = { "group-plate" }, IsHitTestVisible = false };
        Grid.SetColumnSpan(plate, 3);
        row.Children.Add(plate);
        if (bucket.WorkspaceRoot is { Length: > 0 })
        {
            row.Classes.Add("workspace-row");
        }

        var label = new TextBlock
        {
            Text = bucket.Label,
            Classes = { "group-header" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Control headerContent = label;
        if (collapsed && collapsedScope is not null)
        {
            var hasApproval = false;
            var hasRunning = false;
            foreach (var session in collapsedScope)
            {
                if (session.PendingApprovals > 0) { hasApproval = true; break; }
                if (_chat.IsRunning(session.Id)) hasRunning = true;
            }
            if (hasApproval || hasRunning)
            {
                var headerDock = new DockPanel { LastChildFill = true };
                var dot = new Ellipse
                {
                    Name = hasApproval ? "CollapsedApprovalDot" : "CollapsedRunningDot",
                    Width = 6,
                    Height = 6,
                    Margin = new Thickness(6, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                dot.Bind(Shape.FillProperty, new DynamicResourceExtension(hasApproval ? "Hub.AlertDot" : "Hub.Accent"));
                ToolTip.SetTip(dot, HubStrings.Get(hasApproval
                    ? "CollapsedPendingApprovalsTip"
                    : "CollapsedRunningSessionsTip"));
                DockPanel.SetDock(dot, Dock.Right);
                headerDock.Children.Add(dot);
                headerDock.Children.Add(label);
                headerContent = headerDock;
            }
        }

        var toggle = new ToggleButton
        {
            Content = headerContent,
            Classes = { "group-toggle" },
            Theme = HubExpanderHeaderTheme,
            // Inset inside the row's hover plate so the chevron centers beneath the assistant nav icon
            // instead of protruding to its left, while the hover plate stays flush with the nav item above.
            Margin = new Thickness(10, 0, 0, 0),
            IsChecked = !collapsed,
            Tag = bucket.Key,
        };
        // Workspace rows carry the full directory path across the whole toggle rather than only on the text block,
        // so hovering anywhere on the row shows a consistent tooltip.
        ToolTip.SetTip(toggle, bucket.WorkspaceRoot is { Length: > 0 } root
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ChatWorkspaceChipHintFormat"), root)
            : HubStrings.Get("ToggleGroup"));
        toggle.IsCheckedChanged += (_, _) =>
        {
            var nowCollapsed = toggle.IsChecked != true;
            if (nowCollapsed == IsGroupCollapsed(bucket.Key)) return;
            // Folding is view state, so it repaints directly rather than through ChatWorkspace.Changed: a session
            // list rebuilt from scratch is exactly the loop the change event and Reload would form.
            SetGroupCollapsed(bucket.Key, nowCollapsed);
            RefreshConversationList();
        };
        row.Children.Add(toggle);

        if (bucket.WorkspaceRoot is { Length: > 0 })
        {
            Func<MenuFlyout> buildMenu = () => BuildGroupMenu(bucket);
            var menuButton = new Button
            {
                Content = HubActionIcon.More(),
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 4, 0),
                Classes = { "sidebar-action" },
                // Held as a lazy factory on the button so off-screen / unclicked rows never allocate MenuItems,
                // while checks can still resolve and drive the exact flyout.
                Tag = buildMenu,
            };
            menuButton.Classes.Add("group-menu");
            ToolTip.SetTip(menuButton, HubStrings.Get("WorkspaceActions"));
            menuButton.Click += (_, _) => ShowSidebarMenu(menuButton, buildMenu(), row);
            Grid.SetColumn(menuButton, 1);
            row.Children.Add(menuButton);
        }

        // A named workspace group starts a session there. The Workspace heading has no directory of its own, so
        // its ＋ offers every way to add a workspace in one place; the plain-chat group stays directory-free.
        var hasWorkspaceAddMenu = bucket.Key == SessionGroupKey.Workspaces && WorkspaceAddActionCount() > 1;
        string? newTip = bucket.Key switch
        {
            SessionGroupKey.Workspaces => hasWorkspaceAddMenu
                ? "GroupAddWorkspaceTip"
                : "GroupNewWorkspaceTip",
            SessionGroupKey.Recent => "GroupNewChatTip",
            _ when bucket.WorkspaceRoot is { Length: > 0 } => "GroupNewSessionTip",
            _ => null,
        };
        if (newTip is not null)
        {
            var newButton = new Button
            {
                Content = new Path
                {
                    Data = GeometryAt("Hub.Icon.Plus"),
                    Width = 12,
                    Height = 12,
                    Stretch = Stretch.Uniform,
                },
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 2, 0),
                Classes = { "sidebar-action" },
                Tag = bucket.Key,
            };
            // Its own class, and the assertions reach the button through it: group-menu is read as "this group's
            // menu titles" and session-menu as "this row has an actions menu", so a ＋ borrowing either would put a
            // button in front of a reader that was never meant to describe it — and leave the ＋ itself unfound.
            newButton.Classes.Add("group-new");
            if (bucket.Key is SessionGroupKey.Workspaces or SessionGroupKey.Recent)
                newButton.Classes.Add("root-new");
            ToolTip.SetTip(newButton, HubStrings.Get(newTip));
            if (bucket.Key == SessionGroupKey.Workspaces)
            {
                newButton.Name = "NewWorkspaceButton";
                if (hasWorkspaceAddMenu)
                {
                    Func<MenuFlyout> buildAddMenu = BuildWorkspaceAddMenu;
                    newButton.Tag = buildAddMenu;
                    newButton.Click += (_, _) => ShowSidebarMenu(newButton, buildAddMenu());
                }
                else
                {
                    newButton.Click += (_, _) => OpenFolderRequested?.Invoke();
                }
            }
            // A group is named after the workspace of the sessions in it, so it can outlive the reason that workspace
            // was accepted: the folder can be gone, and it can have become an engine installation since. The ＋ goes
            // through the same door as the picker and gives the same verdict, rather than starting a session that
            // could read everything and write nothing.
            else if (bucket.WorkspaceRoot is { Length: > 0 } workspace)
                newButton.Click += (_, _) => StartWorkspaceConversation(workspace);
            else
                newButton.Click += (_, _) => _chat.StartOrOpenEmptyConversation();
            Grid.SetColumn(newButton, 2);
            row.Children.Add(newButton);
        }

        return row;
    }

    private int WorkspaceAddActionCount()
        => (OpenFolderRequested is not null ? 1 : 0)
           + (WorkspaceProjectsRequested is not null ? 1 : 0)
           + (CloneRepositoryRequested is not null ? 1 : 0);

    private MenuFlyout BuildWorkspaceAddMenu()
    {
        var menu = new RowMenuFlyout();
        foreach (var item in WorkspaceAddMenuItems()) menu.Items.Add(item);
        return menu;
    }

    private MenuFlyout BuildGroupMenu(SessionBucket bucket)
    {
        var menu = new RowMenuFlyout();
        foreach (var item in GroupMenuItems(bucket))
        {
            if (Equals(item.Tag, "reveal"))
                FileRevealMenu.Refresh(item, bucket.WorkspaceRoot, directory: true);
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>
    /// All ways to add a workspace, consolidated under the Workspace heading's ＋ so local folders, existing
    /// Axmol projects, and cloned repositories are discoverable from a single affordance.
    /// </summary>
    private List<MenuItem> WorkspaceAddMenuItems()
    {
        var items = new List<MenuItem>();
        if (OpenFolderRequested is not null)
        {
            var open = new MenuItem { Header = HubStrings.Get("GroupNewWorkspaceTip") };
            open.Click += (_, _) =>
            {
                CloseSidebarMenu();
                OpenFolderRequested.Invoke();
            };
            items.Add(open);
        }
        if (WorkspaceProjectsRequested is not null)
        {
            var projects = new MenuItem { Header = HubStrings.Get("WorkspaceFromProjects") };
            projects.Click += (_, _) =>
            {
                CloseSidebarMenu();
                WorkspaceProjectsRequested.Invoke();
            };
            items.Add(projects);
        }
        if (CloneRepositoryRequested is not null)
        {
            var clone = new MenuItem { Header = HubStrings.Get("WorkspaceCloneRepository") };
            clone.Click += (_, _) =>
            {
                CloseSidebarMenu();
                CloneRepositoryRequested.Invoke();
            };
            items.Add(clone);
        }
        return items;
    }

    private WorkspacePathVerdict? StartWorkspaceConversation(string path)
    {
        var (conversation, verdict) = _chat.StartOrOpenEmptyConversationInWorkspace(path);
        if (verdict is { } refusal)
        {
            ReportWorkspaceRejection(refusal, path);
            return refusal;
        }
        if (conversation is null)
            throw new InvalidOperationException("A validated workspace did not produce a conversation.");
        return null;
    }

    /// <summary>
    /// What a group's ⋯ offers. Only a named workspace directory has management actions of its own: reveal in file
    /// manager, copy or repair its path, and archive or remove.
    ///
    /// <para>Archive and remove are mutually exclusive: archiving a workspace with no sessions would confirm
    /// zero conversations, while removing one with active sessions would immediately regenerate the group from
    /// those sessions on the next repaint.</para>
    /// </summary>
    private List<MenuItem> GroupMenuItems(SessionBucket bucket)
    {
        var items = new List<MenuItem>();
        if (bucket.WorkspaceRoot is not { Length: > 0 } root) return items;

        items.Add(FileRevealMenu.Create(GetOwner, () => root, directory: true, beforeReveal: CloseSidebarMenu));

        var copy = new MenuItem { Header = HubStrings.Get("WorkspaceCopyPath") };
        copy.Click += (_, _) =>
        {
            CloseSidebarMenu();
            _ = CopySidebarTextAsync(root, "WorkspacePathCopied");
        };
        items.Add(copy);

        var edit = new MenuItem { Header = HubStrings.Get("EditWorkspacePath") };
        edit.Click += async (_, _) =>
        {
            CloseSidebarMenu();
            await EditWorkspacePathAsync(root);
        };
        items.Add(edit);

        if (bucket.Sessions.Length > 0)
        {
            var archive = new MenuItem { Header = HubStrings.Get("ArchiveWorkspace") };
            archive.Click += async (_, _) =>
            {
                CloseSidebarMenu();
                await ArchiveWorkspaceAsync(bucket);
            };
            items.Add(archive);
            return items;
        }

        var remove = new MenuItem { Header = HubStrings.Get("RemoveWorkspace") };
        remove.Click += (_, _) =>
        {
            CloseSidebarMenu();
            ForgetWorkspace(bucket, root);
        };
        items.Add(remove);
        return items;
    }

    /// <summary>
    /// Takes a finished-with workspace off the list. No confirmation: the one line it deletes is the designation,
    /// every conversation keeps its record, and pressing ＋ on that directory again (or pointing any session at it)
    /// brings the group straight back — which is the undo a dialog would only be in the way of.
    /// </summary>
    private void ForgetWorkspace(SessionBucket bucket, string root)
    {
        if (!_chat.ForgetWorkspace(root)) return;
        StatusReporter?.Invoke(UserFeedback.Success(string.Format(CultureInfo.CurrentCulture,
            HubStrings.Get("WorkspaceRemovedFormat"), bucket.Label), "workspace-changed"));
    }

    private MenuFlyout? _openSidebarMenu;

    private void CloseSidebarMenu() => _openSidebarMenu?.Hide();

    private void ShowSidebarMenu(Button button, MenuFlyout menu, Control? row = null)
    {
        CloseSidebarMenu();
        _openSidebarMenu = menu;

        // Keep the action's visual anchor even while the popup owns pointer and keyboard focus.
        // The add-workspace menu needs the same lifetime, but no latched hover state.
        row?.Classes.Add("menu-open");
        if (row is not null) button.Classes.Add("menu-open");
        menu.Closed += OnClosed;
        button.DetachedFromVisualTree += OnDetached;

        try { menu.ShowAt(button); }
        finally { if (!menu.IsOpen) Clear(); }

        void OnClosed(object? sender, EventArgs e) => Clear();

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            // A virtualized row may leave the tree while its menu is open.
            menu.Hide();
            Clear();
        }

        void Clear()
        {
            menu.Closed -= OnClosed;
            button.DetachedFromVisualTree -= OnDetached;
            row?.Classes.Remove("menu-open");
            button.Classes.Remove("menu-open");
            if (ReferenceEquals(_openSidebarMenu, menu)) _openSidebarMenu = null;
        }
    }

    /// <summary>
    /// Moves a workspace group to where its directory actually is. A typed path rather than a browse dialog: the
    /// folder moved, so the place to look it up is the user's own memory, and a picker could not name a directory
    /// that is still being copied in. The gate is <see cref="ChatWorkspace"/>'s, so a path accepted here is one
    /// the file tools will accept too.
    /// </summary>
    private async System.Threading.Tasks.Task EditWorkspacePathAsync(string currentRoot)
    {
        var typed = await PromptWindow.ShowAsync(GetOwner(), HubStrings.Get("EditWorkspacePathTitle"), currentRoot);
        if (typed is null) return;
        var (moved, verdict) = _chat.RepointWorkspace(currentRoot, typed);
        if (verdict is { } refusal)
        {
            ReportWorkspaceRejection(refusal, typed);
            return;
        }

        // A workspace with no sessions left has no conversations to count, so the strip says what changed instead
        // of reporting zero of them: the group's own path is what the person just corrected.
        StatusReporter?.Invoke(UserFeedback.Success(moved > 0
            ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("WorkspaceMovedFormat"),
                SessionGroupKey.LabelFor(typed), moved, typed)
            : string.Format(CultureInfo.CurrentCulture, HubStrings.Get("WorkspacePathUpdatedFormat"),
                SessionGroupKey.LabelFor(currentRoot), typed), "workspace-changed"));
    }

    private async System.Threading.Tasks.Task ArchiveWorkspaceAsync(SessionBucket bucket)
    {
        // Resolve the full workspace target set before confirming so a search filter cannot under-report
        // how many sessions will be archived, and execute against that exact batch after confirmation.
        var targetIds = _chat.WorkspaceArchiveTargetIds(bucket.WorkspaceRoot, archived: true);
        if (targetIds.Length == 0) return;
        var confirmation = await HubDialog.ShowAsync(GetOwner(),
            HubStrings.Get("ArchiveWorkspace"),
            string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ArchiveWorkspaceConfirmFormat"),
                bucket.Label, targetIds.Length),
            HubDialogButtons.YesNo);
        if (confirmation != HubDialogResult.Yes) return;
        var archived = _chat.ArchiveSessions(targetIds, archived: true);
        if (archived > 0)
        {
            StatusReporter?.Invoke(UserFeedback.Success(string.Format(CultureInfo.CurrentCulture,
                HubStrings.Get("WorkspaceArchivedFeedbackFormat"), bucket.Label, archived), "session-archived"));
        }
    }

    /// <summary>
    /// Refusals come back as a verdict, not as text: the sentences in <see cref="WorkspacePaths"/> are written
    /// for the model, and the sidebar has its own words for the same fact — the two the composer's chip already
    /// uses, so one failure reads the same wherever it happens.
    /// </summary>
    private void ReportWorkspaceRejection(WorkspacePathVerdict verdict, string path)
    {
        var message = MainWindow.WorkspaceRejectionMessage(verdict, path);
        StatusReporter?.Invoke(UserFeedback.Warning(message, "workspace-path"));
    }

    private static Geometry? GeometryAt(string key)
        => Application.Current?.TryGetResource(key, null, out var geometry) == true ? geometry as Geometry : null;

    /// <summary>
    /// The shell's expander-header theme, looked up once for every header in the list: a transparent frame, an
    /// arrow that turns with the state, and a label that brightens on hover. Reaching for the same theme the
    /// toolchains page's expander uses is what keeps a folded session group and a folded build log looking like
    /// one idea rather than two.
    /// </summary>
    private static ControlTheme? HubExpanderHeaderTheme { get; } = ThemeAt("HubExpanderHeader");

    /// <summary>
    /// With the active variant first, then without one: a resource that lives under a theme dictionary is
    /// invisible to a plain lookup, and a header that quietly falls back to the default template is exactly the
    /// failure this file's own plate assertion is written to catch — so the lookup should not be the thing that
    /// decides it.
    /// </summary>
    private static ControlTheme? ThemeAt(string key)
    {
        if (Application.Current is not { } app) return null;
        if (app.TryGetResource(key, app.ActualThemeVariant, out var themed) == true
            && themed is ControlTheme themedTheme) return themedTheme;
        return app.TryGetResource(key, null, out var plain) == true ? plain as ControlTheme : null;
    }

    private Border BuildSessionRow(ConversationSummary summary, string? activeId, int depth)
    {
        var title = summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation");
        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            // Aligns session titles directly under their parent group label while keeping a natural 12px pill inset.
            Margin = new Thickness(depth * 10 + 18, 0, 0, 2),
        };
        row.Classes.Add("session-row");
        row.Classes.Set("active", summary.Id == activeId);
        // The middle column is the status slot, and it is sized to the widest mark it can hold — the thinking
        // glyph's running dot needs room past the arc's ends — so every mark sits at the same x on every row and
        // nothing in this grid reflows when a state changes. The 30px trailing column aligns the ⋯ button center
        // vertically with the group header's ＋ and the assistant nav row's compose action.
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,30") };
        var label = new DockPanel { LastChildFill = true };
        var titleBlock = new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Keep the pin immediately before the title so its meaning is clear without consuming trailing space.
        if (summary.Pinned) label.Children.Add(BuildPinBadge());
        if (summary.MemberCount >= 2)
        {
            var countBadge = new TextBlock
            {
                Text = $"· {summary.MemberCount}",
                FontSize = 11,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            countBadge.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
            DockPanel.SetDock(countBadge, Dock.Right);
            label.Children.Add(countBadge);
        }
        label.Children.Add(titleBlock);
        var item = new Button
        {
            Content = label,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 4, 8, 4),
            Margin = new Thickness(0),
        };
        ToolTip.SetTip(item, summary.SpawnedTask is { Length: > 0 } task
            ? $"{title}\n{task}" : title);
        item.Classes.Add("session");
        if (summary.Id == activeId) item.Classes.Add("active");
        item.Tag = summary.Id;
        item.Click += (_, _) =>
        {
            if (_chat.TryOpenConversation(summary.Id).Status == ConversationOpenStatus.Corrupted)
            {
                StatusReporter?.Invoke(UserFeedback.Warning(
                    HubStrings.Get("ConversationLoadFailed"),
                    "open-conversation-corrupted"));
            }
        };
        var menuButton = new Button
        {
            Content = HubActionIcon.More(),
            Width = 30,
            Height = 30,
            Classes = { "sidebar-action" },
        };
        menuButton.Classes.Add("session-menu");
        ToolTip.SetTip(menuButton, HubStrings.Get("ConversationActions"));

        Func<MenuFlyout> buildMenu = () => BuildSessionMenu(summary, title);
        menuButton.Click += (_, _) => ShowSidebarMenu(menuButton, buildMenu(), row);
        menuButton.Tag = buildMenu;

        layout.Children.Add(item);
        // The status slot: at most one mark, always a child of this row's Grid and never of the session Button —
        // a mark nested in the button's content floats against the title and drifts with its length, which is how
        // the old shield badge lost its place. The order is the whole scheme: a decision owed outranks a reply
        // arriving, which outranks a session waiting for an answer slot; an idle row carries nothing at all.
        if (summary.PendingApprovals > 0) layout.Children.Add(BuildApprovalDot(summary));
        else if (_chat.IsRunning(summary.Id)) layout.Children.Add(BuildThinkingGlyph());
        else if (_chat.IsWakeQueued(summary.Id)) layout.Children.Add(BuildQueuedDot());
        else if (summary.SpawnedState is { } spawnedState)
            if (BuildSpawnStateGlyph(spawnedState) is { } spawnedGlyph) layout.Children.Add(spawnedGlyph);

        Grid.SetColumn(menuButton, 2);
        layout.Children.Add(menuButton);
        row.Child = layout;
        row.Tag = summary.Id;
        return row;
    }

    private MenuFlyout BuildSessionMenu(ConversationSummary summary, string title)
    {
        var menu = new RowMenuFlyout();

        var archiveItem = new MenuItem
        {
            Header = HubStrings.Get("ArchiveConversation"),
        };
        archiveItem.Click += (_, _) =>
        {
            if (_chat.SetArchived(summary.Id, true))
            {
                StatusReporter?.Invoke(UserFeedback.Success(
                    HubStrings.Get("ConversationArchivedFeedback"), "session-archived"));
            }
        };
        menu.Items.Add(archiveItem);

        var renameItem = new MenuItem { Header = HubStrings.Get("RenameConversation") };
        renameItem.Click += (_, _) => _ = RenameConversationAsync(summary.Id, title);
        menu.Items.Add(renameItem);

        var pinItem = new MenuItem
        {
            Header = HubStrings.Get(summary.Pinned ? "UnpinConversation" : "PinConversation"),
        };
        pinItem.Click += (_, _) => _chat.SetPinned(summary.Id, !summary.Pinned);
        menu.Items.Add(pinItem);

        if (FindRequested is { } find)
        {
            var findItem = new MenuItem { Header = HubStrings.Get("FindInConversation"),
                InputGesture = new KeyGesture(Key.F, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) };
            findItem.Click += (_, _) => find(summary.Id);
            menu.Items.Add(findItem);
        }

        var copyIdItem = new MenuItem { Header = HubStrings.Get("CopyConversationId") };
        copyIdItem.Click += (_, _) => _ = CopySidebarTextAsync(summary.Id, "ConversationIdCopied");
        menu.Items.Add(copyIdItem);

        var copyDeepLinkItem = new MenuItem { Header = HubStrings.Get("CopyConversationDeepLink") };
        copyDeepLinkItem.Click += (_, _) => _ = CopySidebarTextAsync(
            $"axmolhub://sessions/{Uri.EscapeDataString(summary.Id)}", "ConversationDeepLinkCopied");
        menu.Items.Add(copyDeepLinkItem);

        var copyFilePathItem = new MenuItem { Header = HubStrings.Get("CopyConversationFilePath") };
        copyFilePathItem.Click += (_, _) => _ = CopySidebarTextAsync(
            _chat.SessionFilePath(summary.Id), "ConversationFilePathCopied");
        menu.Items.Add(copyFilePathItem);

        var deleteItem = new MenuItem
        {
            Header = HubStrings.Get("DeleteConversation"),
        };
        deleteItem.Click += async (_, _) => await ConfirmDeleteConversationAsync(summary);
        menu.Items.Add(deleteItem);

        return menu;
    }

    private async System.Threading.Tasks.Task ConfirmDeleteConversationAsync(ConversationSummary summary)
    {
        if (_chat is null) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        var useRecycleBin = await DeleteConfirmation.ShowAsync(owner, HubStrings.Get("DeleteConversation"),
            summary.Title, null, HubStrings.Get("DeleteConversationPrompt"));
        if (useRecycleBin is null) return;
        try { await _chat.DeleteConversationAsync(summary.Id, useRecycleBin.Value); }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(owner, HubStrings.Get("DeleteConversation"),
                string.Format(HubStrings.Get("DeleteFailed"), ex.Message));
        }
    }

    /// <summary>Copies one row-specific value and reports success without interrupting the person who copied it.</summary>
    private async System.Threading.Tasks.Task CopySidebarTextAsync(string text, string copiedMessageKey)
    {
        try
        {
            if (TestClipboardWriter is { } writer)
            {
                await writer(text);
            }
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var item = new DataTransferItem();
                item.Set(DataFormat.Text, text);
                var data = new DataTransfer();
                data.Add(item);
                await clipboard.SetDataAsync(data);
            }
            else return;

            StatusReporter?.Invoke(UserFeedback.Success(HubStrings.Get(copiedMessageKey), copiedMessageKey));
        }
        catch (Exception)
        {
            // A clipboard that refuses — locked by another process or unavailable in a headless session — is not
            // worth an error dialog. The clicked row remains unchanged.
        }
    }

    /// <summary>A pin before the title marks a session held at the front of its group.</summary>
    private static Control BuildPinBadge()
    {
        var badge = new StackPanel
        {
            Name = "PinBadge",
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var glyph = new Path { Width = 10, Height = 10, Stretch = Stretch.Uniform };
        // A Geometry resource is theme-independent, so no variant is passed — the same lookup shape
        // MarkdownMessageRenderer uses for its success tick.
        glyph.Data = GeometryAt("Hub.Icon.Pin");
        glyph.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.Accent"));
        badge.Children.Add(glyph);
        return badge;
    }

    /// <summary>
    /// That a session owes somebody a decision — tool approval, a question the assistant asked, or a plan waiting
    /// for its verdict, which is the one thing all three share. It stays visible rather than waiting for a hover
    /// because a hidden actionable request is a blocked stream: the run is parked on this row until a person
    /// clicks. The row itself is still the only click target, so opening the session is how the question gets
    /// answered.
    ///
    /// A plain red dot rather than the shield badge it replaces: the badge lived inside the session button's
    /// content, so its place on the row drifted with the title's length and it could land anywhere the label
    /// ended. A dot in the status column is at the same x on every row whatever the title says. Red, not accent,
    /// because this is the one mark that is asking for something; the dot alone, never a number — a session parks
    /// on its first unanswered call and a newer message supersedes it, so what a row can owe is exactly one
    /// decision.
    /// </summary>
    private static Control BuildApprovalDot(ConversationSummary summary)
    {
        var dot = new Ellipse
        {
            Name = "ApprovalDot",
            Width = 6,
            Height = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dot.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.AlertDot"));
        ToolTip.SetTip(dot, string.Format(CultureInfo.CurrentCulture,
            HubStrings.Get("PendingApprovalsTip"), summary.PendingApprovals));
        Grid.SetColumn(dot, 1);
        return dot;
    }

    /// <summary>
    /// That a reply is arriving in this session whether or not anyone is looking at it, and it leaves with the run
    /// instead of waiting to be noticed. The transcript's own <see cref="ActivityGlyph"/> plays here unchanged —
    /// the same waiting arc, the same clock — so the sidebar and the conversation say "thinking" in one language;
    /// what differs is only the canvas it is drawn on. The status column is sized to the glyph rather than the
    /// glyph squeezed into the column: the running dot needs radius + its own radius of room at each end of the
    /// arc, and a mark that is clipped at its extremes reads as a broken mark.
    /// </summary>
    private Control BuildThinkingGlyph()
    {
        var glyph = new ActivityGlyph { Width = 16, Height = 12 };
        glyph.Bind(ActivityGlyph.TrackBrushProperty, new DynamicResourceExtension("Hub.Border"));
        glyph.Bind(ActivityGlyph.DotBrushProperty, new DynamicResourceExtension("Hub.Accent"));
        glyph.ApplyPhase(ActivityPhase.WaitingFirstToken);
        Grid.SetColumn(glyph, 1);
        return glyph;
    }

    /// <summary>
    /// That another session has already written to this one and nothing is being said yet. Hollow rather than
    /// filled: a second filled dot would read as two replies, and the difference is the whole point.
    /// </summary>
    private static Control BuildQueuedDot()
    {
        var queued = new Ellipse
        {
            Name = "QueuedWakeDot",
            Width = 6,
            Height = 6,
            StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        queued.Bind(Shape.StrokeProperty, new DynamicResourceExtension("Hub.Accent"));
        ToolTip.SetTip(queued, HubStrings.Get("ConversationQueuedTip"));
        Grid.SetColumn(queued, 1);
        return queued;
    }

    private static Control? BuildSpawnStateGlyph(string state)
    {
        var label = state switch
        {
            SpawnedSessionStates.Completed => "SpawnedSessionCompleted",
            SpawnedSessionStates.Failed => "SpawnedSessionFailed",
            SpawnedSessionStates.Stopped => "SpawnedSessionStopped",
            SpawnedSessionStates.Interrupted => "SpawnedSessionInterrupted",
            _ => null,
        };
        if (label is null) return null;
        if (state == SpawnedSessionStates.Completed)
        {
            var tick = new Path
            {
                Name = "SpawnedSessionCompletedGlyph",
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            tick.Data = GeometryAt("Hub.Icon.Tick");
            tick.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.Success"));
            Grid.SetColumn(tick, 1);
            ToolTip.SetTip(tick, HubStrings.Get(label));
            return tick;
        }

        var alert = new Ellipse
        {
            Name = "SpawnedSessionAlertGlyph",
            Width = 6,
            Height = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        alert.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.AlertDot"));
        Grid.SetColumn(alert, 1);
        ToolTip.SetTip(alert, HubStrings.Get(label));
        return alert;
    }

    private async System.Threading.Tasks.Task RenameConversationAsync(string id, string currentTitle)
    {
        var title = await PromptWindow.ShowAsync(GetOwner(), HubStrings.Get("RenameConversationTitle"), currentTitle);
        if (title is null) return;
        _chat.RenameConversation(id, title);
    }

    private Window? GetOwner() => TopLevel.GetTopLevel(this) as Window;

    // ───────────────────────── Collapse state ─────────────────────────

    /// <summary>
    /// Whether a group is folded. Absent from the settings means its default (expanded). The keys of groups that
    /// no longer exist are simply never read.
    /// </summary>
    private bool IsGroupCollapsed(string key)
        => _preferences.SidebarGroupExpanded.TryGetValue(key, out var expanded) && !expanded;

    private void SetGroupCollapsed(string key, bool collapsed)
    {
        _preferences.SidebarGroupExpanded[key] = !collapsed;
        _preferencesStore.Save(_preferences);
    }
private bool ListIsScrollable=> ConversationScrollViewer.Bounds.Height > 1 && ConversationScrollViewer.Extent.Height > ConversationScrollViewer.Viewport.Height + 1;
}
