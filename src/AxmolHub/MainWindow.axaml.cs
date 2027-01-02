using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The shell. Its shape matches the WPF version pixel for pixel (see the comment at the top of
/// MainWindow.axaml), and it has exactly three responsibilities: wiring navigation, placing pages
/// into <c>PageHost</c>, and translating <see cref="HubWorkspace"/> events into the status bar /
/// log panel / cancel button.
///
/// **Not a single line of business logic lives here**: engines, modules, build, run, and devices
/// are all in Core, orchestrated by <see cref="HubWorkspace"/> (a wholesale port of the non-visual
/// half of WPF <c>MainWindow.xaml.cs</c>).
/// </summary>
public partial class MainWindow : Window
{
    private HubWorkspace _workspace;
    private BrowserHistoryStore _browserHistory;
    private readonly PreferencesStore _preferencesStore;
    private readonly HubPreferences _preferences;
    private readonly SystemAttentionService _attention = new();
    private TaskbarInProgress? _taskbarProgress;
    private readonly Dictionary<string, Control> _pages = [];
    private bool? _attentionDiagnosticBadge;
    private string? _attentionDiagnosticConversationId;
    private bool _windowIsOpen;
    private bool _trayCloseEnabled;
    private readonly List<ToastEntry> _toasts = [];
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _toastPointerInside;
    private bool _checkingForUpdates;

    // Visual display-width budget for toast copy (~160 Latin chars or ~80 CJK chars, ~2 lines at 480px).
    private const int ToastMaxDisplayUnits = 160;

    private sealed class ToastEntry(UserFeedback feedback, bool truncated, DateTimeOffset expiresAt)
    {
        public UserFeedback Feedback { get; } = feedback;
        public bool Truncated { get; } = truncated;
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        public Border? View { get; set; }
    }

    /// <summary>Whether this window has lost the foreground at least once since it was shown. A notification click
    /// arrives as a *return* to the foreground, and a window that never left cannot be returning: without this,
    /// the activation that finishes start-up consumes the pending conversation before any click exists — measured
    /// on GNOME 46, where it fired 13 ms after the notification was armed.</summary>
    private bool _foregroundHasLeftWindow;

    /// <summary>Forced window-visibility answer for the self-check, or <c>null</c> to read the platform. The
    /// suite drives a real <see cref="MainWindow"/> that is never the foreground window and can never truly be
    /// minimized, so without this the desktop half of the visibility composition could only ever be asserted in
    /// one of its two states.</summary>
    private bool? _windowVisibleOverride;

    /// <summary>
    /// The AI assistant page's state. **One instance for the window's whole life**, created before the page
    /// is: it persists providers/conversations under the data root, so unlike <see cref="HubWorkspace"/>
    /// it must survive a data-root switch's decision point — see <see cref="SwitchDataRootAsync"/>.
    /// </summary>
    private ChatWorkspace _chat;

    /// <summary>The assistant page, built lazily on first navigation (a user who never opens it pays nothing).</summary>
    private ChatPanel? _chatPanel;

    /// <summary>The conversation-list section hosted under the "AI 助手" nav item. Built eagerly because the
    /// sidebar is part of the shell; rebuilt together with <see cref="_chat"/> on a data-root switch.</summary>
    private ChatSidebar? _chatSidebar;

    /// <summary>Sidebar drag state: pointer x and width when the grip grab started.</summary>
    private double _grabStartX;
    private double _grabStartWidth;
    private bool _grabbing;

    private const double LogMinHeight = 100;
    private const double LogMinPageHeight = 200;
    private double _logPreferredHeight = 190;
    private double _logGrabStartY;
    private double _logGrabStartHeight;
    private bool _logGrabbing;

    /// <summary>Sidebar width bounds (also enforced in the XAML-facing logic).</summary>
    private const double SidebarMin = 240;
    private const double SidebarMax = 420;
    private const double SidebarCollapseThreshold = 200;

    /// <summary>
    /// The task slot's tooltip content. Installed once and rewritten **in place**: re-assigning
    /// <c>ToolTip.Tip</c> closes an open tooltip, and a new value assigned while it is closed does not
    /// re-open it (the update dot used this same holder, and the settings page's progress tip still does).
    /// The slot's tip moves on every progress tick, so a fresh string each time would make the tooltip
    /// impossible to read while a download runs.
    /// </summary>
    private readonly TextBlock _taskSlotTip = new() { MaxWidth = 420, TextWrapping = TextWrapping.Wrap };

    /// <summary>Like the slot tip, kept in place so progress reports cannot dismiss it mid-read.</summary>
    private readonly TextBlock _statusProgressTip = new() { MaxWidth = 560, TextWrapping = TextWrapping.Wrap };

    private string _currentKey = "";

    /// <summary>The press that is armed on the title bar, or null when none is. Holding the whole event rather
    /// than a point is what lets the move handler hand the platform the press it actually received; and a
    /// null/non-null test is the whole "is a drag armed" state, which is what a check reads — it cannot drive the
    /// arm that consumes this, because that one enters the platform's move loop.</summary>
    private PointerPressedEventArgs? _titleBarPress;

    /// <summary>Where that press landed, in the window's own coordinates — the origin the drag threshold is
    /// measured from.</summary>
    private Point _titleBarPressOrigin;

    /// <summary>The client size the window has when it is not maximized, which is the size a restore-drag has to
    /// place against. Avalonia 12.1.3 remembers nothing of the kind for the app (there is no
    /// <c>Window.RestoreBounds</c>), and <c>Width</c>/<c>Height</c> cannot serve: <c>Window.HandleResized</c>
    /// overwrites them with whatever the platform last reported, so while the window is maximized they *are* the
    /// screen size. Recorded from <c>Resized</c>, and only while the state is neither maximized nor filled.</summary>
    private NormalGeometry? _normalGeometry;

    /// <summary>Where the window sits and how big its client is when the window manager is not holding it — the
    /// geometry a restore (from the maximized state or from the work-area fill) goes back to.</summary>
    internal readonly record struct NormalGeometry(PixelPoint Position, Size ClientSize);

    /// <summary>Whether the shell is filling the work area itself instead of asking the window manager to maximize
    /// (see <see cref="WslWorkAreaFill"/>: on WSLg a window the window manager maximizes loses the pointer over its
    /// own caption). Both the caption chrome and the drag read this instead of <c>WindowState</c>, because on this
    /// host the maximized state is never the filled state.</summary>
    private bool _fillsWorkArea;

    /// <summary>Armed while the window manager is asked to maximize once, so the size it chooses can be recorded —
    /// it is the only number on this host that says how much of the screen a maximized window really gets.</summary>
    private bool _learningFillRect;

    /// <summary>Set once the size is known and the window has been handed back to the window manager: the fill is
    /// written a beat later, on a timer (see <see cref="LearnFillRect"/>), and this is what keeps a toggle that
    /// arrives in the meantime from writing the geometry into the handover, where it would be erased.</summary>
    private bool _fillPending;

    /// <summary>The work area to fill, in physical pixels of the window's *content*: origin from the screen, size
    /// from the window manager. Learned once per run.</summary>
    private PixelRect? _fillRect;

    /// <summary>
    /// For the XAML loader and design-time preview (without it Avalonia reports AVLN3001 "not
    /// available via the runtime loader"). Using the default data root is safe: **construction
    /// only reads, never writes** — nothing is persisted until the user clicks a button.
    /// </summary>
    public MainWindow() : this(HubHostOptions.DefaultDataRoot)
    {
    }

    /// <summary>
    /// Data root and settings file both use their default locations. **Verification programs must
    /// not use this overload**: switching language writes the settings file, and the default
    /// settings file is the user's own.
    /// </summary>
    public MainWindow(string dataRoot)
        : this(dataRoot, new PreferencesStore(HubHostOptions.DefaultPreferencesPath), new HubPreferences())
    {
    }

    private readonly bool _isolatedAuthForChecks;
    private readonly HubStorageLayout? _checkStorageLayout;

    public MainWindow(string dataRoot, PreferencesStore preferencesStore, HubPreferences preferences)
        : this(dataRoot, preferencesStore, preferences, isolatedAuthForChecks: false) { }

    internal MainWindow(string dataRoot, PreferencesStore preferencesStore, HubPreferences preferences, bool isolatedAuthForChecks)
    {
        _isolatedAuthForChecks = isolatedAuthForChecks;
        if (isolatedAuthForChecks) _checkStorageLayout = HubStorageLayout.Legacy(dataRoot);
        // Set in code, not in MainWindow.axaml: Avalonia 12's WindowIcon has no type converter, so
        // `Icon="avares://…"` would fail at XAML load time.
        Icon = HubAppIcon.CreateWindowIcon();
        _preferencesStore = preferencesStore;
        _preferences = preferences;
        _workspace = new HubWorkspace(dataRoot, preferences, preferencesStore, StorageLayout(dataRoot).AuthRoot);
        _workspace.Owner = this;
        _browserHistory = new BrowserHistoryStore(dataRoot);
        _chat = new ChatWorkspace(StorageLayout(dataRoot));
        // Diagnostic before Initialize: the macOS channel reports its environment note (for example "not inside
        // an .app bundle") from Initialize, and a sink attached afterwards would lose the one line that explains
        // why no banner will ever arrive.
        _attention.Diagnostic += message => Dispatcher.UIThread.Post(
            () => WriteLog("[System attention] " + message));
        _attention.NotificationActivated += NotificationActivated;
        _toastTimer.Tick += (_, _) => ExpireToasts();
        _attention.Initialize(id => NotificationActivated(id));
        if (OperatingSystem.IsMacOS())
            MacUserNotifications.AuthorizationChanged += SyncApprovalBadge;
        // The route GNOME gives a click on a notification's body: the shell raises the already-running window
        // instead of re-running the desktop entry, so no deeplink and no second instance ever reach the broker.
        // That raise produces nothing but this event, and the conversation it belongs to is the one the
        // attention service remembered when it sent the notification. It has to be a *return*: the activation
        // that finishes start-up arrives on its own, ~13 ms after the first notification is armed in the
        // measured run, and consuming there would spend the click before the user ever had one.
        Activated += (_, _) => OnWindowActivated();
        Deactivated += (_, _) => _foregroundHasLeftWindow = true;
        WireChatSeams();
        WireChatRuns();

        InitializeComponent();
        ConfigureLinuxWindowSurface();
        InitializeSidebar();
        InitializeNavigationView();
        InitializeTitleBar();
        InitializeInspector();
        InitializePictureViewer();
        InitializeSettings();
        InitializeNewWorkspace();
        InitializeGlobalSearch();
        InitializeNavigationHistory();
        InitializeMacComputerPermissions();
        InitializeChrome();
        InitializeSleep();
        WireWorkspace();
        WireChrome();

        NavProjects.IsCheckedChanged += (_, _) => OnNavigated(NavProjects, "Projects");
        NavInstalls.IsCheckedChanged += (_, _) => OnNavigated(NavInstalls, "Installs");
        NavToolchains.IsCheckedChanged += (_, _) => OnNavigated(NavToolchains, "Toolchains");
        NavAssistant.IsCheckedChanged += (_, _) =>
        {
            var assistantSelected = NavAssistant.IsChecked == true;
            AssistantNewButton.IsVisible = assistantSelected;
            OnNavigated(NavAssistant, "Assistant");
        };
        AssistantNewButton.Click += (_, _) => _chatSidebar!.StartNewConversationFromNavigation();
        ToolTip.SetTip(AssistantNewButton, HubStrings.Get("NewConversationTip"));

        // Settings is no longer a nav item and no longer a page: the gear at the bottom of the rail lifts the
        // overlay card. It toggles rather than only opens, because the gear is the one control that stays on
        // screen whatever the card is doing, and a button that can never undo itself invites a second way out.
        SettingsButton.Click += (_, _) => ToggleSettings();

        // The update's own button, between the host block and the gear — the update's only home. The press
        // means one of three things and the state decides which (see OnUpdateActionClicked): fetch it, open
        // the queue it is downloading in, or arm/apply the restart.
        UpdateActionButton.Click += (_, _) => OnUpdateActionClicked();

        // The brand/host text block beside the gear opens the popup menu (Settings + Appearance + language).
        // The menu is rebuilt on every open, so its labels and ticks are always current without any sync
        // machinery.
        BottomMenuButton.Click += (_, _) => ToggleBottomMenu();

        // A fresh or upgraded install keeps the full navigation and starts on Projects.
        NavigateTo(NavigationViews.ShowsWorkbench(_preferences.NavigationView) ? "Projects" : "Assistant");

        // Font conclusions must be handled only after the window is on screen: a modal's owner
        // must be shown first.
        Opened += (_, _) => ReportFonts();
        Opened += (_, _) =>
        {
            _windowIsOpen = true;
            if (!App.Options.IsAutomation) _taskbarProgress ??= TaskbarInProgress.ForWindow(this);
            UpdateChatRunsStatus();
            SyncApprovalBadge();
            // Microsoft's contract is that no ITaskbarList3 call may precede the shell's TaskbarButtonCreated
            // message, which explorer posts asynchronously after the HWND appears. Honouring that literally needs
            // a Win32 window-proc hook Avalonia only offers through platform-specific APIs, so this takes the
            // cheap route: one deferred retry. It is safe because SetApprovalBadgeAsync records the applied state only
            // on success, so repeating a state that already took is a no-op and a failed one is free to try again.
            // Without it, an approval restored at startup whose first attempt loses the race stays undotted until
            // some later transcript change raises Changed — which for an idle session may never come.
            DispatcherTimer.RunOnce(SyncApprovalBadge, TimeSpan.FromSeconds(1));
        };
    }

    public override void Show()
    {
        if (!_windowIsOpen && WindowState == WindowState.Normal) FitStartupSize();
        base.Show();
    }

    private void FitStartupSize()
    {
        // Match CenterScreen's monitor selection before Avalonia measures and centers the window.
        var screen = Screens?.ScreenFromPoint(Position) ?? Screens?.Primary;
        if (screen is null || screen.WorkingArea.Width <= 0 || screen.WorkingArea.Height <= 0) return;

        var area = screen.WorkingArea.Size.ToSize(screen.Scaling > 0 ? screen.Scaling : 1);
        var frame = (FrameSize ?? ClientSize) - ClientSize;
        var width = FitStartupDimension(Width, area.Width, frame.Width);
        var height = FitStartupDimension(Height, area.Height, frame.Height);
        // If the usual minimum is too large, leave room to shrink the fitted window further.
        if (MinWidth >= width) MinWidth = Math.Floor(width * 0.9);
        if (MinHeight >= height) MinHeight = Math.Floor(height * 0.9);
        Width = width;
        Height = height;
    }

    private static double FitStartupDimension(double preferred, double available, double frame)
    {
        var limit = available - Math.Max(0, frame);
        const double edgeGap = 8; // Leave the resize border reachable on both sides when shrinking to fit.
        return preferred <= limit ? preferred : Math.Max(1, Math.Floor(limit - 2 * edgeGap));
    }

    internal void ActivateFromRequest()
    {
        ShowForActivation();
        if (ConsumeActivationTarget()) return;
        Activate();
    }

    private WindowState _linuxStateBeforeMinimize = WindowState.Normal;

    private void ShowForActivation(WindowState stateIfMinimized = WindowState.Normal)
    {
        if (WindowState == WindowState.Minimized) WindowState = stateIfMinimized;
        if (ShouldShowForRequest(!IsVisible, App.Options.IsAutomation)) Show();
    }

    internal static bool ShouldShowForRequest(bool isHidden, bool isAutomation) => isHidden && !isAutomation;

    /// <summary>The window came back to the foreground — the only signal a desktop gives for a click on a
    /// notification when it raises the running window instead of naming a conversation. Gated on the window
    /// having genuinely left the foreground, see <see cref="_foregroundHasLeftWindow"/>.</summary>
    private void OnWindowActivated()
    {
        SyncMacComputerPermissions();
        if (SettingsOverlayHost.IsVisible) _settings?.RefreshMacSystemPermissions();
        if (_foregroundHasLeftWindow) _ = ConsumeActivationTarget();
    }

    /// <summary>Opens the conversation a notification was about when the window is being raised for one, and
    /// reports whether it did. A raise with nothing pending — Alt-Tab, the taskbar, a second instance asked to
    /// show itself — stays the plain raise it always was.</summary>
    private bool ConsumeActivationTarget()
    {
        if (_attention.TryTakeActivationTarget(DateTimeOffset.UtcNow) is not { } conversationId) return false;
        WriteLog($"[System attention] The window was raised with a notification pending; "
                 + $"opening conversation {conversationId}.");
        OpenConversationFromAttention(conversationId);
        return true;
    }

    internal async Task HandleActivationAsync(string value)
    {
        if (_relocatingData)
        {
            await HubDialog.ShowAsync(this, HubStrings.Get("DeepLinkTitle"), HubStrings.Get("WaitForOperation"));
            return;
        }
        if (EngineInstallLink.IsActivation(value))
        {
            ActivateFromRequest();
            return;
        }

        if (SystemAttentionService.TryGetConversationId(value, out var conversationId))
        {
            OpenConversationFromAttention(conversationId);
            return;
        }

        if (HubHostOptions.WorkspacePathArgument(value) is { } path)
        {
            ActivateFromRequest();
            try
            {
                if (OpenWorkspaceFolder(path) is { } verdict)
                    ShowFeedback(UserFeedback.Warning(WorkspaceRejectionMessage(verdict, path), "open-workspace"));
            }
            catch (Exception ex)
            {
                _workspace.Log.Write("Workspace activation failed: " + ex.Message);
                ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace"));
            }
            return;
        }

        EngineInstallLink request;
        try
        {
            request = EngineInstallLink.Parse(value);
        }
        catch (FormatException ex)
        {
            _workspace.Log.Write("Rejected deeplink: " + ex.Message);
            await HubDialog.ShowAsync(this, HubStrings.Get("DeepLinkTitle"), HubStrings.Get("DeepLinkInvalid"));
            return;
        }

        if (_workspace.CanCancel)
        {
            _workspace.Log.Write($"Rejected deeplink for Axmol {request.Version}: another operation is running.");
            await HubDialog.ShowAsync(this, HubStrings.Get("DeepLinkTitle"), HubStrings.Get("DeepLinkBusy"));
            return;
        }

        LeaveMaximizedForActivation();
        Activate();
        NavigateTo("Installs");
        await _workspace.InstallEngineAsync(request.Version, request.Source);
    }

    internal HubLog CurrentLog => _workspace.Log;
    internal void WriteLog(string message) => CurrentLog.Write(message);

    /// <summary>
    /// Startup font self-check. Two things are done separately because they have different
    /// audiences:
    ///
    /// ① **Log**: write a line whenever a missing Chinese font is detected, regardless of the UI
    ///    language — users on the English UI aren't affected, but "why is Chinese rendering as
    ///    boxes" must be findable in the log.
    /// ② **Dialog**: only pop up when the UI language is Chinese (criterion in
    ///    <see cref="CjkFontNotice.ShouldWarn"/>) — at that moment the user sees nothing but boxes,
    ///    and not prompting means leaving them to guess at a broken UI.
    ///
    /// The probe runs in this frame rather than the constructor: <c>FontManager.Current</c> needs
    /// the platform font implementation to be in place.
    /// </summary>
    private void ReportFonts()
    {
        var availability = CjkFontProbe.Availability;
        if (availability == CjkFontAvailability.Available)
        {
            return;
        }

        // Log a line for Unknown too: here we can tell "no font" apart from "probe failed", and the
        // log should make the same distinction.
        _workspace.Log.Write(availability == CjkFontAvailability.Missing
            ? CjkFontNotice.LogLine
            : "CJK font probe returned no result; Chinese rendering is unverified.");

        if (availability == CjkFontAvailability.Missing)
        {
            CjkFontNotifier.NotifyIfNeeded(this);
        }
    }

    /// <summary>The assembled page keys. Verification programs rely on it to confirm every navigation
    /// destination has a real page. <c>Assistant</c> is included: it is a full page now, not a drawer.
    /// <c>Settings</c> is not: it left the page system for the overlay layer, which no navigation lands on and
    /// which the page-shot sweep therefore no longer photographs — see <see cref="OpenSettings"/>.</summary>
    internal static string[] PageKeys => ["Projects", "Installs", "Toolchains", "Assistant"];

    /// <summary>
    /// Switches pages and returns the result to the caller for runtime assertions.
    /// Pages are **constructed on demand and cached**: rebuilding on every navigation would lose
    /// selection and scroll position.
    /// </summary>
    internal Control NavigateTo(string name)
    {
        if (!_pages.TryGetValue(name, out var page))
        {
            page = name switch
            {
                "Projects" => new ProjectsPage(_workspace) { RegisterCreatedWorkspace = RegisterCreatedWorkspace },
                "Installs" => new InstallsPage(_workspace) { OpenEngineWorkspace = OpenEngineWorkspace },
                "Toolchains" => new ToolchainsPage(_workspace),
                "Assistant" => _chatPanel ??= CreateChatPanel(),
                _ => throw new ArgumentException("Unknown page: " + name, nameof(name)),
            };
            _pages[name] = page;
        }

        var enteredAssistant = !string.Equals(_currentKey, "Assistant", StringComparison.Ordinal)
                               && string.Equals(name, "Assistant", StringComparison.Ordinal);
        _currentKey = name;
        SyncPageHostMargin();
        PageHost.Content = page;
        SyncNavigation(name);
        SyncApprovalBadge();

        // The conversation list is a child of the assistant nav item: hidden on every other page.
        ChatSidebarHost.IsVisible = name == "Assistant";
        // The inspector belongs to the assistant too, and a picture left open over a page you navigated away
        // from is a picture you can no longer reach the transcript of — so navigating closes it.
        SyncInspectorForPage(enteredAssistant);
        // Both window-level layers are answers about the page underneath them: a picture left open over a page
        // you navigated away from is a picture you can no longer reach the transcript of, and a settings card
        // that outlives a navigation is a scrim sitting over the page the reader just asked for.
        if (PictureViewerHost.IsVisible) ClosePictureViewer();
        CloseSettings(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseGlobalSearch(restoreFocus: false);
        UpdatePageTitle();
        RecordCurrentNavigationLocation();
        return page;
    }

    private void OpenMarkdownFile(string conversationId, string path, int? line, int? column)
    {
        var root = conversationId.Length > 0 ? _chat.WorkspaceRootFor(conversationId) : null;
        if (string.IsNullOrWhiteSpace(root))
            root = _chat.ActiveWorkspaceRoot;
        _ = OpenWorkspaceFileOrDefaultAsync(
            path,
            () => _chat.EditorScopeFor(conversationId, root),
            line,
            column,
            recordNavigationHistory: true);
    }

    /// <summary>Builds the assistant page once and keeps the shell's reference to it, so a later
    /// data-root switch can drop and rebuild it (<see cref="ReplaceWorkspace"/>).</summary>
    private ChatPanel CreateChatPanel()
    {
        var panel = new ChatPanel(_chat);
        panel.SetAwakeIndicator(_power?.IsKeepingAwake == true);
        // Sending a first message auto-titles the conversation; the workspace does not raise Changed for
        // streamed messages, so the panel tells the shell to refresh its sidebar and top-bar title.
        panel.ConversationStateChanged += () =>
        {
            _chatSidebar?.Reload();
            UpdatePageTitle();
        };
        // The panel owns the transcript; the window owns the surfaces that reach past it. A picture opens in the
        // window-level viewer (it fills the window, not the chat column), and the plan/diff/repository review
        // opens in the inspector column beside the page. Which of the column's two homes that pane is in, and
        // whether the column is up at all, is not asked of the panel: both now live on the title bar's own
        // buttons, which are wired straight to the two methods here (see InitializeInspector).
        panel.ShowPictureViewer = (set, index) => OpenPictureViewer(set, index);
        panel.OpenChatDetails = OpenChatDetailsDrawer;
        panel.OpenSettingsCategory = category => OpenSettings(category);
        panel.StatusMessage = ShowFeedback;
        panel.OpenLocalFile = OpenMarkdownFile;
        panel.OpenInspector = (tab, turnIndex) => OpenInspector(tab, turnIndex);
        panel.RefreshInspector = RefreshInspector;
        // The pane's header tabs are the reader's choice, and this column repaints on a schedule of its own —
        // every transcript move, every repository read that lands. The shell asks for a tab by name on each of
        // those, so it has to be told which one the reader is on, or their click is undone a token later.
        panel.InspectorTabFollowed = tab => _inspectorTab = tab;
        return panel;
    }

    /// <summary>
    /// What the assistant reads from the rest of the app, wired in one place because the workspace is rebuilt
    /// whenever the data root changes and a seam missed on the rebuild is a silent downgrade: no engine roots
    /// means engine installs stop being read-only, no log means command output is truncated with nowhere left.
    /// </summary>
    private void WireChatSeams()
    {
        _chat.HubSnapshotProvider = CreateReadOnlyChatSnapshot;
        _chat.PreferencesProvider = () => _preferences;
        // The tool trust list is the one app-wide setting the assistant itself writes, so it writes through the
        // same store the settings page uses rather than opening a second one on the same file.
        _chat.PreferencesPersist = _preferencesStore.Save;
        _chat.LogProvider = () => _workspace.Log;
        _chat.BeginGitStatus = _workspace.BeginGitStatus;
        _chat.EnginesProvider = () => _workspace.State.Engines;
        _chat.BrowserBridgeProvider = CreateWorkspaceBrowserBridge;
        // Read through the field on every call, not captured: switching the data root replaces _workspace, and a
        // seam that kept the old one would have the assistant hold the gate of a workspace nobody is looking at.
    }

    private HubReadOnlySnapshot CreateReadOnlyChatSnapshot()
        => new(
            _workspace.State.Projects
                .Select(project => new HubProjectSummary(
                    project.Name, project.Path, project.Version, project.Platform, project.Configuration, project.BuildStatus))
                .ToArray(),
            _workspace.State.Engines
                .Select(engine => new HubEngineSummary(engine.Version, engine.Channel))
                .ToArray(),
            _workspace.Components
                .Select(component => new HubToolchainSummary(
                    component.Name, component.Status.ToString(), component.Executable is not null))
                .ToArray());

    /// <summary>
    /// Keeps the left navigation highlight in sync with the current page. This is exactly what the
    /// WPF version does in <c>SelectPage</c>.
    /// Skipping it yields "showing page A but highlighting page B" — invisible at compile time and
    /// at binding time, only catchable by screenshot review.
    ///
    /// Settings is not in this loop because it is not a page any more — it is the overlay layer, and an overlay
    /// has no nav item to light up. The four radio buttons are the full navigation; the chosen sidebar view
    /// determines which of them are visible, and exactly one is checked.
    /// </summary>
    private void SyncNavigation(string name)
    {
        foreach (var (key, button) in new[]
                 {
                     ("Projects", NavProjects), ("Installs", NavInstalls),
                     ("Toolchains", NavToolchains), ("Assistant", NavAssistant),
                 })
        {
            var expected = key == name;
            if (button.IsChecked != expected)
            {
                button.IsChecked = expected;
            }
        }
    }

    private long? _activeTaskStatusToken;
    private long _latestTaskStatusToken;

    internal void SetStatus(string text, HubWorkspace.StatusPhase phase = HubWorkspace.StatusPhase.Ready)
    {
        if (_activeTaskStatusToken is null) PaintStatus(text, phase);
    }

    private void PaintStatus(string text, HubWorkspace.StatusPhase phase)
    {
        Status.Text = text;
        StatusDot.Classes.Set("working", phase == HubWorkspace.StatusPhase.Working);
        StatusDot.Classes.Set("error", phase == HubWorkspace.StatusPhase.Error);
    }

    internal void ShowFeedback(UserFeedback feedback) => ShowToast(feedback);

    private void ShowToast(UserFeedback feedback)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowFeedback(feedback));
            return;
        }

        var existing = _toasts.FirstOrDefault(toast => toast.Feedback.Key == feedback.Key);
        if (existing is not null)
        {
            if (existing.Feedback.Text == feedback.Text && existing.Feedback.Kind == feedback.Kind)
            {
                existing.ExpiresAt = DateTimeOffset.UtcNow + ToastDuration(feedback.Kind, existing.Truncated);
                return;
            }
            RemoveToast(existing);
        }

        while (_toasts.Count >= 2)
        {
            RemoveToast(_toasts[0]);
        }

        var (displayText, truncated) = FormatToastText(feedback.Text);
        if (truncated)
        {
            // Ensure the untruncated message is always present at the tail of the log when the toast guides
            // the user there.
            _workspace.Log.Write(feedback.Text, feedback.Kind switch
            {
                UserFeedbackKind.Error => HubLog.Level.Error,
                UserFeedbackKind.Warning => HubLog.Level.Warning,
                _ => HubLog.Level.Info,
            });
        }

        var entry = new ToastEntry(feedback, truncated, DateTimeOffset.UtcNow + ToastDuration(feedback.Kind, truncated));
        entry.View = BuildToast(entry, displayText);
        _toasts.Add(entry);
        ToastStack.Children.Add(entry.View);
        _toastTimer.Start();
    }

    /// <summary>Collapses line breaks and trims overly long toast messages to a compact display-width budget.</summary>
    private static (string Text, bool Truncated) FormatToastText(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return ("", false);

        var cleaned = HubLog.StripAnsi(rawText);
        var output = new StringBuilder(Math.Min(cleaned.Length, ToastMaxDisplayUnits));
        var usedUnits = 0;
        var cutLength = -1;
        var pendingSpace = false;

        bool TryAppend(Rune rune, int width)
        {
            if (cutLength < 0 && usedUnits + width > ToastMaxDisplayUnits - 1) cutLength = output.Length;
            usedUnits += width;
            if (usedUnits > ToastMaxDisplayUnits) return false;
            Span<char> utf16 = stackalloc char[2];
            output.Append(utf16[..rune.EncodeToUtf16(utf16)]);
            return true;
        }

        foreach (var rune in cleaned.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (output.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                if (!TryAppend(new Rune(' '), 1)) return (output.ToString(0, cutLength).TrimEnd() + "…", true);
                pendingSpace = false;
            }
            if (!TryAppend(rune, DisplayWidth(rune)))
                return (output.ToString(0, cutLength).TrimEnd() + "…", true);
        }

        return (output.ToString(), false);
    }

    private static int DisplayWidth(Rune rune)
    {
        var value = rune.Value;
        return value is (>= 0x1100 and <= 0x115F)
            or (>= 0x2E80 and <= 0x303E)
            or (>= 0x3041 and <= 0x33FF)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0xA4CF)
            or (>= 0xAC00 and <= 0xD7A3)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE10 and <= 0xFE6F)
            or (>= 0xFF00 and <= 0xFF60)
            or (>= 0xFFE0 and <= 0xFFE6)
            or >= 0x1F300
            ? 2
            : 1;
    }

    private Border BuildToast(ToastEntry entry, string displayText)
    {
        var border = new Border { Classes = { "toast", entry.Feedback.Kind.ToString().ToLowerInvariant() }, IsHitTestVisible = true };
        if (entry.Truncated) border.Classes.Add("truncated");

        var align = entry.Truncated ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Center;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        var mark = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = align,
            Margin = entry.Truncated ? new Thickness(0, 5, 0, 0) : default,
        };
        mark.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, new DynamicResourceExtension(entry.Feedback.Kind switch
        {
            UserFeedbackKind.Success => "Hub.Success",
            UserFeedbackKind.Warning => "Hub.WarningText",
            UserFeedbackKind.Error => "Hub.DangerText",
            _ => "Hub.AccentBorder",
        }));
        row.Children.Add(mark);

        var text = new TextBlock { Text = displayText, Classes = { "toast-text" } };
        Control content = text;
        if (entry.Truncated)
        {
            var viewLog = new Button
            {
                Content = HubStrings.Get("ToastViewLog"),
                Classes = { "link", "toast-action" },
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            viewLog.Click += (_, _) => OpenLogFromToast(entry);
            content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    text,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = HubStrings.Get("ToastTruncatedHint"), Classes = { "toast-hint" } },
                            viewLog,
                        },
                    },
                },
            };
        }
        Grid.SetColumn(content, 1);
        row.Children.Add(content);

        var close = new Button { Content = "×", Classes = { "toast-close" }, Tag = entry, VerticalAlignment = align };
        close.Click += (_, _) => RemoveToast(entry);
        Grid.SetColumn(close, 2);
        row.Children.Add(close);
        border.Child = row;
        border.PointerEntered += (_, _) => _toastPointerInside = true;
        border.PointerExited += (_, _) => _toastPointerInside = _toasts.Any(toast => toast.View?.IsPointerOver == true);
        border.GotFocus += (_, _) => _toastPointerInside = true;
        border.LostFocus += (_, _) => _toastPointerInside = _toasts.Any(toast => toast.View?.IsPointerOver == true || toast.View?.IsFocused == true);
        return border;
    }

    private void OpenLogFromToast(ToastEntry entry)
    {
        RemoveToast(entry);
        if (PictureViewerHost.IsVisible) ClosePictureViewer();
        CloseSettings(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseGlobalSearch(restoreFocus: false);
        if (_inspectorExpanded) RestoreInspector();
        ShowLog(true, scrollToEnd: true);
    }

    private static TimeSpan ToastDuration(UserFeedbackKind kind, bool truncated)
    {
        var baseDuration = kind switch
        {
            UserFeedbackKind.Success or UserFeedbackKind.Info => TimeSpan.FromSeconds(3),
            UserFeedbackKind.Warning => TimeSpan.FromSeconds(5),
            _ => TimeSpan.FromSeconds(8),
        };
        return truncated && baseDuration < TimeSpan.FromSeconds(6) ? TimeSpan.FromSeconds(6) : baseDuration;
    }

    private void ExpireToasts()
    {
        if (_toastPointerInside) return;
        foreach (var toast in _toasts.Where(toast => toast.ExpiresAt <= DateTimeOffset.UtcNow).ToArray())
            RemoveToast(toast);
        if (_toasts.Count == 0) _toastTimer.Stop();
    }

    private void RemoveToast(ToastEntry entry)
    {
        _toasts.Remove(entry);
        if (entry.View is not null) ToastStack.Children.Remove(entry.View);
        _toastPointerInside = _toasts.Any(toast => toast.View?.IsPointerOver == true || toast.View?.IsFocused == true);
        if (_toasts.Count == 0) _toastTimer.Stop();
    }

    private void ApplyWorkspaceStatus(HubWorkspace.StatusUpdate update)
    {
        if (update.TaskToken is { } taskToken)
        {
            // A late progress or completion callback from an older task must never become the new owner
            // after the current task has finished. Tokens are monotonic across workspace instances. A
            // fallback task is the one exception: it can have a lower token because a newer task just ended.
            if (update.TaskActivated)
            {
                if (_activeTaskStatusToken is not null && taskToken < _latestTaskStatusToken) return;
                _activeTaskStatusToken = taskToken;
                _latestTaskStatusToken = Math.Max(_latestTaskStatusToken, taskToken);
            }
            else if (_activeTaskStatusToken != taskToken) return;

            if (update.Phase != HubWorkspace.StatusPhase.Working) _activeTaskStatusToken = null;
            PaintStatus(update.Text, update.Phase);
            return;
        }

        if (update.Feedback is { } feedback)
        {
            ShowToast(feedback);
            return;
        }

        SetStatus(update.Text, update.Phase);
    }

    /// <summary>
    /// Puts how many sessions are answering right now on the strip. Called for every <see cref="ChatWorkspace"/>
    /// the shell builds, including the one a data-root switch replaces — an unresubscribed strip would quietly
    /// stop reporting replies, which is exactly the kind of failure nobody sees.
    /// </summary>
    private void WireChatRuns()
    {
        _chat.RunsChanged += _ => UpdateChatRunsStatus();
        _chat.HandoffChanged += (_, _) => UpdateChatRunsStatus();
        _chat.CompactionChanged += (_, _) => QueueSleepSync();
        _chat.StallChanged += _ => QueueSleepSync();
        _chat.Changed += SyncApprovalBadge;
        // The top-bar page title is the active conversation's title, and opening another session or renaming the
        // open one raises nothing but Changed - so the refresh belongs here too. Same contract as
        // SyncApprovalBadge: repaint from state already in memory (no reads hung off the event), and see
        // SyncPageTitle for the hop and the null test this needs on the way in.
        _chat.Changed += SyncPageTitle;
        _chat.AttentionRequired += OnChatAttentionRequired;
        _chat.RunCompleted += OnChatRunCompleted;
        SyncApprovalBadge();
    }

    private void OnChatAttentionRequired(string conversationId, ChatAttentionKind kind)
    {
        // A question that arrives underneath an answer surface is a question nobody sees. The settings card
        // covers the chat column, so it steps aside the moment anything needs a decision — and stepping aside
        // is lossless here, because every picker in the card commits as it changes and there is no half-typed
        // state to lose. This runs ahead of the automation and visibility gates below on purpose: those decide
        // whether to bother the user with a *notification*, and a card that keeps covering the approval has
        // the same problem whether or not anyone is watching the window.
        CloseSettings(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseGlobalSearch(restoreFocus: false);
        CloseChatDetailsDrawer(animate: false);

        if (_sleepState != SleepState.Off) CancelForDecision();
        if (App.Options.IsAutomation) return;
        if (!SystemAttentionService.ShouldNotifyApproval(
                conversationId, _chat.ViewedConversationId, AttentionNow))
        {
            _attention.Report($"No system notification for approval in conversation {conversationId}: "
                              + "the user is already viewing it in the active Assistant window.");
            return;
        }
        var title = _chat.SessionTitleFor(conversationId);
        if (string.IsNullOrWhiteSpace(title)) title = HubStrings.Get("Conversation");
        // A switch rather than a chain of ternaries: there are three kinds now, and the third one is the case a
        // person most needs told apart — being asked to decide is not the same interruption as being asked to
        // allow, and a notification that says "approval" for a question teaches them to ignore the wrong one.
        var (titleKey, bodyKey) = kind switch
        {
            ChatAttentionKind.PlanApproval => ("ChatPlanNotificationTitle", "ChatPlanNotificationBody"),
            ChatAttentionKind.UserQuestion => ("ChatQuestionNotificationTitle", "ChatQuestionNotificationBody"),
            _ => ("ChatToolApprovalNotificationTitle", "ChatToolApprovalNotificationBody"),
        };
        _attention.Show(HubStrings.Get(titleKey),
            string.Format(System.Globalization.CultureInfo.CurrentCulture, HubStrings.Get(bodyKey), title),
            conversationId);
        SyncApprovalBadge();
    }

    private void OnChatRunCompleted(string conversationId, RunOutcome outcome)
    {
        if (App.Options.IsAutomation) return;
        if (!SystemAttentionService.ShouldNotifyRun(
                conversationId, _chat.ViewedConversationId, AttentionNow,
                _chat.HasPendingPlanApproval(conversationId), outcome.Result))
            return;

        var title = _chat.SessionTitleFor(conversationId);
        if (string.IsNullOrWhiteSpace(title)) title = HubStrings.Get("Conversation");
        var notificationTitle = outcome.Result switch
        {
            RunResult.Failed => "ChatRunFailedNotificationTitle",
            RunResult.TimedOut => "ChatRunTimedOutNotificationTitle",
            RunResult.Incomplete => "ChatRunIncompleteNotificationTitle",
            _ => "ChatRunCompletedNotificationTitle",
        };
        _attention.Show(HubStrings.Get(notificationTitle),
            string.Format(System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("ChatRunNotificationBody"), title),
            conversationId);
    }

    private void SyncApprovalBadge()
    {
        // This reads window state and asks the shell for a taskbar overlay, both of which belong to the UI
        // thread, and it is reached from ChatWorkspace.Changed — one of 54 raise sites, only some of which are
        // provably on the UI thread. So hop rather than assume. The hop is not about COM apartments: the overlay
        // interface is created and marshalled correctly from an MTA thread as well.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncApprovalBadge);
            return;
        }
        QueueSleepSync();
        if (_windowIsOpen && !App.Options.IsAutomation)
            _ = _attention.SetApprovalBadgeAsync(this, _attentionDiagnosticBadge == true
                ? 1
                : _chat.PendingApprovalConversationCount());
    }

    /// <summary>
    /// Repaints the bar's two names after any <see cref="ChatWorkspace.Changed"/> raise. On the assistant page the
    /// page's name is fixed and the conversation's title is what moves; switching to another session and renaming
    /// the open one are visible only through that event, and a title left on the previous session is a title that
    /// lies - so this is where the refresh hangs. The hop and the null test are
    /// <see cref="SyncApprovalBadge"/>'s, for the same reasons: not every raise site is provably on the UI thread,
    /// and <c>WireChatRuns</c> subscribes before <c>InitializeComponent</c> has built <c>NavTitle</c>.
    /// </summary>
    private void SyncPageTitle()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncPageTitle);
            return;
        }
        if (NavTitle is null) return;
        UpdatePageTitle();
        OnChatNavigationStateChanged();
        SyncChatDetailsForActiveConversation();
    }

    private void NotificationActivated(string conversationId)
        => Dispatcher.UIThread.Post(() => OpenConversationFromAttention(conversationId));

    private void OpenConversationFromAttention(string conversationId)
    {
        if (_relocatingData) return;
        // Every route that lands here named its own conversation — an action key, a body link, a deeplink — so
        // the remembered target has been overtaken. Left standing, it would replay this jump on the next
        // ordinary raise, long after the notification it belonged to.
        _attention.ClearActivationTarget();
        var diagnostic = string.Equals(conversationId, _attentionDiagnosticConversationId, StringComparison.Ordinal);
        using (var batch = BeginNavigationHistoryBatch())
        {
            if (!diagnostic && !TryOpenConversationWithFeedback(conversationId)) return;
            RestoreInspector();
            NavigateTo("Assistant");
            batch.Commit();
        }
        if (OperatingSystem.IsLinux()) ShowForActivation(_linuxStateBeforeMinimize);
        else LeaveMaximizedForActivation();
        Activate();
        if (diagnostic)
            WriteLog("The test notification was activated; the app returned to the Assistant page.");
    }

    internal async Task RunSystemAttentionDiagnosticAsync()
    {
        if (!App.Options.TestSystemAttention || App.Options.IsAutomation) return;

        _attentionDiagnosticConversationId = Guid.NewGuid().ToString("N");
        _attentionDiagnosticBadge = true;
        var badgeApplied = await _attention.SetApprovalBadgeAsync(this, 1);
        _attention.Report(badgeApplied
            ? "The diagnostic numeric taskbar badge was requested successfully."
            : "The diagnostic numeric taskbar badge request failed or is unsupported; see the preceding diagnostic.");
        _attention.Show(
            HubStrings.Get("AttentionDiagnosticTitle"),
            HubStrings.Get("AttentionDiagnosticBody"),
            _attentionDiagnosticConversationId);
        _attention.Report("A test notification was requested."
                          + (MacUserNotifications.DescribeState() is { Length: > 0 } state ? " " + state : "")
                          + " OS notification settings or focus mode may still suppress its display.");

        DispatcherTimer.RunOnce(() =>
        {
            _attentionDiagnosticBadge = null;
            _attentionDiagnosticConversationId = null;
            SyncApprovalBadge();
            WriteLog("System attention diagnostic ended; the badge returned to the real approval state.");
        }, TimeSpan.FromSeconds(30));
    }

    internal void StopTaskbarProgress() => _taskbarProgress?.Dispose();

    private void UpdateChatRunsStatus()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateChatRunsStatus);
            return;
        }
        _taskbarProgress?.SetInProgress(_chat.HasActiveWork);
        QueueSleepSync();
        if (ChatRuns is null) return;
        var running = _chat.ActiveSessionCount;
        ChatRuns.IsVisible = running > 0;
        ChatRuns.Text = running > 0 ? string.Format(HubStrings.Get("RunningSessionsFormat"), running) : "";
    }

    // ───────────────────────── The task queue's slot ─────────────────────────

    /// <summary>
    /// Repaints the strip's task slot, and the popover's rows while that popover is open.
    ///
    /// The rows are only rebuilt when the *set* of transfers changes; a progress tick repainting the handful
    /// of numbers it moved. Re-creating the row controls on every 80 KB report is how a list that works in a
    /// unit test stutters on a real download.
    /// </summary>
    private void UpdateTaskSlot()
    {
        // Same construction-window as SyncApprovalBadge: the queue can report before the strip exists.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateTaskSlot);
            return;
        }

        if (TaskSlotHost is null) return;

        // The strip's cancel follows the queue rather than an "operation started" announcement: the button's
        // question is 「is there a change to stop」, and that is the queue's answer. Read from one place, it
        // cannot be wired to a moment when the honest answer was still no — which is exactly how this button
        // ended up disabled for every operation when the busy flag was raised before the task existed.
        var canCancel = _workspace.CanCancel;
        CancelButton.IsEnabled = canCancel;
        CancelButton.IsVisible = canCancel;

        var items = TaskQueue.Instance.Items;
        var slot = TaskSlotStateFor(items);
        if (_sleepState == SleepState.CountingDown || _tasksBusy != (slot.ActiveCount > 0 || _workspace.IsBusy))
            QueueSleepSync();
        TaskSlotHost.IsVisible = slot.Visible;
        Avalonia.Automation.AutomationProperties.SetName(TaskSlot,
            slot.Visible ? slot.Label : HubStrings.Get("TaskListTitle"));
        // Keep the alert dot lit even while another task runs, so completing a build never flashes an older
        // failure into view as if the build itself had just failed.
        TaskSlotDot.IsVisible = slot.HasUnreadFailure || slot.ActiveCount > 0;
        TaskSlotDot.Classes.Set("alert", slot.HasUnreadFailure);
        TaskSlot.Classes.Set("has-read-failure", slot.FailedCount > 0 && !slot.HasUnreadFailure);

        var active = items.FirstOrDefault(item => item.IsMoving);
        StatusProgressHost.IsVisible = active is not null;
        StatusProgress.IsVisible = active is not null;
        if (active is { } running)
        {
            var tip = running.TooltipText;
            var otherRunning = items.Count(item => item.IsMoving) - 1;
            var queued = items.Count(item => item.State == TaskQueue.Phase.Queued);
            if (otherRunning > 0 || queued > 0)
                tip += "\n\n" + string.Format(HubStrings.Get("TaskOtherWork"), otherRunning, queued);
            _statusProgressTip.Text = tip;
            UpdateProgressBar(StatusProgress, running);
            StatusProgressPercent.IsVisible = !StatusProgress.IsIndeterminate;
            StatusProgressPercent.Text = StatusProgressPercent.IsVisible
                ? ((int)StatusProgress.Value).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%"
                : "";
        }
        else
        {
            _statusProgressTip.Text = "";
            ToolTip.SetIsOpen(StatusProgressHost, false);
            ToolTip.SetIsOpen(StatusProgress, false);
            StatusProgress.IsIndeterminate = false;
            StatusProgress.Value = 0;
            StatusProgressPercent.IsVisible = false;
            StatusProgressPercent.Text = "";
        }
        // The title-bar button owns the queue summary tooltip; update download/restart decisions stay on the
        // sidebar's update button so the two surfaces never duplicate each other.
        _taskSlotTip.Text = BuildTaskSlotTooltip(items, slot);
        if (!slot.Visible)
        {
            // Nothing left to act on and nothing left to read: the popover goes with its own anchor rather
            // than staying open over an empty list — and its rows go with it, because a closed popover still
            // holding rows for transfers nobody queued is the same report of the past, just unseen.
            TaskPopup.IsOpen = false;
            TaskRows.Children.Clear();
            _taskRowViews.Clear();
            TaskDismissAllButton.IsVisible = false;
        }
        else if (TaskPopup.IsOpen)
        {
            RenderTaskRows();
        }
    }

    private static void UpdateProgressBar(ProgressBar bar, TaskQueue.Item item)
    {
        // Finalizing can retain the completed download's percentage, not a measure of the local work.
        var fill = item.State == TaskQueue.Phase.Finalizing ? null : item.Fill;
        bar.IsIndeterminate = item.IsMoving && fill is null;
        bar.Value = fill ?? 0;
    }

    /// <summary>What a press on the title-bar task trigger does.</summary>
    internal enum TaskSlotAction
    {
        /// <summary>Nothing to act on, so the trigger stays hidden.</summary>
        None,
        /// <summary>Tasks are active or failed: open the task popover.</summary>
        OpenQueue,
    }

    internal readonly record struct TaskSlotState(
        bool Visible,
        string Label,
        TaskSlotAction Action,
        int ActiveCount,
        int FailedCount,
        bool HasUnreadFailure)
    {
        public bool Failed => FailedCount > 0;
    }

    /// <summary>
    /// Computes the task queue button's state from the visible queue items.
    ///
    /// <para>While tasks are active the accessible label keeps the live <c>moving/total</c> count, while
    /// <see cref="TaskSlotState.FailedCount"/> and <see cref="TaskSlotState.HasUnreadFailure"/> stay populated
    /// so an existing failure dot stays visible during subsequent runs instead of popping in when they finish.</para>
    /// </summary>
    internal static TaskSlotState TaskSlotStateFor(IReadOnlyList<TaskQueue.Item> items)
    {
        var activeCount = 0;
        var movingCount = 0;
        var failedCount = 0;
        var hasUnreadFailure = false;
        foreach (var item in items)
        {
            if (item.IsActive)
            {
                activeCount++;
                if (item.IsMoving) movingCount++;
            }
            else if (item.State == TaskQueue.Phase.Failed)
            {
                failedCount++;
                if (item.FailureUnread) hasUnreadFailure = true;
            }
        }

        if (activeCount > 0)
        {
            // The strip's progress bar owns the percentage; the queue label only reports the queue shape.
            var label = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("TaskSlotFormat"), movingCount, activeCount);
            return new(true, label, TaskSlotAction.OpenQueue, activeCount, failedCount, hasUnreadFailure);
        }

        if (failedCount > 0)
        {
            return new(true, FormatFailedTaskCount(failedCount), TaskSlotAction.OpenQueue,
                0, failedCount, hasUnreadFailure);
        }

        return new(false, "", TaskSlotAction.None, 0, 0, false);
    }

    private static string FormatFailedTaskCount(int count)
        => count == 1
            ? HubStrings.Get("TaskSlotFailedSingle")
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, HubStrings.Get("TaskSlotFailed"), count);

    internal static string BuildTaskSlotTooltip(IReadOnlyList<TaskQueue.Item> items, TaskSlotState slot)
    {
        if (!slot.Visible) return HubStrings.Get("TaskSlotTip");

        var lines = new List<string>();
        var failed = items.Where(item => item.State == TaskQueue.Phase.Failed).ToList();
        if (slot.ActiveCount > 0)
        {
            lines.Add(failed.Count > 0 ? slot.Label + " · " + FormatFailedTaskCount(failed.Count) : slot.Label);
            var active = items.Where(item => item.IsActive).ToList();
            AppendItemLines(lines, active, max: 3);
            if (failed.Count > 0) AppendItemLines(lines, failed, max: 2);
            lines.Add(HubStrings.Get(failed.Count > 0 ? "TaskSlotFailedTip" : "TaskSlotTip"));
            return string.Join('\n', lines);
        }

        if (failed.Count == 1)
        {
            var only = failed[0];
            lines.Add(only.FailedAt is { } failedAt
                ? only.TitleWithPhase + " · " + HubStrings.FormatRelativeTime(DateTimeOffset.Now - failedAt)
                : only.TitleWithPhase);
            if (only.FailureSummary is { Length: > 0 } summary) lines.Add(summary);
        }
        else
        {
            lines.Add(slot.Label);
            AppendItemLines(lines, failed, max: 3);
        }

        lines.Add(HubStrings.Get("TaskSlotFailedTip"));
        return string.Join('\n', lines);
    }

    private static void AppendItemLines(List<string> lines, IReadOnlyList<TaskQueue.Item> items, int max)
    {
        var shown = Math.Min(items.Count, max);
        for (var i = 0; i < shown; i++) lines.Add(items[i].TitleWithPhase);
        if (items.Count > shown)
        {
            lines.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("TaskSlotFailedMore"), items.Count - shown));
        }
    }

    /// <summary>The slot's one press: lift the popover that holds the rows, the measurements and the
    /// per-item cancel. Every other press the strip used to carry moved to the update button
    /// (see <see cref="OnUpdateActionClicked"/>).</summary>
    private void OnTaskSlotClicked()
    {
        var action = TaskSlotStateFor(TaskQueue.Instance.Items).Action;
        if (action == TaskSlotAction.OpenQueue)
        {
            ToggleTaskPopup();
        }
    }

    // ───────────────────── The sidebar's update button ─────────────────────

    /// <summary>The update button's own states, named because the shape, the dot and the press all move
    /// together: an unnamed condition would only ever tell "is it visible" apart from the rest.</summary>
    internal enum UpdateActionKind
    {
        /// <summary>No update, no usable check result, or the transfer is moving (the strip reports it
        /// for itself): the button is not on screen.</summary>
        Hidden,
        /// <summary>An update is known and not on disk: outlined download icon + dot, press fetches it.</summary>
        Found,
        /// <summary>The bytes have landed: accent restart icon + dot, press arms (or applies when armed).</summary>
        Ready,
    }

    /// <summary>
    /// What the sidebar's update button is, as a function of the update's own state — the shape a check
    /// asserts on, because every one of these branches otherwise needs a real download to reach.
    ///
    /// <para>The keys are keys rather than sentences so the caller re-resolves them on every language
    /// switch; a label captured once would keep the language it was built in.</para>
    ///
    /// <para>The dot rides both states that wait for a person (<see cref="UpdateActionKind.Found"/> after a
    /// check — or after a cancel, which is exactly when auto-download will not fetch again by itself — and
    /// <see cref="UpdateActionKind.Ready"/> when the process swap is owed) and stands down while the
    /// transfer reports for itself — while it moves the button is <see cref="UpdateActionKind.Hidden"/>, the
    /// strip's percentage and cancel being the only surface that needs to exist.</para>
    /// </summary>
    internal static (UpdateActionKind Kind, string? LabelKey, string? TipKey) UpdateActionStateFor(
        UpdateService.CheckOutcome? last, UpdateService.DownloadState download, bool armed)
    {
        if (last is not { Result: UpdateService.CheckResult.UpdateAvailable })
        {
            return (UpdateActionKind.Hidden, null, null);
        }

        return download switch
        {
            UpdateService.DownloadState.Ready =>
                (UpdateActionKind.Ready, armed ? "TaskRestartArmed" : "TaskRestartAction", "UpdateRestartActionTip"),
            UpdateService.DownloadState.Downloading =>
                (UpdateActionKind.Hidden, null, null),
            _ =>
                (UpdateActionKind.Found, null, "TaskDownloadSlotTip"),
        };
    }

    /// <summary>
    /// Renders <see cref="UpdateActionStateFor"/> onto the square button: its glyph, plate, attention dot,
    /// accessible action name and version tooltip. Called from the update's own <see cref="UpdateService.Changed"/>
    /// hop, from the press itself (the arm changes the outline and hint), and from <see cref="InitializeChrome"/>
    /// so a language switch re-resolves both names and hints.
    /// </summary>
    private void SyncUpdateAction()
    {
        // Same construction-window guard as UpdateTaskSlot: the update can report before the XAML exists.
        if (UpdateActionHost is null) return;

        var service = UpdateService.Instance;
        // The arm is the service's, not this window's: the settings card's button offers the same press, and
        // two flags would let the two buttons disagree about whether the next click restarts. The service
        // clears it as soon as the update leaves the Ready phase, so there is nothing to un-arm here.
        var (kind, labelKey, tipKey) = UpdateActionStateFor(service.Last, service.Download, service.RestartArmed);

        UpdateActionHost.IsVisible = kind != UpdateActionKind.Hidden;
        if (kind == UpdateActionKind.Hidden)
        {
            // The host's own hiding takes the dot off the screen, but the dot's flag has to follow: a check
            // (and any future code) reads IsVisible on the dot directly, and a hidden host is not something
            // that resets its children's state.
            UpdateActionDot.IsVisible = false;
            return;
        }

        // Both actions retain the shared square plate, including while a busy restart is armed.
        UpdateActionButton.Classes.Set("icon", kind == UpdateActionKind.Found);
        UpdateActionButton.Classes.Set("restart", kind == UpdateActionKind.Ready);
        UpdateActionButton.Classes.Set("armed", kind == UpdateActionKind.Ready && service.RestartArmed);

        UpdateActionGlyph.IsVisible = kind == UpdateActionKind.Found;
        UpdateRestartGlyph.IsVisible = kind == UpdateActionKind.Ready;
        var actionName = HubStrings.Get(labelKey ?? "TaskDownloadAction");
        Avalonia.Automation.AutomationProperties.SetName(UpdateActionButton, actionName);
        UpdateActionDot.IsVisible = kind is UpdateActionKind.Found or UpdateActionKind.Ready;

        // The icons name the action; the tooltip names its version. The action keys are the fallback
        // for a feed without a version, and an armed restart adds the second-press instruction.
        var version = service.PendingVersion;
        var tip = (kind, version) switch
        {
            (UpdateActionKind.Ready, not null) =>
                string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get(tipKey!), version),
            (UpdateActionKind.Found, not null) =>
                string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get(tipKey!), version),
            (UpdateActionKind.Ready, null) => HubStrings.Get("TaskRestartAction"),
            (UpdateActionKind.Found, null) => HubStrings.Get("TaskDownloadAction"),
            _ => HubStrings.Get(tipKey!),
        };
        if (kind == UpdateActionKind.Ready && service.RestartArmed)
        {
            tip += "\n" + actionName;
        }
        ToolTip.SetTip(UpdateActionButton, tip);
    }

    /// <summary>
    /// The button's one press, decided by the state it was showing: fetch it (which is also the retry after
    /// a cancelled download — the reason <see cref="UpdateService.StartPendingDownload"/> does not care
    /// about auto-download), or — past the switch — hand the press to the restart's own gate. While the
    /// download moves the button is hidden, so there is no press to route.
    ///
    /// <para>That gate is <see cref="UpdateService.PressUpdateRestart"/> rather than a copy of the two-tap
    /// rule kept here: replacing the process is the one thing this app cannot undo from the inside, and the
    /// settings card's button offers the same press, so the rule and the arm it uses have to be one thing
    /// (see <see cref="UpdateService.RestartArmed"/>).</para>
    /// </summary>
    private void OnUpdateActionClicked()
    {
        var service = UpdateService.Instance;
        var (kind, _, _) = UpdateActionStateFor(service.Last, service.Download, service.RestartArmed);
        switch (kind)
        {
            case UpdateActionKind.Hidden:
                return;
            case UpdateActionKind.Found:
                // Fetch it, and stop there. The transfer ends in Ready and the glyph becomes a restart,
                // so the process swap stays behind a press the user meant.
                service.StartPendingDownload();
                return;
        }

        service.PressUpdateRestart();
    }
    /// <summary>
    /// What a restart would interrupt — a workspace operation, or a running answer. The arm and the decision
    /// live in the service both restart buttons press (see <see cref="UpdateService.RestartArmed"/>), so this
    /// is a forwarding view of <see cref="UpdateService.RestartInterruptsWork"/> rather than a second answer.
    /// A probe rather than an inline read because the armed second tap is a rule worth asserting on its own,
    /// and parking a live stream behind it to reach one branch is not a fixture anyone could read. The window
    /// installs the real answer where it wires the button.
    /// </summary>
    internal Func<bool> RestartInterruptsWork
    {
        get => UpdateService.Instance.RestartInterruptsWork;
        set => UpdateService.Instance.RestartInterruptsWork = value;
    }

    /// <summary>Set once the user has answered "quit anyway" to running transfers, so the re-issued
    /// <see cref="Window.Close"/> is not met by the same question.</summary>
    private bool _quitConfirmed;
    private bool _confirmingQuit;

    /// <summary>
    /// Asks about quitting while transfers are moving, and closes on the answer.
    ///
    /// <para>The question cannot be awaited from <c>Closing</c> — that handler is synchronous, so this runs
    /// <c>e.Cancel</c> first and re-issues the close afterwards. <see cref="_quitConfirmed"/> is what keeps
    /// it a single question rather than a loop, and a dialog dismissed by its own X counts as "stay"
    /// (<see cref="HubDialogResult.Cancel"/> is deliberately the zero value).</para>
    ///
    /// <para>Worth asking because quitting is not destructive to the bytes: <c>DownloadManager</c> keeps a
    /// <c>.partial</c>, and a later install of the same package picks up with a Range request. Nothing
    /// re-enqueues by itself — a restart empties the list — so the question says only what the press does.
    /// Promising a continuation the app would not carry out is how a copy line becomes a bug report.</para>
    /// </summary>
    private async Task ConfirmQuitAsync()
    {
        if (!await AskBeforeQuittingAsync()) return;
        _quitConfirmed = true;
        Close();
    }

    /// <summary>
    /// The same question for a quit the platform started (Cmd+Q, the Dock's or the application menu's Quit): the
    /// answer cannot be a <see cref="Window.Close"/> here — the platform already gave up on this shutdown, and a
    /// hidden window would never set off the lifetime's <c>OnLastWindowClose</c> — so the confirmed answer is an
    /// explicit <see cref="IClassicDesktopStyleApplicationLifetime.Shutdown"/>. That call is programmatic, which is
    /// why it cannot come back through this question a second time.
    /// </summary>
    private async Task ConfirmPlatformQuitAsync()
    {
        if (!await AskBeforeQuittingAsync()) return;
        _quitConfirmed = true;
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>The one question both quit paths ask, so the copy and the button set cannot drift apart.</summary>
    private async Task<bool> AskBeforeQuittingAsync()
    {
        if (_confirmingQuit) return false;
        _confirmingQuit = true;
        try
        {
            if (QuitWarningFor(TaskQueue.Instance.ActiveCount, _chat.ActiveSessionCount) is { } w
                && await HubDialog.ShowAsync(this, HubStrings.Get(w.TitleKey), w.Body,
                    HubDialogButtons.OkCancel, danger: true) != HubDialogResult.Ok)
                return false;
            return await CodeFileWindow.ConfirmCloseDirtyAsync(this);
        }
        finally { _confirmingQuit = false; }
    }

    private bool NeedsQuitConfirmation() =>
        TaskQueue.Instance.ActiveCount > 0 || _chat.ActiveSessionCount > 0 || CodeFileWindow.HasDirtyEditors(this);

    internal static (string TitleKey, string Body)? QuitWarningFor(int activeTasks, int activeSessions) =>
        (activeTasks > 0, activeSessions > 0) switch
        {
            (true, true) => ("QuitDuringWorkTitle", string.Format(System.Globalization.CultureInfo.CurrentCulture, HubStrings.Get("QuitDuringWorkBody"), activeTasks, activeSessions)),
            (true, false) => ("QuitDuringDownloadsTitle", string.Format(System.Globalization.CultureInfo.CurrentCulture, HubStrings.Get("QuitDuringDownloadsBody"), activeTasks)),
            (false, true) => ("QuitDuringSessionsTitle", string.Format(System.Globalization.CultureInfo.CurrentCulture, HubStrings.Get("QuitDuringSessionsBody"), activeSessions)),
            _ => null,
        };

    /// <summary>A quit question is asked by, and owned by, this window — so a window the close button hid has to come
    /// back first, or the modal has no owner on screen and the person who pressed Cmd+Q sees nothing happen.</summary>
    private void RestoreForQuitQuestion() => RestoreFromActivation();

    internal void RestoreFromTray()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
    }

    /// <summary>
    /// The macOS Dock (or Cmd-Tab) brought the app forward — <see cref="MacDockActivation"/> turned AppKit's
    /// did-become-active notification into this call. It restores a hidden window and stops there.
    ///
    /// <para>Deliberately not <see cref="ActivateFromRequest"/>: that one also consumes a pending notification
    /// target, and an ordinary raise must not jump to a conversation an earlier alert was about — the existing
    /// gate for that lives in the window's own <c>Activated</c> handler
    /// (<c>_foregroundHasLeftWindow</c>), and this path has no business bypassing it. When nothing is hidden
    /// there is nothing to do, so a plain Cmd-Tab to a visible window changes nothing at all.</para>
    /// </summary>
    internal void RestoreFromActivation()
    {
        if (!ShouldShowForRequest(!IsVisible, App.Options.IsAutomation)) return;
        RestoreFromTray();
    }

    internal void RequestExit()
    {
        if (_workspace.IsBusy)
        {
            _workspace.Cancel();
            SetStatus(HubStrings.Get("Cancelling"));
            return;
        }

        if (NeedsQuitConfirmation())
        {
            RestoreFromTray();
            _ = ConfirmQuitAsync();
            return;
        }

        _quitConfirmed = true;
        Close();
    }

    /// <summary>The tray icon was created, so a close has somewhere to hide to. Windows only: macOS needs no
    /// integration object, because the Dock belongs to every app and the Dock click that restores the window is
    /// wired in <see cref="MacDockActivation"/> (see also <see cref="ShouldHideOnCloseForCheck"/>).</summary>
    internal void EnableTrayCloseBehavior() => _trayCloseEnabled = true;

    /// <summary>
    /// A close the platform started to end the process — Cmd+Q, the Dock's Quit, the application menu's Quit, the
    /// system logging out — as opposed to the window's own close button.
    ///
    /// <para>The distinction is not cosmetic. <c>ClassicDesktopStyleApplicationLifetime.DoShutdown</c> closes every
    /// window with a cancelable <c>Closing</c> and, if any of them refused, cancels the whole shutdown because
    /// <c>Windows.Count</c> is still non-zero. So hiding on one of these closes would not "keep Hub in the Dock", it
    /// would make Quit permanently impossible: the window disappears, the process stays, and the next Quit hides a
    /// window that is already hidden. Answering it with <see cref="DecidePlatformQuit"/> instead keeps the questions
    /// the close button asks — a live operation is cancelled, live transfers are questioned — while the answer that
    /// ends the run is a real close, which is also what disposes the workspace, the chat store and the attention
    /// service, exactly as the tray's Exit does on Windows. Automation never reaches here (it calls
    /// <c>Shutdown</c>, which closes with <c>ignoreCancel</c>).</para>
    /// </summary>
    internal static bool IsPlatformQuit(WindowCloseReason reason)
        => reason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;

    /// <summary>What a platform quit does, decided in one place so the rules the close button follows are the same
    /// ones and can be asserted without a window.</summary>
    internal enum PlatformQuitVerdict
    {
        /// <summary>End the process now.</summary>
        Quit,

        /// <summary>An exclusive operation is mid-write: cancel it and stay, exactly as the close button does.</summary>
        CancelOperation,

        /// <summary>Work is in flight that a quit would cut short: ask before ending it.</summary>
        Ask,
    }

    /// <summary>
    /// <see cref="PlatformQuitVerdict"/> for a quit the platform started. The order matters: an already-confirmed
    /// quit and an automation run never ask again (a dialog in a check run would hang it), and a half-written
    /// operation is cancelled rather than questioned — the question is about transfers, not about the operation the
    /// cancel button exists for.
    ///
    /// <para>A system shutdown or logout is the exception among platform quits: nobody is there to answer, and a modal
    /// would stall the logout rather than inform anyone — the system's own "Hub prevented shutdown" flow is not a
    /// question Hub can ask inside. So that one goes straight through, and it still ends the run cleanly because the
    /// close is a real close.</para>
    /// </summary>
    internal static PlatformQuitVerdict DecidePlatformQuit(
        WindowCloseReason reason, bool quitConfirmed, bool isAutomation, bool workspaceBusy, int activeTasks,
        int activeSessions = 0, bool hasDirtyBuffers = false)
    {
        if (quitConfirmed || isAutomation) return PlatformQuitVerdict.Quit;
        if (reason == WindowCloseReason.OSShutdown) return PlatformQuitVerdict.Quit;
        if (workspaceBusy) return PlatformQuitVerdict.CancelOperation;
        return activeTasks > 0 || activeSessions > 0 || hasDirtyBuffers
            ? PlatformQuitVerdict.Ask
            : PlatformQuitVerdict.Quit;
    }


    private void ToggleTaskPopup()
    {
        if (TaskPopup.IsOpen)
        {
            TaskPopup.IsOpen = false;
            return;
        }

        TaskQueue.Instance.MarkFailuresRead();
        RenderTaskRows();
        TaskPopup.IsOpen = true;
    }

    /// <summary>The rows, reconciled against the queue. The list is short and changes rarely, so the
    /// reconciliation is "same shape → repaint in place, otherwise build it again".</summary>
    private void RenderTaskRows()
    {
        var items = TaskQueue.Instance.Items;
        TaskDismissAllButton.IsVisible = items.Count(item =>
            item.State is TaskQueue.Phase.Failed or TaskQueue.Phase.Cancelled) >= 2;
        if (_taskRowViews.Count != items.Count
            || items.Where((item, index) => !ReferenceEquals(_taskRowViews[index].Bound, item)).Any())
        {
            TaskRows.Children.Clear();
            _taskRowViews.Clear();
            foreach (var item in items)
            {
                var row = new TaskRowView(
                    item,
                    () => TaskQueue.Instance.Cancel(item.Identity),
                    () => TaskQueue.Instance.Retry(item),
                    () => TaskQueue.Instance.Dismiss(item));
                TaskRows.Children.Add(row.Control);
                _taskRowViews.Add(row);
            }

            return;
        }

        foreach (var view in _taskRowViews)
        {
            view.Update();
        }
    }

    private readonly List<TaskRowView> _taskRowViews = [];

    /// <summary>One row of the popover: what is being fetched, how far it has come, and the press that
    /// answers it — stop it while it runs, run it again once it failed, and forget it when neither is
    /// wanted. Held as controls rather than rebuilt, so a progress tick moves three strings.</summary>
    private sealed partial class TaskRowView
    {
        private readonly TaskQueue.Item _item;
        private readonly TextBlock _title = new() { Classes = { "task-row-title" } };
        private readonly Run _caption = new();
        private readonly Run _failure = new();
        private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, Height = 6 };
        private readonly TextBlock _measure = new() { Classes = { "task-row-measure" } };
        /// <summary>The row's tooltip body, held rather than re-set: assigning a new tooltip closes the one on
        /// screen, and a rate that updates every 500 ms would dismiss itself mid-read.</summary>
        private readonly TextBlock _tip = new() { MaxWidth = 560, TextWrapping = TextWrapping.Wrap };
        private readonly Button _cancel = StripButton();
        private readonly Button _retry = StripButton();
        private readonly Button _dismiss = StripButton();
        private readonly StackPanel _actions = new()
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 3,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        public TaskRowView(TaskQueue.Item item, Action cancel, Action retry, Action dismiss)
        {
            _item = item;
            _title.Inlines = new InlineCollection { _caption, _failure };
            _failure.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("Hub.DangerText"));
            _cancel.Click += (_, _) => cancel();
            _retry.Click += (_, _) => retry();
            _dismiss.Click += (_, _) => dismiss();
            _actions.Children.Add(_cancel);
            _actions.Children.Add(_retry);
            _actions.Children.Add(_dismiss);
            Control = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 4,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Children = { _title, _bar, _measure },
                    },
                    _actions,
                },
            };
            Grid.SetColumn(_actions, 1);
            ToolTip.SetTip(Control, _tip);
            ToolTip.AddToolTipOpeningHandler(Control, (_, _) => Update());
            Update();
        }

        public Control Control { get; }

        public TaskQueue.Item Bound => _item;

        public void Update()
        {
            var failed = _item.State == TaskQueue.Phase.Failed;
            _caption.Text = failed ? _item.Title + " · " : _item.TitleWithPhase;
            _failure.Text = failed ? _item.PhaseText : "";
            _bar.IsVisible = !failed;
            UpdateProgressBar(_bar, _item);
            if (failed)
            {
                var relative = _item.FailedAt is { } failedAt
                    ? HubStrings.FormatRelativeTime(DateTimeOffset.Now - failedAt)
                    : null;
                var summary = _item.FailureSummary;
                _measure.Text = (relative, summary) switch
                {
                    ({ Length: > 0 } r, { Length: > 0 } s) => r + " · " + s,
                    ({ Length: > 0 } r, _) => r,
                    (_, { Length: > 0 } s) => s,
                    _ => "",
                };
                _measure.IsVisible = _measure.Text.Length > 0;
            }
            else
            {
                _measure.Text = _item.MeasureText;
                _measure.IsVisible = true;
            }
            // Keep the tooltip installed so hovering a live download survives progress updates.
            _tip.Text = _item.TooltipText;
            // Read button labels on every repaint so a surviving row follows language changes.
            _cancel.Content = HubStrings.Get("Cancel");
            _retry.Content = HubStrings.Get("TaskRetry");
            _dismiss.Content = HubStrings.Get("TaskDismiss");
            // A finished row keeps no cancel: there is nothing left to stop, and a button that answers to
            // nothing is the thing this shell already refused to do in the version picker.
            _cancel.IsVisible = _item.CanCancel;
            // A cancelled row used to get *neither* button — no retry and no dismiss — which left it as a
            // row nothing could act on or remove (it only ever left on the next Enqueue's cleanup). Cancel
            // settles work the same way failure does, and both settle states offer the same two ways out.
            _retry.IsVisible = _item.Retryable && _item.State is (TaskQueue.Phase.Failed or TaskQueue.Phase.Cancelled);
            _dismiss.IsVisible = _item.State is TaskQueue.Phase.Failed or TaskQueue.Phase.Cancelled;
            _actions.IsVisible = _cancel.IsVisible || _retry.IsVisible || _dismiss.IsVisible;
        }

        private static Button StripButton() => new()
        {
            Classes = { "strip" },
            Margin = new Thickness(0),
            Padding = new Thickness(5, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
    }

    private HubStorageLayout StorageLayout(string root)
        => _checkStorageLayout is { } fixture
            ? fixture with { DataRoot = Path.GetFullPath(root) }
            : _preferences.LegacyProfileImportCompleted
                ? HubStorageLayout.Resolve(root) with { LegacySource = null }
                : HubStorageLayout.Resolve(root);

    /// <summary>
    /// Switches the data root. **Deliberately does not rebuild the window** — the WPF version news
    /// up a <c>MainWindow</c> and closes the old one because its state, pages, and log are all bound
    /// to the root. Here we only rebuild <see cref="HubWorkspace"/> and drop the page cache: pages
    /// hold workspace references, and after a root switch the old selections (selected project,
    /// device list, expanded new-project panel) should be invalid anyway.
    ///
    /// The payoff: switching the data root no longer depends on the shell shape, so we don't have
    /// to wait for the main window shape to be finalized.
    /// </summary>
    /// <returns>Whether it actually switched. Does nothing when the target equals the current
    /// root.</returns>
    internal async Task<bool> SwitchDataRootAsync(string directory, bool migrate = true)
    {
        // Switching is forbidden while an operation is running: the operation holds the old root's
        // downloader, log, and toolchain directories, and switching mid-run would make it write into
        // a directory that no longer belongs to the current session.
        if (_workspace.IsBusy || _chat.ActiveSessionCount > 0 || _chat.QueuedWakeCount > 0
            || TaskQueue.Instance.ActiveCount > 0)
        {
            throw new InvalidOperationException(HubStrings.Get("WaitForOperation"));
        }

        var path = Path.GetFullPath(directory);
        if (path.Equals(_workspace.Store.Root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _ = StorageLayout(path);
        var source = _workspace;
        var layout = StorageLayout(source.Store.Root);
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<HubPreferences>(
            System.Text.Json.JsonSerializer.Serialize(_preferences))!;
        var completed = false;
        var item = TaskQueue.Instance.Enqueue("data:relocate", migrate ? "TaskRelocateData" : "TaskSwitchData", path,
            async (task, token) =>
            {
                SetRelocationInputsEnabled(false);
                CloseSettings();
                CloseNewWorkspace();
                using var pausedLog = migrate ? source.Log.PauseWrites() : null;
                try
                {
                    var progress = new Progress<DownloadProgress>(reading =>
                    {
                        if (task.State == TaskQueue.Phase.Running) task.ReportBytes(reading);
                    });
                    await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        PreferencesStore.VerifyDirectory(path);
                        if (!_isolatedAuthForChecks)
                        {
                            var secrets = AxmolHub.Agent.SecretStoreFactory.Create(layout);
                            AxmolHub.Agent.SecretStoreFactory.PrepareAuthentication(layout, secrets);
                            ProviderSettingsMigration.Import(layout);
                        }
                        using var indexGate = source.Store.LockIndex();
                        using var transfer = migrate ? DataRootTransfer.Copy(source.Store.Root, path, token, progress) : null;
                        token.ThrowIfCancellationRequested();
                        // The commit is short and non-cancellable. No thread-affine lease crosses an await.
                        Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            task.SealCancellation();
                            task.MarkFinalizing();
                        }).GetAwaiter().GetResult();
                        var originalState = source.Store.Load();
                        var relocatedState = source.Store.Load();
                        if (migrate)
                        {
                            relocatedState.RelocatePaths(source.Store.Root, path);
                            snapshot.ProjectDirectory = DataRootTransfer.RebasePath(snapshot.ProjectDirectory, source.Store.Root, path);
                        }
                        snapshot.DataRoot = path;
                        snapshot.LegacyProfileImportCompleted = true;
                        try
                        {
                            if (migrate) source.Store.Save(relocatedState);
                            _preferencesStore.Save(snapshot);
                        }
                        catch
                        {
                            if (migrate) source.Store.Save(originalState);
                            throw;
                        }
                        transfer?.Commit();
                    }, token);
                    _preferences.DataRoot = snapshot.DataRoot;
                    _preferences.LegacyProfileImportCompleted = snapshot.LegacyProfileImportCompleted;
                    _preferences.ProjectDirectory = snapshot.ProjectDirectory;
                    var nextWorkspace = new HubWorkspace(path, _preferences, _preferencesStore, StorageLayout(path).AuthRoot);
                    if (migrate) source.Log.RedirectTo(nextWorkspace.Log);
                    ReplaceWorkspace(nextWorkspace);
                    completed = true;
                    ShowFeedback(UserFeedback.Success(HubStrings.Get("DataChanged"), "data-root-changed"));
                }
                finally { SetRelocationInputsEnabled(true); }
            }, kind: TaskQueue.TaskKind.Mutating, retryable: false, exclusive: true, getFailureLog: () => source.Log);
        if (item is null) throw new InvalidOperationException(HubStrings.Get("WaitForOperation"));
        await item.Completion;
        if (item.Fault is { } fault) throw fault;
        return completed;
    }

    private bool _relocatingData;

    private void SetRelocationInputsEnabled(bool enabled)
    {
        _relocatingData = !enabled;
        // Keep the title bar, status strip and queue popup alive, but freeze data-writing surfaces.
        Sidebar.IsEnabled = enabled;
        PageHost.IsEnabled = enabled;
        InspectorHost.IsEnabled = enabled;
        InspectorExpandContent.IsEnabled = enabled;
        AssistantNewButton.IsEnabled = enabled;
        GlobalSearchButton.IsEnabled = enabled;
        ConversationTitleZone.IsEnabled = enabled;
        SyncNavigationHistoryButtons();
    }

    private void ReplaceWorkspace(HubWorkspace next)
    {
        _workspace.Dispose();
        _workspace = next;
        _workspace.Owner = this;
        _browserHistory = new BrowserHistoryStore(next.Store.Root);

        // Events are wired on the new instance, so re-subscribing here won't append the log twice.
        WireWorkspace();

        // The settings card is not in the page cache, so the line below would not drop it — and a card built
        // against the old workspace would keep answering for a data root nobody is looking at. Close it and let
        // the next gear press rebuild it against the new one. The category is the shell's to keep: which row
        // you were reading is a fact about the reader, not about the directory.
        CloseSettings(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseGlobalSearch(restoreFocus: false);
        CloseChatDetailsDrawer(animate: false);
        _recentWorkspaceFiles.Clear();
        _paletteFileCatalog = null;
        _settings = null;

        // Old pages hold the old workspace and must be dropped wholesale; the next NavigateTo will
        // reconstruct them.
        _pages.Clear();

        // Conversations live under the data root; providers remain in the fixed user profile. Rebuild the assistant
        // for the new one and the page (if it was ever built) dropped with it — otherwise the assistant would
        // keep listing the previous root's conversations and saving new ones into a directory that is no
        // longer current. Rebuilding rather than re-pointing mirrors how the pages are handled.
        _chat.Dispose();
        _chat = new ChatWorkspace(StorageLayout(next.Store.Root));
        ChatDetailsDrawer.Bind(_chat);
        WireChatSeams();
        WireChatRuns();
        UpdateChatRunsStatus();
        // The pane may be living in the window-wide overlay, and it belongs to the panel about to be dropped:
        // left there, a dead workspace's plan would keep covering a page that can no longer produce one.
        RestoreInspector();
        _chatPanel = null;
        // …and the same for the pane itself. `RestoreInspector` only acts on the overlay, so without this the
        // dropped panel's pane stays hosted in the column: the next `NavigateTo` repaints the column from the new
        // root, finds a pane already there, and shows the previous data root's plan under a conversation that has
        // no idea it exists. Which tab and which plan turn go back to the defaults for the same reason — they were
        // answers about a transcript that is gone.
        SetInspectorPane(null);
        _inspectorTab = "plan";
        _inspectorTurn = -1;

        // The conversation sidebar holds the old workspace; rebuild it for the new one.
        _chatSidebar = BuildChatSidebar();
        ChatSidebarHost.Content = _chatSidebar;

        // The log panel holds the previous root's content; leaving it would point people at a
        // directory no one is looking at anymore.
        ClearActivityLog();
        ShowLog(false);

        InitializeChrome();
        ResetNavigationHistory();
        NavigateTo(_currentKey);
    }

    /// <summary>The language in settings. <see cref="PageShots"/> relies on it to switch back after
    /// changing language.</summary>
    internal string PreferredLanguage => _preferences.Language;

    /// <summary>
    /// Switches language and repaints the UI immediately. This is the same path as picking a
    /// language in the settings page dropdown; only the caller changes from a person to
    /// <c>--smoke-pages</c>.
    ///
    /// **Writes the settings file**: language is a user preference, and not persisting it would
    /// diverge from the current selection in the settings page. Point <c>--preferences</c> at a
    /// temporary file to avoid touching the user's own.
    /// </summary>
    internal void UseLanguage(string language)
    {
        _preferences.Language = language;
        _preferencesStore.Save(_preferences);
        HubStrings.Apply(language, Application.Current!);
        ApplyLanguage();
    }

    /// <summary>
    /// Switches theme: write settings → apply the variant → sync any cached settings picker. The **single
    /// owner** of that sequence — the settings page's picker and the bottom menu's appearance items are two
    /// views of it. Same order as <see cref="UseLanguage"/> (persist first), for the same reason: a failed
    /// write must leave the UI untouched rather than showing a theme the settings file doesn't have — it
    /// would silently revert on the next launch.
    ///
    /// DynamicResource tokens re-resolve on their own across windows, while the cached <see cref="SettingsPage"/>
    /// dropdown holds imperative selection state and must be synced explicitly.
    /// </summary>
    /// <returns>Null on success; the error message on failure (the caller decides how to show it).</returns>
    internal string? UseTheme(string theme)
    {
        theme = HubTheme.Normalize(theme);
        var previous = ThemeService.Current;
        if (theme == previous)
        {
            return null;
        }

        try
        {
            _preferences.Theme = theme;
            _preferencesStore.Save(_preferences);
            ThemeService.Apply(theme);
            _settings?.SyncThemeSelection(theme);
            return null;
        }
        catch (Exception ex)
        {
            // On failure, revert, otherwise the UI would show a theme that disagrees with the settings file.
            _preferences.Theme = previous;
            ThemeService.Apply(previous);
            _settings?.SyncThemeSelection(previous);
            return ex.Message;
        }
    }

    private void InitializeNavigationView()
    {
        NavigationViewButton.Click += (_, _) =>
        {
            if (FlyoutBase.GetAttachedFlyout(NavigationViewButton) is MenuFlyout { IsOpen: true } open)
            {
                open.Hide();
                return;
            }

            var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            foreach (var (view, label, description) in new[]
                     {
                         (NavigationViews.Workbench, "NavigationWorkbench", "NavigationWorkbenchDescription"),
                         (NavigationViews.WorkbenchPlus, "NavigationWorkbenchPlus", "NavigationWorkbenchPlusDescription"),
                         (NavigationViews.GeneralAi, "NavigationGeneralAi", "NavigationGeneralAiDescription"),
                     })
            {
                var header = new StackPanel { Spacing = 2, MinWidth = 210 };
                header.Children.Add(new TextBlock { Text = HubStrings.Get(label), FontWeight = FontWeight.SemiBold });
                var detail = new TextBlock { Text = HubStrings.Get(description), FontSize = 11 };
                detail.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextSecondary"));
                header.Children.Add(detail);
                var item = new MenuItem { Header = header, IsChecked = _preferences.NavigationView == view,
                    ToggleType = MenuItemToggleType.CheckBox };
                item.Click += (_, _) =>
                {
                    menu.Hide();
                    SelectNavigationView(view);
                };
                menu.Items.Add(item);
            }
            FlyoutBase.SetAttachedFlyout(NavigationViewButton, menu);
            FlyoutBase.ShowAttachedFlyout(NavigationViewButton);
        };
        SyncNavigationView();
    }

    internal void SelectNavigationView(string view)
    {
        view = NavigationViews.Normalize(view);
        if (_preferences.NavigationView == view) return;
        CloseNewWorkspace(restoreFocus: false);
        CloseGlobalSearch(restoreFocus: false);
        _preferences.NavigationView = view;
        SyncNavigationView();
        if (!NavigationViews.ShowsWorkbench(view) && _currentKey != "Assistant") NavigateTo("Assistant");
        else if (!NavigationViews.ShowsAssistant(view) && _currentKey == "Assistant") NavigateTo("Projects");
        SyncNavigationHistoryButtons();
        _preferencesStore.Save(_preferences);
    }

    private void SyncNavigationView()
    {
        var view = NavigationViews.Normalize(_preferences.NavigationView);
        var workbench = NavigationViews.ShowsWorkbench(view);
        NavProjects.IsVisible = workbench;
        NavInstalls.IsVisible = workbench;
        NavToolchains.IsVisible = workbench;
        AssistantNavRow.IsVisible = NavigationViews.ShowsAssistant(view);
        NavigationViewLabel.Text = HubStrings.Get(view switch
        {
            NavigationViews.Workbench => "NavigationWorkbench",
            NavigationViews.GeneralAi => "NavigationGeneralAi",
            _ => "NavigationWorkbenchPlus",
        });
        ToolTip.SetTip(NavigationViewButton,
            $"{HubStrings.Get("NavigationViewTip")} · v{HubReleaseInfo.DisplayVersion}");
        if (_chatSidebar is not null)
        {
            var nextProjectsAction = view == NavigationViews.WorkbenchPlus ? (Action?)OpenNewWorkspace : null;
            if (!Equals(_chatSidebar.WorkspaceProjectsRequested, nextProjectsAction))
            {
                _chatSidebar.WorkspaceProjectsRequested = nextProjectsAction;
                _chatSidebar.Reload();
            }
        }
    }

    /// <summary>
    /// Shows/hides the bottom entry's popup. Built fresh on every open: labels follow the UI language
    /// and exactly one checkmark tracks <see cref="ThemeService.Current"/> with no sync machinery.
    /// </summary>
    private void ToggleBottomMenu()
    {
        if (BottomMenuFlyout is { IsOpen: true } open)
        {
            open.Hide();
            return;
        }

        FlyoutBase.SetAttachedFlyout(BottomMenuButton, BuildBottomMenu());
        FlyoutBase.ShowAttachedFlyout(BottomMenuButton);
    }

    private void ToggleLogActionsMenu()
    {
        if (LogActionsFlyout is { IsOpen: true } open)
        {
            open.Hide();
            return;
        }

        FlyoutBase.SetAttachedFlyout(LogActionsButton, BuildLogActionsMenu());
        FlyoutBase.ShowAttachedFlyout(LogActionsButton);
    }

    private MenuFlyout BuildLogActionsMenu(bool includeSelectionCopy = false)
    {
        var menu = new MenuFlyout
        {
            Placement = includeSelectionCopy ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedRight,
        };
        if (includeSelectionCopy)
        {
            var selectionCopy = new MenuItem
            {
                Header = HubStrings.Get("CopyMessage"),
                InputGesture = new KeyGesture(Key.C,
                    OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control),
            };
            selectionCopy.Click += (_, _) => ActivityLog.Copy();
            menu.Opened += (_, _) => selectionCopy.IsEnabled = ActivityLog.CanCopy;
            menu.Items.Add(selectionCopy);
            menu.Items.Add(new Separator());
        }

        var copy = new MenuItem { Header = HubStrings.Get("CopyError") };
        copy.Click += async (_, _) =>
        {
            menu.Hide();
            var retained = ReadRetainedLog();
            var text = _workspace.LastError.Length == 0 || (_workspace.LastFailureInLog && retained.Length > 0)
                ? retained
                : _workspace.LastError;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        };
        menu.Items.Add(copy);

        var open = new MenuItem { Header = HubStrings.Get("OpenLogs") };
        open.Click += (_, _) =>
        {
            menu.Hide();
            _workspace.Open(_workspace.Log.Folder);
        };
        menu.Items.Add(open);

        var clear = new MenuItem { Header = HubStrings.Get("ClearLog") };
        clear.Click += (_, _) =>
        {
            menu.Hide();
            ClearActivityLog();
        };
        menu.Items.Add(clear);
        return menu;
    }

    /// <summary>
    /// The bottom entry's popup: Settings, Appearance, Check for updates, About and Exit. Appearance opens the two
    /// questions it answers, Language and Theme, and each of those opens its own answers. Every row is one
    /// line: a name, and a tick when it is the answer in force. Built fresh on every open, so the labels follow
    /// the UI language and exactly one tick per question is drawn without any sync machinery.
    ///
    /// Two levels rather than six flat rows: this popup is a switchboard, and which language and which theme are
    /// in force is not what a reader opens it for — it is what they come back to change, so the answers sit one
    /// step in and the questions stay visible. (Avalonia 12 has no <c>MenuFlyoutItem</c> family: the flyout hosts
    /// <see cref="MenuItem"/>s directly, and a MenuItem with children <em>is</em> the submenu.)
    ///
    /// Ticks are drawn inside the row rather than by a toggle column — the column parks its marker left of the
    /// row's own icon and the two read as one glyph doing a job twice. Same reasoning, and the same shape, as
    /// the composer's permission menu (<c>ChatPanel.BuildPermissionHeader</c>). <c>IsChecked</c> is still set, so
    /// the state lives on the item and not only in its pixels, and no radio group has to be re-synced by hand.
    /// </summary>
    internal MenuFlyout BuildBottomMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };

        var settings = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Settings", HubStrings.Get("Settings"), current: false),
        };
        settings.Click += (_, _) =>
        {
            menu.Hide();
            OpenSettings();
        };
        menu.Items.Add(settings);

        var appearance = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Contrast", HubStrings.Get("Appearance"), current: false),
            Tag = MenuRowTag.Appearance,
        };

        var language = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Globe", HubStrings.Get("Language"), current: false),
            Tag = MenuRowTag.Language,
        };
        foreach (var (tag, display) in SettingsPage.LanguageChoices)
        {
            var current = tag == HubStrings.Language;
            var item = new MenuItem
            {
                // No glyph: the name is written in its own script, which is the whole sentence, and the tick
                // says which one is in force.
                Header = MenuRow.Build(null, display, current),
                IsChecked = current,
                Tag = tag,
            };
            item.Click += (_, _) =>
            {
                // Hide first: UseLanguage repaints the trigger block this popup is anchored to, and a flyout
                // whose anchor was rewritten underneath it is a flyout that has to be dismissed by hand.
                menu.Hide();
                UseLanguage(tag);
            };
            language.Items.Add(item);
        }

        var theme = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Sun", HubStrings.Get("Theme"), current: false),
            Tag = MenuRowTag.Theme,
        };
        foreach (var value in HubTheme.All)
        {
            var current = value == ThemeService.Current;
            var item = new MenuItem
            {
                Header = MenuRow.Build(null, HubStrings.Get(SettingsPage.ThemeTextKey(value)), current),
                IsChecked = current,
                Tag = value,
            };
            item.Click += (_, _) =>
            {
                var error = UseTheme(value);
                if (error is null)
                {
                    menu.Hide();
                    return;
                }

                // A switch that failed and rolled back must leave the menu up: the reader asked for something
                // that did not happen, and closing the surface they asked from hides the reason. The tick stays
                // on the theme that is actually current, because this whole menu is rebuilt on the next open.
                ShowFeedback(UserFeedback.Error(error, "theme-change"));
            };
            theme.Items.Add(item);
        }

        appearance.Items.Add(language);
        appearance.Items.Add(theme);
        menu.Items.Add(appearance);

        var checkForUpdates = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Refresh", HubStrings.Get("CheckForUpdates"), current: false),
            Tag = MenuRowTag.CheckForUpdates,
            IsEnabled = !_checkingForUpdates && UpdateService.Instance.Download == UpdateService.DownloadState.None,
        };
        checkForUpdates.Click += async (_, _) =>
        {
            menu.Hide();
            await CheckForUpdatesFromMenuAsync();
        };
        menu.Items.Add(checkForUpdates);

        var userGuide = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Guide", HubStrings.Get("UserGuideMenu"), current: false),
            Tag = MenuRowTag.UserGuide,
        };
        userGuide.Click += (_, _) =>
        {
            menu.Hide();
            OpenUserGuide();
        };
        menu.Items.Add(userGuide);

        var about = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Info", HubStrings.Get("AboutMenu"), current: false),
            Tag = MenuRowTag.About,
        };
        about.Click += async (_, _) =>
        {
            menu.Hide();
            await App.ShowAboutAsync(this);
        };
        menu.Items.Add(about);

        menu.Items.Add(new Separator());
        var exit = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Exit", HubStrings.Get("TrayExit"), current: false),
            Tag = MenuRowTag.Exit,
        };
        exit.Click += (_, _) =>
        {
            menu.Hide();
            RequestExit();
        };
        menu.Items.Add(exit);
        return menu;
    }

    /// <summary>Checks in place without opening settings or pressing the download/restart action.</summary>
    private async Task CheckForUpdatesFromMenuAsync()
    {
        var service = UpdateService.Instance;
        if (_checkingForUpdates || service.Download != UpdateService.DownloadState.None) return;

        const string progressKey = "menu-update-checking";
        _checkingForUpdates = true;
        ShowFeedback(UserFeedback.Info(HubStrings.Get("CheckingUpdate"), progressKey));
        UpdateService.CheckOutcome outcome;
        try
        {
            outcome = await service.CheckAsync();
        }
        finally
        {
            _checkingForUpdates = false;
            var progress = _toasts.FirstOrDefault(toast => toast.Feedback.Key == progressKey);
            if (progress is not null) RemoveToast(progress);
        }

        const string resultKey = "menu-update-result";
        var feedback = outcome.Result switch
        {
            UpdateService.CheckResult.UpdateAvailable => UserFeedback.Success(
                string.Format(HubStrings.Get("UpdateReady"), service.PendingVersion), resultKey),
            UpdateService.CheckResult.UpToDate => UserFeedback.Success(HubStrings.Get("UpdateUpToDate"), resultKey),
            UpdateService.CheckResult.NotInstalled => UserFeedback.Info(HubStrings.Get("UpdateNotInstalled"), resultKey),
            _ => UserFeedback.Error(HubStrings.Get("UpdateFailed"), resultKey),
        };
        var previous = _toasts.FirstOrDefault(toast => toast.Feedback.Key == resultKey);
        if (previous is not null) RemoveToast(previous);
        ShowFeedback(feedback);
    }

    private void OpenUserGuide()
    {
        var url = App.UserGuideUrl;
        if (!UrlLauncher.TryOpen(url))
        {
            ShowFeedback(UserFeedback.Info(HubStrings.Get("AuthNoBrowserLink") + url, "user-guide-link"));
        }
    }

    /// <summary>The <c>Tag</c>s the bottom menu's own rows carry, so the self-check finds a question by what it
    /// is rather than by where it happens to sit. Kept distinct from the leaf tags — a theme value and a
    /// language tag are data, and a parent row answering to one of them would be found twice.</summary>
    internal static class MenuRowTag
    {
        internal const string Appearance = "menu:appearance";
        internal const string Language = "menu:language";
        internal const string Theme = "menu:theme";
        internal const string CheckForUpdates = "menu:check-for-updates";
        internal const string UserGuide = "menu:user-guide";
        internal const string About = "menu:about";
        internal const string Exit = "menu:exit";
    }

    /// <summary>Recomputes all **imperatively** written copy after a language change (DynamicResource
    /// doesn't cover them).</summary>
    internal void ApplyLanguage()
    {
        // InitializeChrome also rewrites the chrome tooltips (gear + bottom text block), so a language
        // switch reaches them.
        InitializeChrome();
        _chatSidebar?.Reload();
        UpdatePageTitle();
        UpdateChatRunsStatus();
        // Same for the task slot, and for the rows if the popover happens to be open: every one of those
        // strings is composed in code from a key.
        UpdateTaskSlot();
        SyncMacComputerPermissions();

        foreach (var page in _pages.Values)
        {
            // The assistant's copy is written in code (it composes values), so it only follows a language
            // switch if it is told to.
            if (page is ChatPanel chat)
            {
                chat.Reload();
            }
        }

        // Copy computed in code inside workspace-bound pages — including the settings overlay, which subscribes
        // to _workspace.Changed in its constructor — must all be recomputed once here.
        _workspace.Refresh();

        // Switching language is the second moment to warn about fonts — and the more accurate one:
        // the user has actively chosen Chinese, and only now will they actually see boxes. Do it
        // last — recompute the UI copy first, so when the user dismisses the dialog they see the
        // fully switched UI rather than a half-new, half-old one.
        CjkFontNotifier.NotifyIfNeeded(this);
    }

    private void OnNavigated(RadioButton button, string name)
    {
        if (button.IsChecked == true)
        {
            NavigateTo(name);
        }
    }

    /// <summary>Guards the retained log tail: the output pump writes it from a worker thread while the drain reads
    /// it from the UI thread.</summary>
    private readonly object _logGate = new();
    private readonly StringBuilder _logText = new();
    private readonly Queue<LogDiagnostic> _logDiagnostics = new();
    private LogDiagnostic[] _paintedLogDiagnostics = [];
    private readonly record struct LogDiagnostic(long Start, long End, HubLog.Level Level);
    private long _logHead;
    private long _paintedLogHead;
    private ScrollViewer? _logScroll;
    private bool _logFollowing = true;
    private bool _logRefreshing;
    private int _logRefreshVersion;

    private bool _activityLogInitialized;

    private void InitializeActivityLog()
    {
        if (_activityLogInitialized) return;
        _activityLogInitialized = true;

        ActivityLog.Options.EnableHyperlinks = false;
        ActivityLog.Options.EnableEmailHyperlinks = false;
        ActivityLog.Options.AcceptsTab = false;
        ActivityLog.Options.AllowScrollBelowDocument = false;
        ActivityLog.Options.CutCopyWholeLine = false;
        ActivityLog.Document.UndoStack.SizeLimit = 0;
        // Pad the text area inside the scroll viewer so both scrollbars sit flush against the log frame.
        ActivityLog.TextArea.Margin = new Thickness(8, 6, 8, 6);
        CodeSurface.ApplySelection(ActivityLog, "Hub.Selection");
        ActivityLog.TextArea.TextView.LineTransformers.Add(new LogColors(this));
        ActivityLog.TextArea.TextView.AddHandler(PointerPressedEvent, OnActivityLogPointerPressed, RoutingStrategies.Tunnel);
        ActivityLog.ActualThemeVariantChanged += (_, _) => ActivityLog.TextArea.TextView.Redraw();
        ActivityLog.TemplateApplied += (_, e) =>
        {
            if (_logScroll is not null) _logScroll.ScrollChanged -= OnActivityLogScrollChanged;
            _logScroll = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
            if (_logScroll is not null)
            {
                // Reserve dedicated scrollbar rows and columns so always-visible bars never obscure log text.
                _logScroll.AllowAutoHide = false;
                _logScroll.ScrollChanged += OnActivityLogScrollChanged;
            }
        };
        // Keep caret/selection changes during a drain from moving the restored reading position.
        ActivityLog.AddHandler(Control.RequestBringIntoViewEvent, (_, e) =>
        {
            if (_logRefreshing) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        ActivityLog.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.End || e.KeyModifiers != KeyModifiers.Control) return;
            _logFollowing = true;
            ActivityLog.CaretOffset = ActivityLog.Document.TextLength;
            ActivityLog.TextArea.ClearSelection();
            _logScroll?.ScrollToEnd();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private bool TryGetActivityLogDiagnostic(PointerEventArgs e, out LogDiagnosticLocation location)
    {
        location = default;
        var position = ActivityLog.GetPositionFromPoint(e.GetPosition(ActivityLog));
        if (position is null || position.Value.Line < 1 || position.Value.Line > ActivityLog.Document.LineCount)
            return false;
        var docLine = ActivityLog.Document.GetLineByNumber(position.Value.Line);
        if (docLine.Length == 0) return false;
        var lineText = ActivityLog.Document.GetText(docLine);
        return HubLog.TryParseDiagnosticLocation(lineText, out location);
    }

    private void OnActivityLogPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(ActivityLog.TextArea.TextView).Properties.IsLeftButtonPressed)
            return;
        if (!TryGetActivityLogDiagnostic(e, out var location))
            return;

        e.Handled = true;
        OpenActivityLogDiagnostic(location);
    }

    private string? ResolveActivityLogDiagnosticPath(string rawPath)
    {
        try
        {
            if (Path.IsPathRooted(rawPath))
            {
                var full = Path.GetFullPath(rawPath);
                return File.Exists(full) ? full : null;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        foreach (var root in EnumerateDiagnosticSearchRoots())
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(root, rawPath));
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        return null;
    }

    private IEnumerable<string> EnumerateDiagnosticSearchRoots()
    {
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);

        bool Accept(string? root) => !string.IsNullOrWhiteSpace(root) && seen.Add(root);

        if (Accept(_workspace.BuildingProjectPath)) yield return _workspace.BuildingProjectPath!;
        if (Accept(_workspace.SelectedProject?.Path)) yield return _workspace.SelectedProject!.Path;
        if (Accept(_chat.ActiveWorkspaceRoot)) yield return _chat.ActiveWorkspaceRoot!;
        foreach (var project in _workspace.State.Projects)
            if (Accept(project.Path)) yield return project.Path;
        foreach (var engine in _workspace.State.Engines)
            if (Accept(engine.Path)) yield return engine.Path;
    }

    private void OpenActivityLogDiagnostic(LogDiagnosticLocation location)
    {
        var fullPath = ResolveActivityLogDiagnosticPath(location.FilePath);
        if (fullPath is null)
        {
            ShowFeedback(UserFeedback.Warning(
                string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("LogDiagnosticFileNotFound"), location.FilePath),
                "log-diagnostic-open:" + location.FilePath));
            return;
        }

        var binding = _workspace.EffectiveEditor();
        if (binding is { Preset.Id: CodeEditors.BuiltInId })
        {
            OpenActivityLogFileInBuiltInEditor(fullPath, location.Line, location.Column);
            return;
        }

        if (binding is not null)
        {
            try
            {
                _workspace.OpenFileInExternalEditor(binding, fullPath, location.Line, location.Column);
            }
            catch (Exception ex)
            {
                ShowFeedback(UserFeedback.Error(ex.Message, "log-diagnostic-open"));
            }
            return;
        }

        OpenPath(fullPath);
    }

    private void OpenActivityLogFileInBuiltInEditor(string fullPath, int? line, int? column)
    {
        var conversationId = _chat.ActiveConversation?.Id ?? "";
        var root = _chat.ActiveWorkspaceRoot;
        var activeScope = _chat.EditorScopeFor(conversationId, root);
        var inActiveScope = WorkspacePaths.ResolveRead(activeScope.Sandbox, fullPath, activeScope.Guards).IsAllowed;
        var directory = Path.GetDirectoryName(fullPath);
        Func<WorkspaceToolScope> scopeFor = inActiveScope
            ? () => _chat.EditorScopeFor(conversationId, root)
            : () => _chat.WorkspaceOnlyScope(directory);

        _ = OpenWorkspaceFileOrDefaultAsync(
            fullPath,
            scopeFor,
            line,
            column,
            recordNavigationHistory: true);
    }

    private sealed class LogColors(MainWindow owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0) return;
            var offset = owner._paintedLogHead + line.Offset;
            var diagnostics = owner._paintedLogDiagnostics;
            // Absolute offsets keep the retained ranges valid when the UI trims the head.
            int low = 0, high = diagnostics.Length;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (diagnostics[mid].End <= offset) low = mid + 1;
                else high = mid;
            }
            if (low < diagnostics.Length && diagnostics[low].Start <= offset)
            {
                var key = diagnostics[low].Level == HubLog.Level.Error ? "Hub.DangerText" : "Hub.LogWarning";
                if (Application.Current?.TryGetResource(key, owner.ActivityLog.ActualThemeVariant, out var value) == true
                    && value is IBrush brush)
                    ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(brush));
            }
        }
    }

    private void OnActivityLogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // An expanding extent (or a resized drawer) is layout, not a request to stop following.
        if (_logRefreshing || _logScroll is null || e.OffsetDelta.Y == 0
            || e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) return;
        _logFollowing = _logScroll.Extent.Height - _logScroll.Viewport.Height - _logScroll.Offset.Y <= 1;
    }

    /// <summary>How often the box is repainted while the drawer is open. A per-line drain is the bug this timer
    /// exists to stop, so the interval is the cost: five writes a second whatever the line rate.</summary>
    private readonly DispatcherTimer _logDrain = new() { Interval = TimeSpan.FromMilliseconds(200) };

    /// <summary>The current retained tail, even while the hidden editor is not being updated.</summary>
    private string ReadRetainedLog()
    {
        lock (_logGate) return _logText.ToString();
    }

    private void WireWorkspace()
    {
        // The output pump only updates the bounded tail. DrainActivityLog applies batches to the editor
        // on the UI thread, and only while the drawer is open.
        _workspace.Log.Written += (line, level) =>
        {
            // Git's machine-readable output uses NUL record separators. Render them as line breaks
            // in the drawer without changing the captured process output or the on-disk log.
            line = line.TrimEnd('\0').Replace('\0', '\n');
            lock (_logGate)
            {
                var offset = _logHead + _logText.Length;
                if (level != HubLog.Level.Info) _logDiagnostics.Enqueue(new(offset, offset + line.Length + 1, level));
                _logText.Append(line).Append('\n');
                if (_logText.Length > 120000)
                {
                    var removed = _logText.Length - 80000;
                    _logText.Remove(0, removed);
                    _logHead += removed;
                    while (_logDiagnostics.TryPeek(out var diagnostic) && diagnostic.End <= _logHead)
                        _logDiagnostics.Dequeue();
                }
            }
        };
        _logDrain.Tick += (_, _) => DrainActivityLog();

        _workspace.StatusChanged += ApplyWorkspaceStatus;

        // Nothing here disables a surface while work runs, and nothing here announces it either: the strip's
        // cancel reads the queue itself (UpdateTaskSlot), which is the single place that knows whether there
        // is a change to stop. The gate answers a refused press with a sentence instead of grey.

        _workspace.BuildStarted += () =>
        {
            if (!LogBody.IsVisible) ShowLog(true, scrollToEnd: true);
        };
        _workspace.Failed += () => ShowLog(true, scrollToEnd: true);
        _workspace.OpenWorkspaceRequested = path =>
        {
            if (OpenWorkspaceFolder(path) is { } verdict)
                throw new InvalidOperationException(WorkspaceRejectionMessage(verdict, path));
        };

    }

    /// <summary>
    /// The assistant page, for the shell self-check. Navigates to it first if needed (which also proves the
    /// lazy construction path works).
    /// </summary>
    internal ChatPanel OpenAssistant()
    {
        NavigateTo("Assistant");
        return _chatPanel!;
    }

    private Geometry? _maximizeGlyph;
    private Geometry? _restoreGlyph;

    /// <summary>
    /// The assistant's state, for the shell self-check to assert against — and to install a scripted chat
    /// client so the page can be verified with no network and no API key.
    /// </summary>
    internal ChatWorkspace Chat => _chat;

    /// <summary>Whether the assistant page is the one on screen.</summary>
    internal bool AssistantVisible => _currentKey == "Assistant";

    /// <summary>Whether the window is in front of the user: focused, and not minimized. Read live rather than
    /// cached, because a cached copy could become stale across a data-root switch or a recreated window.</summary>
    private bool WindowVisibleNow
        => _windowVisibleOverride ?? (IsActive && WindowState != WindowState.Minimized);

    /// <summary>The visibility answer used to suppress redundant system notifications while the user is already
    /// looking at the session that needs approval.</summary>
    internal AttentionVisibility AttentionNow => new(WindowVisibleNow, AssistantVisible);

    private void WireChrome()
    {
        // The task slot mirrors the queue. Marshalled because a transfer reports from whatever thread
        // its transport reports on, and the strip is owned by this one. Subscribed once — WireChrome only
        // runs from the constructor.
        TaskQueue.Instance.Changed += () => Dispatcher.UIThread.Post(UpdateTaskSlot);
        // The update's own phase is both surfaces' business — the slot counts the transfer, the sidebar
        // button is the fetch/restart — and it moves without the queue moving: a check that finds nothing
        // new, a cancel, a channel switch. One hop repaints both, so they can never disagree by a frame.
        UpdateService.Instance.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            UpdateTaskSlot();
            SyncUpdateAction();
        });
        TaskPopup.PlacementTarget = TaskSlot;
        TaskPopup.Placement = PlacementMode.BottomEdgeAlignedRight;
        TaskPopup.VerticalOffset = 6;
        TaskPopup.Opened += (_, _) => TaskSlot.Classes.Set("selected", true);
        TaskPopup.Closed += (_, _) => TaskSlot.Classes.Set("selected", false);
        InitializeChatDetails();
        TaskDismissAllButton.Click += (_, _) => TaskQueue.Instance.DismissSettled();
        // The holder is installed once, for the reason recorded on _taskSlotTip: only its text moves.
        ToolTip.SetTip(TaskSlot, _taskSlotTip);
        ToolTip.SetPlacement(TaskSlot, PlacementMode.Bottom);
        ToolTip.AddToolTipOpeningHandler(TaskSlot, (_, _) => UpdateTaskSlot());
        ToolTip.SetTip(StatusProgressHost, _statusProgressTip);
        ToolTip.SetPlacement(StatusProgressHost, PlacementMode.Top);
        // Separate tooltip visuals share the same text, since the track is no longer inside the hover lane.
        var trackTip = new TextBlock { MaxWidth = 560, TextWrapping = TextWrapping.Wrap };
        trackTip.Bind(TextBlock.TextProperty, _statusProgressTip.GetObservable(TextBlock.TextProperty));
        ToolTip.SetTip(StatusProgress, trackTip);
        ToolTip.SetPlacement(StatusProgress, PlacementMode.Top);
        // A quiet task may have produced no new output since its last repaint; refresh its elapsed clock.
        ToolTip.AddToolTipOpeningHandler(StatusProgressHost, (_, _) => UpdateTaskSlot());
        ToolTip.AddToolTipOpeningHandler(StatusProgress, (_, _) => UpdateTaskSlot());
        // What a restart would cut short: a Hub operation, or replies still being written in the
        // background. Both are the user's work, and neither gets destroyed by one stray click.
        RestartInterruptsWork = () => _workspace.IsBusy || _chat.ActiveSessionCount > 0;
        TaskSlot.Click += (_, _) => OnTaskSlotClicked();
        UpdateTaskSlot();

        CancelButton.Click += (_, _) => _workspace.Cancel();
        LogActionsButton.Click += (_, _) => ToggleLogActionsMenu();

        // Closing is forbidden while an operation is running (handled in WPF's Closing), otherwise
        // child processes would be left behind.
        Closing += (_, e) =>
        {
            // A Quit the platform started — Cmd+Q, the Dock's or the application menu's Quit, the system logging
            // out — must end the process, and refusing it in the wrong place cancels the whole shutdown (see
            // IsPlatformQuit). So it gets the same questions the close button asks, and the answer that ends the
            // run is an explicit Shutdown rather than a close: a hidden window never raises the last-window close
            // the lifetime's default OnLastWindowClose waits for.
            if (IsPlatformQuit(e.CloseReason))
            {
                switch (DecidePlatformQuit(e.CloseReason, _quitConfirmed, App.Options.IsAutomation,
                            _workspace.IsBusy, TaskQueue.Instance.ActiveCount,
                            _chat.ActiveSessionCount, CodeFileWindow.HasDirtyEditors(this)))
                {
                    case PlatformQuitVerdict.Quit:
                        return;
                    case PlatformQuitVerdict.CancelOperation:
                        e.Cancel = true;
                        RestoreForQuitQuestion();
                        _workspace.Cancel();
                        SetStatus(HubStrings.Get("Cancelling"));
                        return;
                    default:
                        e.Cancel = true;
                        RestoreForQuitQuestion();
                        _ = ConfirmPlatformQuitAsync();
                        return;
                }
            }

            // On Windows and macOS the close button hides the window instead of ending the run; see
            // ShouldHideOnCloseForCheck for why and for the automation / confirmed-quit exceptions. What brings
            // it back is the tray icon on Windows and the Dock icon (or Cmd-Tab) on macOS, wired in
            // MacDockActivation.
            if (ShouldHideOnClose(
                    OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), App.Options.IsAutomation,
                    _quitConfirmed, _trayCloseEnabled))
            {
                e.Cancel = true;
                Hide();
                return;
            }

            if (_workspace.IsBusy)
            {
                // An exclusive operation is mid-write and must not be left half-done: the close becomes a
                // cancel and the window stays. Unchanged from before the queue existed.
                e.Cancel = true;
                _workspace.Cancel();
                SetStatus(HubStrings.Get("Cancelling"));
                return;
            }

            if (_quitConfirmed || !NeedsQuitConfirmation() || App.Options.IsAutomation)
            {
                return;
            }

            e.Cancel = true;
            _ = ConfirmQuitAsync();
        };

        Closed += (_, _) => StopSleep();
        Closed += (_, _) => StopTaskbarProgress();
        Closed += (_, _) => _workspace.Dispose();
        Closed += (_, _) => _chat.Dispose();
        Closed += (_, _) => DisposeLocalPreviewServer();
        if (OperatingSystem.IsMacOS())
            Closed += (_, _) => MacUserNotifications.AuthorizationChanged -= SyncApprovalBadge;
        Closed += (_, _) => _attention.Dispose();
    }

    /// <summary>
    /// The conversation sidebar, built against the current chat workspace. It takes the preference store because
    /// which groups are folded is state the user left and expects back after a restart, and the status strip
    /// because re-pointing a workspace can fail on a fact about the disk — a folder that moved again while the
    /// dialog was open — and that answer belongs in the strip rather than in a card.
    /// </summary>
    private ChatSidebar BuildChatSidebar()
        => new(
            _chat,
            _preferencesStore,
            _preferences,
            statusReporter: ShowFeedback,
            openFolderRequested: () => _ = OpenWorkspaceFolderAsync(),
            cloneRepositoryRequested: OpenCloneRepository,
            workspaceProjectsRequested: NavigationViews.Normalize(_preferences.NavigationView) == NavigationViews.WorkbenchPlus
                ? OpenNewWorkspace : null)
        {
            WorkspaceOpenRequested = path => OpenWorkspaceWithFeedback(path, revealInspector: false),
            FindRequested = id =>
            {
                if (_chat.ActiveConversation?.Id != id) OpenConversationFromGlobalSearch(id);
                else RevealAssistantChat();
                if (_chat.ActiveConversation?.Id == id) _chatPanel?.OpenFind();
            },
            HandoffRequested = id => (_chatPanel ??= CreateChatPanel()).HandoffConversationAsync(id),
        };

    /// <summary>
    /// Builds the conversation sidebar section, applies persisted sidebar state, and wires the collapse
    /// toggle, the drag grip and the log chevron.
    /// </summary>
    private void InitializeSidebar()
    {
        _chatSidebar = BuildChatSidebar();
        ChatSidebarHost.Content = _chatSidebar;

        SidebarToggle.Click += (_, _) => SetSidebarExpanded(!IsSidebarExpanded);
        ToolTip.SetTip(SidebarToggle, HubStrings.Get("SidebarToggleTip"));

        ResizeGrip.PointerPressed += OnGripPressed;
        ResizeGrip.PointerMoved += OnGripMoved;
        ResizeGrip.PointerReleased += OnGripReleased;
        ResizeGrip.PointerCaptureLost += (_, _) => SetPaneGrabbing(Sidebar, ref _grabbing, false);

        LogToggle.Click += (_, _) => ShowLog(!LogBody.IsVisible);
        LogResizeGrip.PointerPressed += OnLogGripPressed;
        LogResizeGrip.PointerMoved += OnLogGripMoved;
        LogResizeGrip.PointerReleased += OnLogGripReleased;
        LogResizeGrip.PointerCaptureLost += (_, _) => SetPaneGrabbing(LogResizeGrip, ref _logGrabbing, false);
        ClientRoot.SizeChanged += (_, _) => ApplyLogHeight();

        // Apply persisted state: width first, then collapsed so a collapsed sidebar really starts at zero.
        Sidebar.Width = Math.Clamp(_preferences.SidebarWidth, SidebarMin, SidebarMax);
        SetSidebarExpanded(!_preferences.SidebarCollapsed);
    }

    private bool IsSidebarExpanded => Sidebar.Width > 1;

    /// <summary>
    /// Wires the app's own title bar: dragging the window by its background, and the three window controls.
    ///
    /// The bar is the app's because <c>ExtendClientAreaToDecorationsHint</c> hands the platform's chrome to the
    /// client area — see the comment in MainWindow.axaml. The three controls are therefore not decorative: each
    /// one has to ask the same object the platform asked, so nothing here goes around <see cref="Window"/>.
    /// Close goes through <see cref="Window.Close()"/> rather than tearing anything down directly, which is what
    /// keeps the running-operation guard in <c>Closing</c> the *only* way out.
    /// </summary>
    private void InitializeTitleBar()
    {
        // The whole bar moves the window; the buttons sit above this layer and take their own input first.
        // BeginMoveDrag is not called here any more, and that is what makes the bar's second click reachable at
        // all: it enters the platform's own modal move loop, so a press that started one would spend the rest of
        // the double-click moving the window (see HubDialogChrome.DragThreshold).
        TitleBarDragArea.PointerPressed += OnTitleBarPressed;
        TitleBarDragArea.PointerMoved += OnTitleBarMoved;
        TitleBarDragArea.PointerReleased += OnTitleBarReleased;

        // The conversation's title is hit-test visible so its tooltip has something to hover — which would make it
        // exactly the hole this bar must not have if it kept the press to itself. It gets the same handler instead:
        // every press captures the pointer on TitleBarDragArea, so a press that lands on the title still starts a
        // window drag, and the moves and the release are delivered to the layer that owns them.
        ConversationTitle.PointerPressed += OnTitleBarPressed;

        AdminBadge.Click += (_, _) => _ = App.ShowAboutAsync(this);
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => ToggleMaximized();
        CloseButton.Click += (_, _) => Close();

        // Windows 11 Snap Layouts on hover. Ours is a drawn button, so the system has to be told where it is
        // (see TitleBarSnapHook). It cannot be installed here: this runs from the constructor, and a window that
        // has never been shown has no Win32 handle to subclass yet — the self-check builds exactly such a window,
        // which is how that was caught. Installing on Opened is the first moment a handle is guaranteed; the call
        // is idempotent, so a window shown twice cannot install twice.
        //
        // The same hook also runs the plate's click: answering HTMAXBUTTON turns that point into a non-client
        // press, which Avalonia never sees as a click, so the flip is handed to it as the one thing both callers
        // do (and the glyph and the tooltip follow it through the window's own state change).
        // On Windows 10, attach before Show() so the very first ExtendClientArea/ShowWindow WM_NCCALCSIZE omits the
        // 1px white top strip instead of waiting for Opened after the initial frame is already mapped.
        if (TitleBarSnapHook.NeedsTopBorderFix) TitleBarSnapHook.Install(this, MaximizeButton, ToggleMaximized);
        Opened += (_, _) => TitleBarSnapHook.Install(this, MaximizeButton, ToggleMaximized);

        // The system keeps a few pixels of resize frame between the client area and the window's outer edge, and
        // that strip is exactly the gap a caption button leaves at the right end. The platform's own close button
        // is centred on the outer edge, so the app's has to reach it: the control strip is extended right by the
        // measured frame width. A negative margin rather than a wider plate, because the plate's own size is what
        // the 46x32 platform proportion is about - only its origin moves.
        SetCaptionStripInset();

        // The maximize plate's glyph and tooltip both say what the *next* click does, so they are rewritten
        // from the real state rather than from anything remembered here. Both glyphs are resolved once, from
        // this window's own resources, because these are looked up on every window-state change - and they must
        // be the 12x12 caption glyphs, not the 0-24 grid icons of the same name, which are drawn scaled.
        _maximizeGlyph = this.FindResource("Hub.Icon.CaptionMaximize") as Geometry;
        _restoreGlyph = this.FindResource("Hub.Icon.CaptionRestore") as Geometry;
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            if (OperatingSystem.IsLinux() && WindowState != WindowState.Minimized)
                _linuxStateBeforeMinimize = WindowState;
            SyncWindowStateChrome();
        };
        // The one place the normal geometry is remembered, and the one place the window manager's maximized rect is
        // picked up. A tracker rather than a snapshot taken at the maximize call, because that would only cover this
        // app's three ways in and would miss a window the window manager maximized by itself.
        Resized += (_, e) => OnShellResized(e.ClientSize);
        SyncWindowStateChrome();
    }

    /// <summary>
    /// Flips the window between maximized and normal. One method for all three of its callers — the plate's own
    /// click, the plate's non-client click (see <see cref="TitleBarSnapHook"/>) and the bar's double-click —
    /// because the window state is what the glyph and the tooltip follow, and a second copy of the flip would be a
    /// second place for them to fall out of step. On WSLg the same three callers end in the shell's own work-area
    /// fill instead (see <see cref="WslWorkAreaFill"/>), because there a window the window manager maximizes stops
    /// receiving the pointer over its own caption.
    /// </summary>
    private void ToggleMaximized()
    {
        MaximizeToggleRequestsForCheck++;
        if (WslWorkAreaFill.AppliesHere)
        {
            ToggleWorkAreaFill();
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    /// <summary>Enters or leaves the filled work area. The first entry asks the window manager to maximize
    /// <em>once</em>, because its own rect is the only number on this host that knows how much of the screen a
    /// maximized window really gets — the display's working area over-reports it by the band the host's taskbar
    /// costs (measured: 2560x1440 reported, 2560x1368 used, host at 150%). Only the **size** is taken from that
    /// detour; the origin comes from the screen. Every later toggle applies the cached rect straight away, in the
    /// window manager's normal state, and the maximized state is never shown again.</summary>
    private void ToggleWorkAreaFill()
    {
        // A second click inside the handover (the plate double-clicked, a double-click on the bar arriving twice)
        // is dropped rather than honoured: the fill it would apply is the one already on its way, and writing the
        // geometry now is what the wait exists to avoid.
        if (_learningFillRect || _fillPending)
        {
            return;
        }

        if (_fillsWorkArea)
        {
            LeaveWorkAreaFill();
            return;
        }

        if (_fillRect is { } known)
        {
            ApplyWorkAreaFill(known);
            return;
        }

        _learningFillRect = true;
        WindowState = WindowState.Maximized;
    }

    /// <summary>Parks the window's content on the work area, in the window manager's normal state — the state in
    /// which paint and input agree here (see <see cref="WslWorkAreaFill"/>). The rect is written against the
    /// content, while <see cref="Window.Position"/> is the origin of whatever the platform wraps the client in: 9 px
    /// on every side while Avalonia's X11 backend was drawing the window's frame for us (and none at all while the
    /// window manager held the window maximized), nothing since Linux asks for none of that. The inset is therefore
    /// measured here rather than assumed, and the rect's own origin is moved back by it before it is written.</summary>
    private void ApplyWorkAreaFill(PixelRect rect)
    {
        var scaling = RenderScaling <= 0 ? 1 : RenderScaling;
        _fillsWorkArea = true;
        Position = FillOriginForContent(rect, Position, this.PointToScreen(new Point(0, 0)));
        Width = rect.Width / scaling;
        Height = rect.Height / scaling;
        SyncWindowStateChrome();
    }

    private void LeaveWorkAreaFill()
    {
        _fillsWorkArea = false;
        if (_normalGeometry is { } normal)
        {
            Position = normal.Position;
            Width = normal.ClientSize.Width;
            Height = normal.ClientSize.Height;
        }

        SyncWindowStateChrome();
    }

    /// <summary>Where to put the window so that its content starts at <paramref name="contentRect"/>'s origin:
    /// whatever sits between the window's origin and its content today sits between them after the move too, so it
    /// is subtracted. Pure, because the two origins are exactly the numbers a check cannot obtain without a real
    /// window on a real X server.</summary>
    internal static PixelPoint FillOriginForContent(PixelRect contentRect, PixelPoint windowOrigin, PixelPoint contentOrigin)
        => new(contentRect.X - (contentOrigin.X - windowOrigin.X),
               contentRect.Y - (contentOrigin.Y - windowOrigin.Y));

    /// <summary>The work-area rect the shell fills: the origin a screen publishes for itself, the size the window
    /// manager just used. Pure for the same reason — on every other platform the pair is never asked for, and a
    /// check cannot make the window manager maximize.</summary>
    internal static PixelRect WorkAreaRectFor(PixelPoint contentOrigin, Size maximizedClientSize, double scaling)
    {
        var factor = scaling <= 0 ? 1 : scaling;
        return new PixelRect(contentOrigin.X, contentOrigin.Y,
            (int)Math.Round(maximizedClientSize.Width * factor, MidpointRounding.AwayFromZero),
            (int)Math.Round(maximizedClientSize.Height * factor, MidpointRounding.AwayFromZero));
    }

    /// <summary>Records the size the window manager maximized to and hands the window back. Nothing is applied from
    /// here: the window manager is about to put the window back where it found it, and a geometry written into that
    /// handover comes off under ours (measured on WSLg — the resize that announces the restore arrives while
    /// <c>Position</c> still reports the maximized origin, and the window manager's own configure lands after it, so
    /// the size we asked for stayed and the position did not). Waiting a beat after the state change is what makes
    /// the write the last one: measured to land and hold at 120 ms, with this 250 ms chosen as the margin. The flash
    /// it costs is paid once per run, because the rect is cached.</summary>
    private void LearnFillRect(Size clientSize)
    {
        var screen = Screens?.Primary;
        _learningFillRect = false;
        _fillRect = WorkAreaRectFor(screen?.WorkingArea.Position ?? default, clientSize, RenderScaling);
        _fillPending = true;
        WindowState = WindowState.Normal;
        DispatcherTimer.RunOnce(WritePendingFill, TimeSpan.FromMilliseconds(250));
    }

    private void WritePendingFill()
    {
        if (!_fillPending || _fillRect is not { } rect)
        {
            return;
        }

        _fillPending = false;
        ApplyWorkAreaFill(rect);
    }

    /// <summary>
    /// Whether a press on the bar means "maximize or restore" instead of "start moving the window". Pure, and
    /// internal, so the self-check can drive every click count: a mouse cannot be scripted, and this arm is
    /// exactly the one that used to fall through to the drag.
    /// </summary>
    internal static bool TitleBarPressToggles(int clickCount) => clickCount >= 2;

    /// <summary>Records where the window sits and how wide its client is while neither the window manager nor the
    /// shell holds it filled — the geometry both a restore and a restore-drag go back to. A size under the window's
    /// own minimum is filtered out because it is not a geometry a reader ever asked for: it is the platform
    /// mid-restore, or a configure that landed before the frame was applied, and remembering it would restore the
    /// next drag to the wrong width.</summary>
    private void OnShellResized(Size clientSize)
    {
        if (_learningFillRect && WindowState == WindowState.Maximized)
        {
            // Anything not visibly bigger than the window's own normal size is an intermediate configure on the way
            // to the maximized one; stay armed and wait for the resize that actually filled the screen.
            if (_normalGeometry is { } before && clientSize.Width <= before.ClientSize.Width + 1)
            {
                return;
            }

            LearnFillRect(clientSize);
            return;
        }

        // The window manager is still putting the window back. Nothing is recorded from these resizes: they are its
        // own geometry on the way out, and the fill arrives on the timer (see <see cref="LearnFillRect"/>).
        if (_fillPending) return;

        if (WindowState == WindowState.Maximized || _fillsWorkArea) return;
        if (clientSize.Width < MinWidth || clientSize.Height < MinHeight) return;
        _normalGeometry = new NormalGeometry(Position, clientSize);
    }

    /// <summary>Whether a drag that began on the bar has to put the window back on its own geometry before the
    /// platform moves it. Pure — the platform, the state and the fill come in — so the self-check can drive both
    /// arms, the one that acts ending in <see cref="Window.BeginMoveDrag"/>, which is where a check would hang.
    /// Windows is excluded on purpose: DWM un-maximizes there by itself and <see cref="TitleBarSnapHook"/> is built
    /// on that. Everywhere else the shell does it, because a reader who pulls a caption means "take this window off
    /// the screen", and a window the window manager still holds does not follow the pointer the way the press
    /// expects. On WSLg the state a drag leaves is normally the shell's own fill (see <see cref="WslWorkAreaFill"/>)
    /// — there, a window the window manager maximizes never receives the press at all — while the maximized arm is
    /// what a window manager that maximized without being asked leaves behind.</summary>
    internal static bool DragRestoresMaximized(bool isWindows, WindowState state, bool fillsWorkArea)
        => !isWindows && (state == WindowState.Maximized || fillsWorkArea);

    /// <summary>Where to put the window once the maximized state is gone so that the bar is still under the pointer,
    /// at the same proportion of its width the pointer was at when the press landed — the semantics DWM gives on
    /// Windows. The proportion is DIP over DIP and therefore unit-free, while every length that reaches the window
    /// manager is a physical pixel, which is why the restored width and the grab offset are scaled. The frame term
    /// is the window's origin measured against its client origin: the pointer sits in the client area, and
    /// <see cref="Window.Position"/> is the window's own top-left, which a window manager that reparents the window
    /// keeps a few pixels outside it.</summary>
    internal static PixelPoint RestoredOriginForDrag(
        PixelPoint maximizedClientOrigin,
        PixelPoint maximizedWindowOrigin,
        double maximizedBarWidth,
        Point press,
        Size restoredSize,
        double scaling)
    {
        var scale = scaling <= 0 ? 1 : scaling;
        var fractionX = Math.Clamp(press.X / Math.Max(maximizedBarWidth, 1), 0, 1);
        var cursorX = maximizedClientOrigin.X + press.X * scale;
        var cursorY = maximizedClientOrigin.Y + press.Y * scale;
        var frameX = maximizedClientOrigin.X - maximizedWindowOrigin.X;
        var frameY = maximizedClientOrigin.Y - maximizedWindowOrigin.Y;
        // Where inside the 32px bar the press landed is where the pointer stays; a press below the bar (the check
        // drives one at its centre, and a reader's press cannot leave it) never lifts the window past its own top.
        var grabY = Math.Min(press.Y, HubDialogChrome.Height) * scale;

        return new PixelPoint(
            (int)Math.Round(cursorX - restoredSize.Width * scale * fractionX - frameX, MidpointRounding.AwayFromZero),
            (int)Math.Round(cursorY - grabY - frameY, MidpointRounding.AwayFromZero));
    }

    /// <summary>Takes the window out of the maximized state (or out of the shell's own work-area fill) and places it
    /// under the pointer, so the <see cref="Window.BeginMoveDrag"/> the caller hands the platform right after starts
    /// from where the reader's cursor already is. Deliberately not <see cref="ToggleMaximized"/>: this is a restore,
    /// not a flip, and had the state already changed under us a toggle would maximize the window instead. Everything
    /// is read before anything is written, because setting <see cref="Window.WindowState"/> can re-configure the
    /// window from inside the call — and the order is the whole point: the state removal and the move request are
    /// client messages on one X connection, which the window manager answers in send order, so a move handed over
    /// first is a move for a window it still has maximized.</summary>
    private void RestoreForDrag(Point press)
    {
        var remembered = _normalGeometry;
        var clientOrigin = this.PointToScreen(new Point(0, 0));
        var windowOrigin = Position;
        var barWidth = Bounds.Width;
        var scaling = RenderScaling;

        if (_fillsWorkArea) LeaveWorkAreaFill();
        WindowState = WindowState.Normal;

        // With nothing remembered there is nothing honest to place the window against. Leaving the maximized state
        // is the part that makes the window movable at all, so it still happens and the window manager does the
        // placing.
        if (remembered is not { } normal) return;
        Position = RestoredOriginForDrag(clientOrigin, windowOrigin, barWidth, press, normal.ClientSize, scaling);
    }

    /// <summary>How far the pointer has to travel before this bar moves the window. The number and the reason for
    /// it live once, on <see cref="HubDialogChrome.DragThreshold"/>, because a dialog's drawn bar has to answer to
    /// the same platform move loop; the shell's bar and every dialog's bar make the decision through
    /// <see cref="HubDialogChrome.DragExceeded"/>.</summary>

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Properties.IsLeftButtonPressed) return;

        // The second click of a double-click maximizes or restores, and it is decided before anything reads the
        // pointer: a toggle has no business asking the input pipeline where the cursor is, and keeping it that way
        // is what lets the self-check raise this press with a pointer of its own.
        if (TitleBarPressToggles(e.ClickCount))
        {
            _titleBarPress = null;
            e.Pointer.Capture(null);
            ToggleMaximized();
            return;
        }

        _titleBarPressOrigin = e.GetPosition(this);
        _titleBarPress = e;
        e.Pointer.Capture(TitleBarDragArea);
    }

    private void OnTitleBarMoved(object? sender, PointerEventArgs e)
    {
        if (_titleBarPress is not { } press) return;
        if (!HubDialogChrome.DragExceeded(_titleBarPressOrigin, e.GetPosition(this))) return;

        // Let go of the press before handing the platform its move loop: that loop runs until the button comes up
        // and nothing after this line in the handler may be relied on, so the state has to be settled first.
        _titleBarPress = null;
        e.Pointer.Capture(null);

        // The press is what the placement is measured from, not the current pointer: the two differ by up to the
        // drag threshold, and the window has to end up where the platform's move loop thinks the cursor is.
        if (DragRestoresMaximized(OperatingSystem.IsWindows(), WindowState, _fillsWorkArea)) RestoreForDrag(_titleBarPressOrigin);

        BeginMoveDrag(press);
    }

    private void OnTitleBarReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_titleBarPress is null) return;
        _titleBarPress = null;
        e.Pointer.Capture(null);
    }

    /// <summary>Moves the caption strip out to the window's real right edge (see <c>InitializeTitleBar</c>). The
    /// frame width comes from Win32 in physical pixels, so it is converted through the render scaling; on a
    /// non-Windows host, or where the frame is not a Win32 one, it is zero and nothing moves.</summary>
    private void SetCaptionStripInset()
    {
        var frame = TitleBarSnapHook.ResizeFrameWidth;
        if (frame <= 0) return;

        var scaling = RenderScaling <= 0 ? 1 : RenderScaling;
        WindowControls.Margin = new Thickness(0, 0, -(frame / scaling), 0);
    }

    private void SyncWindowStateChrome()
    {
        // Either way the caption says "restore next": the window manager's maximized state, or the shell's own fill
        // of the work area on a host that must not ask for the first (see WslWorkAreaFill).
        var maximized = WindowState == WindowState.Maximized || _fillsWorkArea;
        if (OperatingSystem.IsLinux())
        {
            LinuxWindowSurface.ApplyGeometry(WindowSurface, WindowShadowLayer, floating: !maximized);
            // The grips live in that margin, so they follow it: a maximized window has no room for them and nothing
            // to drag, and leaving them up would put eight invisible strips over the shell's own edges.
            WindowResizeGrips.IsVisible = !maximized;
        }

        if ((maximized ? _restoreGlyph : _maximizeGlyph) is { } glyph) MaximizeGlyph.Data = glyph;
        ToolTip.SetTip(MaximizeButton, HubStrings.Get(maximized ? "RestoreWindow" : "MaximizeWindow"));
    }

    /// <summary>The Linux window surface: a transparent window, with the rounded top corners drawn by
    /// <see cref="WindowSurface"/> (see <see cref="SyncWindowStateChrome"/>). Both halves of that are
    /// requests: <c>TransparencyLevelHint</c> is what this app asks for, and the platform may answer
    /// <c>None</c> anyway — a window manager that does not composite, or a 24-bit visual, leaves those
    /// corner pixels opaque and the rounding can never be seen. No assertion can reach that answer,
    /// because it exists only once a window is really on screen, so the grant is written to the log
    /// instead.</summary>
    private void ConfigureLinuxWindowSurface()
    {
        if (!OperatingSystem.IsLinux()) return;

        LinuxWindowSurface.Configure(this, WindowShadowLayer);

        // With no platform frame, the grips delegate edge and corner resizing to the window manager.
        foreach (var (grip, edge) in new (Border Grip, WindowEdge Edge)[]
                 {
                     (ResizeNorth, WindowEdge.North), (ResizeSouth, WindowEdge.South),
                     (ResizeWest, WindowEdge.West), (ResizeEast, WindowEdge.East),
                     (ResizeNorthWest, WindowEdge.NorthWest), (ResizeNorthEast, WindowEdge.NorthEast),
                     (ResizeSouthWest, WindowEdge.SouthWest), (ResizeSouthEast, WindowEdge.SouthEast),
                 })
        {
            LinuxWindowSurface.AttachResizeGrip(this, grip, edge);
        }
        WindowResizeGrips.IsVisible = true;

        Opened += (_, _) => WriteLog(
            "Window surface: hint=[" + string.Join(",", TransparencyLevelHint) + "]"
            + " granted=" + ActualTransparencyLevel
            + " handle=" + (TryGetPlatformHandle()?.ToString() ?? "none")
            + " client=" + ClientSize);
    }

    /// <summary>Restores normal geometry for the website install flow and for session activation on
    /// Windows and macOS. Linux session activation only brings the window forward.</summary>
    private void LeaveMaximizedForActivation()
    {
        WindowState = WindowState.Normal;
        if (_fillsWorkArea) LeaveWorkAreaFill();
    }

    private void SetSidebarExpanded(bool expanded)
    {
        SidebarColumn.ColumnDefinitions[1].Width = new GridLength(expanded ? ShellGripWidth : 0);
        if (expanded)
        {
            var width = Sidebar.Width < SidebarMin ? _preferences.SidebarWidth : Sidebar.Width;
            Sidebar.Width = Math.Clamp(width, SidebarMin, SidebarMax);
            ResizeGrip.IsVisible = true;
        }
        else
        {
            Sidebar.Width = 0;
            ResizeGrip.IsVisible = false;
        }
        FitInspectorToClient();

        // The width above already moves the bar's nav zone — that is a binding, no code needed. What the bar cannot
        // see through a binding is whether there is still a border worth continuing into it, so the hairline's
        // visibility is asked for here.
        SyncTitleZones();

        if (_preferences.SidebarCollapsed != !expanded)
        {
            _preferences.SidebarCollapsed = !expanded;
            _preferencesStore.Save(_preferences);
        }
    }

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ResizeGrip).Properties.IsLeftButtonPressed) return;
        SetPaneGrabbing(Sidebar, ref _grabbing, true);
        _grabStartX = e.GetPosition(this).X;
        _grabStartWidth = Sidebar.Width;
        e.Pointer.Capture(ResizeGrip);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_grabbing) return;
        var width = _grabStartWidth + (e.GetPosition(this).X - _grabStartX);
        if (width < SidebarCollapseThreshold)
        {
            SetPaneGrabbing(Sidebar, ref _grabbing, false);
            e.Pointer.Capture(null);
            SetSidebarExpanded(false);
            return;
        }
        Sidebar.Width = Math.Clamp(width, SidebarMin, SidebarMax);
    }

    private void OnGripReleased(object? sender, PointerEventArgs e)
    {
        if (!_grabbing) return;
        SetPaneGrabbing(Sidebar, ref _grabbing, false);
        e.Pointer.Capture(null);

        if (Sidebar.Width >= SidebarCollapseThreshold)
        {
            _preferences.SidebarWidth = Math.Clamp(Sidebar.Width, SidebarMin, SidebarMax);
            _preferencesStore.Save(_preferences);
        }
    }

    private void OnLogGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(LogResizeGrip).Properties.IsLeftButtonPressed) return;
        SetPaneGrabbing(LogResizeGrip, ref _logGrabbing, true);
        _logGrabStartY = e.GetPosition(this).Y;
        _logGrabStartHeight = LogContent.Height;
        e.Pointer.Capture(LogResizeGrip);
        e.Handled = true;
    }

    private void OnLogGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_logGrabbing) return;
        _logPreferredHeight = Math.Max(LogMinHeight, _logGrabStartHeight + _logGrabStartY - e.GetPosition(this).Y);
        ApplyLogHeight();
        _logPreferredHeight = LogContent.Height;
    }

    private void OnLogGripReleased(object? sender, PointerEventArgs e)
    {
        if (!_logGrabbing) return;
        SetPaneGrabbing(LogResizeGrip, ref _logGrabbing, false);
        e.Pointer.Capture(null);
    }

    private static void SetPaneGrabbing(Border divider, ref bool isGrabbing, bool grabbing)
    {
        isGrabbing = grabbing;
        divider.Classes.Set("dragging", grabbing);
    }

    private void ApplyLogHeight()
    {
        var availableHeight = ShellRoot.Bounds.Height - TitleBar.Height;
        if (!LogBody.IsVisible || availableHeight <= 0) return;

        // Leave room for the page and the strip, grip, and drawer chrome at the window's current size.
        var chrome = LogBody.Margin.Top + LogBody.Margin.Bottom
            + LogBody.BorderThickness.Top + LogBody.BorderThickness.Bottom
            + LogBody.Padding.Top + LogBody.Padding.Bottom
            + LogContent.Margin.Top + LogContent.Margin.Bottom;
        var maxHeight = Math.Max(LogMinHeight, availableHeight - StatusStrip.Height
            - LogResizeGrip.Height - chrome - LogMinPageHeight);
        LogContent.Height = Math.Clamp(_logPreferredHeight, LogMinHeight, maxHeight);
    }

    /// <summary>Shows/hides the log body and flips the strip chevron. The drain belongs to the body: while nobody
    /// is looking at the drawer a flood costs the UI thread nothing at all, and the retained tail is painted the
    /// moment it opens.</summary>
    internal void ShowLog(bool show, bool scrollToEnd = false)
    {
        LogBody.IsVisible = show;
        LogResizeGrip.IsVisible = show;
        if (show) ApplyLogHeight();
        LogToggleChevron.RenderTransform = new RotateTransform(show ? 180 : 0);
        if (!show)
        {
            _logDrain.Stop();
            return;
        }

        if (scrollToEnd) _logFollowing = true;
        var drained = DrainActivityLog();
        if (scrollToEnd && !drained) ScrollActivityLogToEnd();
        _logDrain.Start();
    }

    private void ScrollActivityLogToEnd()
    {
        var refreshVersion = ++_logRefreshVersion;
        _logRefreshing = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (refreshVersion != _logRefreshVersion) return;
            if (_logScroll is { } scroll)
            {
                scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                scroll.UpdateLayout();
            }
            _logRefreshing = false;
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Paints pending output in one write.</summary>
    private bool DrainActivityLog()
    {
        var area = ActivityLog.TextArea;
        var document = area.Document;
        var view = area.TextView;
        var oldLength = document.TextLength;
        var paintedEnd = _paintedLogHead + oldLength;
        string appended;
        LogDiagnostic[] diagnostics;
        long head;
        lock (_logGate)
        {
            head = _logHead;
            if (head + _logText.Length == paintedEnd) return false;
            // When the drawer has been shut long enough, the entire last painted range may be gone.
            var start = (int)Math.Max(0, paintedEnd - head);
            appended = _logText.ToString(start, _logText.Length - start);
            diagnostics = _logDiagnostics.ToArray();
        }

        var removed = (int)Math.Clamp(head - _paintedLogHead, 0, oldLength);
        var offset = _logScroll?.Offset ?? default;
        if (removed > 0 && !_logFollowing)
            offset = new Vector(offset.X, removed == oldLength ? 0 : Math.Max(0, offset.Y
                - view.GetVisualTopByDocumentLine(document.GetLineByOffset(removed).LineNumber)));

        var refreshVersion = ++_logRefreshVersion;
        _logRefreshing = true;
        _paintedLogDiagnostics = diagnostics;
        if (removed > 0 || appended.Length > 0)
        {
            using (document.RunUpdate())
            {
                if (removed > 0) document.Remove(0, removed);
                _paintedLogHead = head;
                // Do not extend a selection or push the caret forward if it ends at the old tail.
                if (appended.Length > 0)
                    document.Insert(document.TextLength, appended, AnchorMovementType.BeforeInsertion);
            }
            ActivityLogWritesForCheck++;
        }

        // Following moves the viewport, not the caret, so copying remains possible.
        Dispatcher.UIThread.Post(() =>
        {
            if (refreshVersion != _logRefreshVersion) return;
            if (_logScroll is { } scroll)
            {
                scroll.Offset = new Vector(offset.X, _logFollowing
                    ? Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height) : offset.Y);
                scroll.UpdateLayout();
            }
            _logRefreshing = false;
        }, DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>Drops the retained tail and the painted box together. Only a data-root switch does this: the old
    /// root's lines point at a directory nobody is looking at anymore.</summary>
    private void ClearActivityLog()
    {
        lock (_logGate)
        {
            _logText.Clear();
            _logDiagnostics.Clear();
            _logHead = 0;
        }

        ++_logRefreshVersion;
        _paintedLogHead = 0;
        _paintedLogDiagnostics = [];
        _logFollowing = true;
        _logRefreshing = false;
        ActivityLog.Text = "";
        if (_logScroll is not null) _logScroll.Offset = default;
    }

    /// <summary>Writes the bar's two names for the current page: the page's own name in the nav zone, and — on the
    /// assistant page only — the open conversation's title in the conversation zone.</summary>
    private void UpdatePageTitle()
    {
        NavTitle.Text = _currentKey switch
        {
            "Assistant" => HubStrings.Get("Assistant"),
            "Projects" => HubStrings.Get("Projects"),
            "Installs" => HubStrings.Get("Installs"),
            "Toolchains" => HubStrings.Get("Toolchains"),
            _ => "",
        };

        // The assistant page is the only one with a second name to show, and a conversation without a title
        // contributes none: the nav zone already says "AI 助手", so a placeholder here would say it twice.
        var title = _currentKey == "Assistant" && _chat.ActiveConversation is { Title.Length: > 0 } active
            ? active.Title
            : "";
        ConversationTitle.Text = title;
        // The hint is the whole title that the truncation may hide; it is the only reason the label is hit-test
        // visible (see InitializeTitleBar).
        ToolTip.SetTip(ConversationTitle, title.Length == 0 ? null : title);
        SyncTitleZones();
    }

    /// <summary>
    /// Decides what the bar's zones show: the two names and the hairline between them. Three facts go in — the page
    /// and the open conversation's title, which <see cref="UpdatePageTitle"/> has just written, and the two drawers'
    /// state — and this is their only writer.
    ///
    /// That hairline is the sidebar's own border continued into the bar (MainWindow.axaml), so it stays visible
    /// whenever the sidebar is expanded and the bar chrome is shown, avoiding a dangling top edge on non-chat pages.
    /// </summary>
    private void SyncTitleZones()
    {
        // The lifted pane is a surface over the whole window and its strip takes the bar's left end; both names
        // stand aside there rather than print under a tab strip.
        var chrome = !_inspectorExpanded;
        NavTitle.IsVisible = chrome;
        HistoryNavControls.IsVisible = chrome;
        ConversationTitle.IsVisible = chrome && ConversationTitle.Text is { Length: > 0 };
        TitleZoneDivider.IsVisible = chrome && IsSidebarExpanded;
    }

    private void InitializeChrome()    {
        PreviewBadge.IsVisible = HubReleaseInfo.IsPrereleaseBuild;
        AdminBadge.IsVisible = Environment.IsPrivilegedProcess && !App.Options.IsAutomation;
        AdminBadgeLabel.Text = OperatingSystem.IsWindows() ? "ADMIN" : "ROOT";
        ToolTip.SetTip(AdminBadge, HubStrings.Get(OperatingSystem.IsWindows() ? "AdminBadgeTip" : "RootBadgeTip"));
        Title = "Axmol Hub v" + HubReleaseInfo.DisplayVersion;

        // The settings gear is icon-only, so its tooltip is the only place the name "Settings" appears for it.
        // Set here rather than in ApplyLanguage so it is also in place at construction time.
        ToolTip.SetTip(SettingsButton, HubStrings.Get("Settings"));
        SyncGlobalSearchChrome();
        SyncNavigationHistoryChrome();
        SyncNavigationView();
        ToolTip.SetTip(LogActionsButton, HubStrings.Get("LogActions"));
        // Attach to the text box so its selection survives the context menu taking focus.
        ActivityLog.ContextFlyout = BuildLogActionsMenu(includeSelectionCopy: true);
        InitializeActivityLog();
        // The update icon's hint and accessible name are state-dependent, so the same renderer owns their
        // language switch rather than capturing a sentence at construction time.
        SyncUpdateAction();
        // Same rule for the two buttons at the title bar's right end, and this one is in InitializeChrome rather
        // than InitializeInspector because ApplyLanguage calls this: an icon-only control whose name lives only in
        // a tooltip has to be rewritten when the language changes. The drawer's sentence depends on which surface
        // is up, so that half goes through the sync that owns it rather than being written here — a language
        // switch while the pane is lifted has to leave it saying "back to the column", not "show or hide".
        ToolTip.SetTip(InspectorExpandToggle, HubStrings.Get("InspectorExpand"));
        SyncInspectorDrawerChrome();

        // The bottom text block's visible text names the host machine, not the menu; the tooltip is where
        // "this opens settings and appearance" is spelled out. Same place for the same reason.
        ToolTip.SetTip(BottomMenuButton, HubStrings.Get("BottomMenuTip"));

        // The Avalonia shell runs on three platforms and reports the real host OS and architecture.
        var os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        HostLine.Text = os + " " + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// Hands a file or directory to the system shell. Failures go to the status bar.
    /// </summary>
    private void OpenPath(string path)
        => _ = LaunchSystemPathAsync(path, displayName: null, feedbackKey: "open-path-error", warnOnError: false);
private static bool ShouldHideOnClose(bool isWindows, bool isMacOS, bool isAutomation, bool quitConfirmed, bool trayAvailable) => !isAutomation && !quitConfirmed && (isMacOS || (isWindows && trayAvailable));
private MenuFlyout? BottomMenuFlyout=> FlyoutBase.GetAttachedFlyout(BottomMenuButton) as MenuFlyout;
private MenuFlyout? LogActionsFlyout=> FlyoutBase.GetAttachedFlyout(LogActionsButton) as MenuFlyout;
}
