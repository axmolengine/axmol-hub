using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The WPF version put "service wiring + all operations" in <c>MainWindow.xaml.cs</c> (823 lines)
/// — because the four pages were four <c>Grid</c>s in one window, fields were naturally shared, and
/// a single <c>Refresh()</c> could update both the projects-page counts and the toolchains-page
/// table at once.
///
/// The Avalonia version splits pages into <c>UserControl</c>s, so those shared fields lost their
/// home. Hence the **non-visual half** is moved here wholesale: service wiring, current selection,
/// <c>ExecuteAsync</c>, and the operation behind every button. The visual half stays in XAML;
/// pages only bind controls to the properties and events here.
///
/// Deliberately does **not** pull in an MVVM framework: the state here is "selected project /
/// running operation / detected components" and the like, so notifying via events is shorter than
/// building a binding infrastructure, and it stays closer to the WPF <c>Refresh()</c> semantics
/// (full repaint when an operation ends).
/// </summary>
public sealed partial class HubWorkspace : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ProcessRunner _runner;
    /// <summary>The single entry point for Hub → engine command lines (build/run/deploy all go through it).</summary>
    private readonly EngineCommandLine _commandLine;
    /// <summary>Environment prep: runs the engine's own <c>setup.ps1</c> (Hub no longer downloads or installs any tools).</summary>
    private readonly EngineSetupService _setup;
    private readonly ProjectService _projects;
    private readonly PlatformBuildService _platformBuilds;
    /// <summary>Read-only toolchain probe inside the engine tree (source of truth = the engine's bundled build.profiles + tools/external).</summary>
    private readonly EngineToolchain _engineToolchain;
    /// <summary>Prebuilt library records (stored in Hub's data root, hashed by engine identity).</summary>
    private readonly EnginePrebuiltState _prebuiltState;
    /// <summary>Compiles the engine into a prebuilt library (<c>axmol-sdk</c>).</summary>
    private readonly EngineBuildService _engineBuild;
    private readonly PackageInstaller _installer;
    /// <summary>Shared download path for every package Hub fetches (engine zips and the host shell alike).</summary>
    private readonly DownloadManager _downloads;
    /// <summary>Installs the host's own PowerShell 7 — the one thing Hub puts outside the engine tree, and only
    /// because <c>setup.ps1</c> cannot run without it. Detection lives in <see cref="HostPowerShell"/>.</summary>
    private readonly HostPowerShellInstaller _hostShellInstaller;

    /// <summary>
    /// The downloads and the changes, in one list. The transfers deliberately do not go through
    /// <see cref="ExecuteAsync"/>: a transfer must not grey out the page it was started from, and two of
    /// them must not crowd each other out. The changes do, because the exclusive gate is now a slot in that
    /// list rather than a field this class held beside it. See <see cref="TaskQueue"/> for where the line
    /// between the two is drawn.
    /// </summary>
    private readonly TaskQueue _tasks = TaskQueue.Instance;
    /// <summary>
    /// The wasm preview Hub is serving, if any. A named field rather than an awaited call because that server
    /// outlives the request that started it, and the 运行 button has to find it again as 停止.
    /// </summary>
    private PlatformBuildService.WebPreview? _webPreview;
    private string? _webPreviewProjectPath;
    /// <summary>
    /// The pid of an app Hub launched, per project path — and the only thing kept about a process it does not
    /// own. It answers two questions and nothing else: did it die on contact, and is it still holding the
    /// output directory a rebuild wants to write into.
    /// </summary>
    private readonly Dictionary<string, int> _launchedApps = new(StringComparer.OrdinalIgnoreCase);
    private Task<bool>? _engineIndexRefreshTask;

    /// <summary>
    /// The engine version catalog. **Must be the same instance**: after the remote index is pulled
    /// it has to be stored on it. Newing one up on every call would drop the adopted result right
    /// away, leaving the list stuck at the built-in manifest.
    /// </summary>
    private EngineReleases _releases;

    /// <summary>Signing passwords live only in memory, valid for one session — same as the WPF version, never persisted.</summary>
    private readonly Dictionary<string, AndroidSigningPasswords> _androidPasswords = new(StringComparer.OrdinalIgnoreCase);

    private bool _androidRunPending;
    public string? AndroidRunProjectPath { get; private set; }
    public string? AndroidRunStateKey { get; private set; }

    private TaskQueue.Item? _activeBuildTask;
    private (bool Busy, bool BuildCancelling) _reportedTaskActionState;
    public string? BuildingProjectPath { get; private set; }
    public event Action? ProjectActionStateChanged;

    public bool IsProjectBuilding(ProjectEntry project)
        => PathEquals(BuildingProjectPath, project.Path);

    public bool IsProjectBuildCancelling(ProjectEntry project)
        => PathEquals(BuildingProjectPath, project.Path) && _activeBuildTask is { IsCancelling: true };

    private void SetBuildingProject(string? projectPath, TaskQueue.Item? task)
    {
        _activeBuildTask = task;
        BuildingProjectPath = projectPath;
        UpdateProjectActionState(force: true);
    }

    private void OnTaskQueueChanged() => UpdateProjectActionState();

    private void UpdateProjectActionState(bool force = false)
    {
        var state = (IsBusy, _activeBuildTask is { IsCancelling: true });
        if (!force && state == _reportedTaskActionState) return;
        _reportedTaskActionState = state;
        if (Dispatcher.UIThread.CheckAccess()) ProjectActionStateChanged?.Invoke();
        else Dispatcher.UIThread.Post(() => ProjectActionStateChanged?.Invoke());
    }

    private void SetAndroidRunState(string? projectPath, string? stateKey)
    {
        AndroidRunProjectPath = projectPath;
        AndroidRunStateKey = stateKey;
        UpdateProjectActionState(force: true);
    }

    private void ShowAndroidRunOutcome(string text, long owner, bool failed)
    {
        SetTaskStatus(text, owner, failed ? StatusPhase.Error : StatusPhase.Ready);
        if (failed) return;
        DispatcherTimer.RunOnce(() =>
        {
            if (_displayedTaskToken == owner) SetStatus(HubStrings.Get("Ready"));
        }, TimeSpan.FromSeconds(4));
    }

    /// <summary>Reentrancy gate for the target dropdown. The WPF version calls it <c>targetReady</c>; it does exactly the same job.</summary>
    private bool _targetReady;

    public HubWorkspace(string root, HubPreferences preferences, PreferencesStore preferencesStore, string? profileRoot = null)
    {
        Preferences = preferences;
        PreferencesStore = preferencesStore;

        Store = profileRoot is null ? new StateStore(root) : StateStore.ForProfile(root, profileRoot);
        Directory.CreateDirectory(Store.Root);
        ToolsRoot = Path.Combine(Store.Root, "tools");
        Directory.CreateDirectory(ToolsRoot);
        Manifests = Path.Combine(AppContext.BaseDirectory, "manifests");

        State = Store.Load();

        Log = new HubLog(Path.Combine(Store.Root, "logs"));
        // HubLog raises this from a **worker thread** (ProcessRunner's output pump), and it stays there. The one
        // subscriber keeps a retained tail and repaints the drawer on its own clock, so a build printing a hundred
        // lines a second costs the UI thread five paints a second instead of a hundred — marshalling every line
        // here is what once held the dispatcher for 216 seconds with the drawer closed and nobody looking at it.
        // The drawer is the one surface that shows every line; a task's own row is fed by that task's process (see
        // OwnLines), because a row that moved on somebody else's output was reporting a stage the build never
        // printed.

        _runner = new ProcessRunner(Log.Write);
        _commandLine = new EngineCommandLine(_runner);
        _setup = new EngineSetupService(_commandLine);
        _prebuiltState = new EnginePrebuiltState(Store.Root);
        _engineBuild = new EngineBuildService(_runner, _commandLine, _prebuiltState);
        _projects = new ProjectService(_runner, _commandLine, _prebuiltState);
        _platformBuilds = new PlatformBuildService(_runner);
        _engineToolchain = new EngineToolchain(_runner);
        _downloads = new DownloadManager(_http, Log.Write);
        _installer = new PackageInstaller(_downloads, Store.Root, Log.Write);
        _hostShellInstaller = new HostPowerShellInstaller(_http, _runner, _downloads, Path.Combine(Store.Root, "cache"), Path.Combine(Store.Root, "logs"));
        // The host shell is a fact about this machine, not about any engine, so it is probed once here next to
        // the engine index. It is a filesystem walk: no process, no network, nothing to await.
        HostShell = HostPowerShell.Probe();
        // …but off Windows a filesystem walk cannot read a version, only find the binary. Complete that one
        // unknown in the background so a Mac or Linux user does not open the page to "found, unconfirmed" and
        // have to press a button to learn what is already knowable.
        CompleteHostShellVersionAsync();

        _releases = new EngineReleases(Store.Root, Manifests);
        _ = RefreshEngineIndexAsync();

        // Stall recorder: when the user reports "window not responding", the log must show how long
        // and when it stalled. Always on, and only writes when genuinely stalled (2-second threshold
        // — sub-second jitter isn't worth logging).
        new UiStallWatch(Log.Write, TimeSpan.FromSeconds(2)).Start();

        ProjectDirectory = preferences.ProjectDirectory ?? Path.Combine(Store.Root, "projects");
        _targetReady = true;
        ToolTarget = BuildTargets.All[0];
        _tasks.Changed += OnTaskQueueChanged;
    }

    /// <summary>
    /// Refreshes the remote version index for startup and the install picker, sharing any request
    /// already in progress. A failed refresh keeps the current list, or the built-in manifest if no
    /// remote index has been fetched yet.
    ///
    /// Startup does not await this: the main window must come up immediately. Once done it repaints
    /// the UI via <see cref="Changed"/>; the install picker awaits the result to update its own list.
    ///
    /// Timeout is hard-capped: <see cref="_http"/> is deliberately
    /// <see cref="Timeout.InfiniteTimeSpan"/> (gigabyte-scale downloads must be able to crawl), but
    /// a small request like the index must wrap its own, otherwise a half-dead connection could
    /// hang the background task forever.
    ///
    /// **The whole request runs on the thread pool**
    /// (<see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/>). This isn't for
    /// parallelism — it's to move the **synchronous part** of the "first HTTP request" off the UI
    /// thread: on its first request `HttpClient` resolves the proxy (on Windows it asks WinINET;
    /// on corporate networks WPAD/auto-detection can take seconds) and does DNS. That synchronous
    /// code runs on the caller thread, and the caller is the UI thread — hence the "not responding"
    /// window. Locally it measures tens of milliseconds, but in proxied environments it can blow up
    /// to seconds, and none of it shows in the log.
    /// </summary>
    private Task<bool> RefreshEngineIndexAsync() => _engineIndexRefreshTask is { IsCompleted: false } pending
        ? pending
        : _engineIndexRefreshTask = FetchEngineIndexAsync();

    private async Task<bool> FetchEngineIndexAsync()
    {
        var refreshed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var url = new Uri(EngineIndex.DefaultUrl);
            var result = await Task.Run(() => EngineIndex.FetchAsync(_http, url, timeout.Token), timeout.Token);
            _releases.Adopt(result);
            foreach (var problem in result.Problems) Log.Write("Engine index: " + problem, HubLog.Level.Warning);
            refreshed = result.Manifest is not null;
            Log.Write(refreshed
                ? $"Engine index applied: {_releases.All().Count} release(s)."
                : _releases.UsingRemoteIndex
                    ? "Engine index unavailable; keeping the current remote list."
                    : "Engine index unavailable; using the built-in manifest.");
        }
        catch (Exception ex)
        {
            // By contract EngineIndex.FetchAsync doesn't throw; and if it does, it still shouldn't
            // fail startup.
            Log.Write("Engine index failed: " + ex.Message, HubLog.Level.Error);
        }

        // Background thread → UI thread. Touching controls cross-thread throws, so go back via
        // Dispatcher.
        Dispatcher.UIThread.Post(() => Refresh());
        return refreshed;
    }

    // ───────────────────────── Services and state ─────────────────────────

    public StateStore Store { get; }
    public HubState State { get; }
    public HubLog Log { get; }
    public HubPreferences Preferences { get; }
    public PreferencesStore PreferencesStore { get; }
    /// <summary>
    /// Hub's own data directory (download cache, Android packaging staging).
    /// **Not the toolchain root** — toolchains live in the engine tree
    /// (<c>&lt;engine&gt;/tools/external</c>), prepared by the engine's setup.ps1.
    /// </summary>
    public string ToolsRoot { get; }
    public string Manifests { get; }

    /// <summary>The dialogs' host window. Filled in by the main window after construction; when null, dialogs degrade to non-modal.</summary>
    public Window? Owner { get; set; }

    /// <summary>
    /// Silences failure dialogs in verification mode (<c>--verify-ops</c>).
    ///
    /// On the product path an operation failure **must** pop up — the user has to see it. But in
    /// automation no one clicks confirm, and the Task returned by
    /// <see cref="HubDialog.ShowAsync"/> never completes, turning "really running" into "hanging".
    /// It only silences **presentation**: busy state, logging, persistence, and
    /// <see cref="LastError"/> all stay unchanged, so verification still observes product behavior
    /// — just without the window that needs a human.
    /// </summary>
    public bool SuppressDialogs { get; set; }

    /// <summary>A single log line (already on the UI thread). The main window appends it to the log panel.</summary>

    /// <summary>State/lists changed and pages should repaint. Equivalent to the WPF version's trailing <c>Refresh()</c>.</summary>
    public event Action? Changed;

    public enum StatusPhase { Ready, Working, Error }

    /// <summary>The phase belongs to the same operation as the text; feedback goes to a separate toast.</summary>
    public readonly record struct StatusUpdate(string Text, StatusPhase Phase, long? TaskToken = null,
        bool TaskActivated = false, UserFeedback? Feedback = null);

    /// <summary>Status bar text.</summary>
    public event Action<StatusUpdate>? StatusChanged;

    /// <summary>An operation failed: the main window expands the log panel in response.</summary>
    public event Action? Failed;

    /// <summary>Toolchain detection results updated.</summary>
    public event Action? ComponentsChanged;

    /// <summary>The host PowerShell probe produced a new verdict (page card repaints).</summary>
    public event Action? HostShellChanged;

    public Action<string>? OpenWorkspaceRequested { get; set; }

    // ───────────────────────── Shared selection ─────────────────────────

    public ProjectEntry? SelectedProject { get; set; }
    public EngineEntry? SelectedEngine { get; set; }
    public EngineEntry? ToolchainEngine { get; set; }

    /// <summary>The default location in the new-project panel. The WPF version is <c>ProjectLocation.Text</c>.</summary>
    public string ProjectDirectory { get; set; }

    private BuildTarget? _toolTarget;
    public BuildTarget? ToolTarget
    {
        get => _toolTarget;
        set
        {
            _toolTarget = value;
            ToolTargetHint = DescribeToolTarget(value);
        }
    }

    public List<ToolchainComponent> Components { get; private set; } = [];

    /// <summary>
    /// The host's PowerShell 7, as last probed. <b>Deliberately never persisted</b>: <c>hub-state.json</c> is the
    /// engine and project registry, while pwsh can be installed or removed outside Hub between two frames, so a
    /// stored verdict would be a lie the next run. The same reasoning makes
    /// <see cref="EngineSetupService.IsPrepared"/> re-read the disk every time.
    /// </summary>
    public HostShellStatus HostShell { get; private set; } = new(HostShellState.Unknown);

    /// <summary>True between "Hub handed the bootstrap to a terminal window" and "the user pressed Re-check".
    /// The button becomes a re-check for exactly this stretch: the install is out of Hub's hands, and the only
    /// thing that can end the wait is a probe the user decides to run.</summary>
    public bool HostShellAwaitingTerminal { get; private set; }

    /// <summary>The installer, exposed only so the page can state which road it is about to take <b>before</b>
    /// asking for confirmation — the three roads cost different things (UAC, a sudo password, nothing Hub can do).</summary>
    public HostShellMethod HostShellPlan => _hostShellInstaller.Plan();

    public string HostShellConfirmationKey => _hostShellInstaller.ConfirmationKey();

    public string HostShellMethodKey(HostShellMethod method) => _hostShellInstaller.MethodKey(method);

    public string LastError { get; private set; } = "";
    public bool LastFailureInLog { get; private set; }
    /// <summary>Whether Hub's task queue is running a change. Assistant operations are independent: the user
    /// decides whether parallel work conflicts, rather than an application-wide busy flag vetoing it.</summary>
    public bool IsBusy => _tasks.ActiveMutating is not null;

    public string StatusText { get; private set; } = "";
    private long? _displayedTaskToken;
    private static long _nextTaskStatusToken;
    private readonly AsyncLocal<long?> _taskStatusContext = new();
    private readonly Dictionary<long, string> _taskStatuses = [];
    private readonly object _taskStatusGate = new();

    /// <summary>The caption below the platform selection on the toolchains page. The WPF version calls it <c>ToolTargetHint</c>.</summary>
    public string ToolTargetHint { get; private set; } = "";

    // ───────────────────────── Common shell ─────────────────────────

    private void SetStatus(string text, StatusPhase? phase = null)
    {
        if (_taskStatusContext.Value is { } owner)
        {
            SetTaskStatus(text, owner, phase ?? StatusPhase.Working);
            return;
        }

        lock (_taskStatusGate)
            if (_taskStatuses.Count != 0) return;
        PublishStatus(new StatusUpdate(text, phase ?? StatusPhase.Ready));
    }

    private void PublishStatus(StatusUpdate update)
    {
        _displayedTaskToken = update.TaskToken;
        StatusText = update.Text;
        StatusChanged?.Invoke(update);
    }

    private void SetFeedback(UserFeedback feedback)
        => StatusChanged?.Invoke(new StatusUpdate(feedback.Text, StatusPhase.Ready, Feedback: feedback));

    // A local Git action owns the strip like a build, but keeps its own queue row and completion feedback.
    internal Action BeginGitStatus(TaskQueue.Item item)
    {
        var token = BeginTaskStatus(item.Title);
        return () =>
        {
            var failed = item.State == TaskQueue.Phase.Failed;
            var text = failed ? item.TitleWithPhase
                : item.Title + " · " + HubStrings.Get(item.State == TaskQueue.Phase.Done ? "Done" : "Cancelled");
            SetTaskStatus(text, token, failed ? StatusPhase.Error : StatusPhase.Ready);
        };
    }

    private long BeginTaskStatus(string text)
    {
        var token = Interlocked.Increment(ref _nextTaskStatusToken);
        lock (_taskStatusGate) _taskStatuses[token] = text;
        PublishStatus(new StatusUpdate(text, StatusPhase.Working, token, TaskActivated: true));
        return token;
    }

    private void SetTaskStatus(string text, long taskToken, StatusPhase phase = StatusPhase.Working)
    {
        var finished = phase != StatusPhase.Working;
        StatusUpdate[] updates;
        lock (_taskStatusGate)
        {
            if (!_taskStatuses.ContainsKey(taskToken)) return;
            var currentToken = _taskStatuses.Keys.Max();
            var wasCurrent = currentToken == taskToken;
            _taskStatuses[taskToken] = text;
            if (finished) _taskStatuses.Remove(taskToken);

            var next = new List<StatusUpdate>();
            if (wasCurrent)
            {
                next.Add(new StatusUpdate(text, phase, taskToken));
                if (finished && _taskStatuses.Count > 0)
                {
                    var fallbackToken = _taskStatuses.Keys.Max();
                    next.Add(new StatusUpdate(_taskStatuses[fallbackToken], StatusPhase.Working, fallbackToken, TaskActivated: true));
                }
            }
            updates = [.. next];
        }

        foreach (var update in updates) PublishStatus(update);
    }

    private IProgress<DownloadProgress> DownloadProgress()
    {
        var taskToken = _taskStatusContext.Value;
        return new Progress<DownloadProgress>(p =>
        {
            if (taskToken is not { } owner) return;
            SetTaskStatus(string.Create(CultureInfo.InvariantCulture,
                $"{HubStrings.Get("Download")} {p.Bytes / 1048576.0:F1} / {(p.Total.HasValue ? (p.Total.Value / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) : "?")} MB · {p.BytesPerSecond / 1048576.0:F1} MB/s"), owner);
        });
    }

    /// <summary>
    /// The full lifecycle of one gated change: the exclusive slot, the busy flag, the status line, the log,
    /// the state save on success, and the typed error dialog on failure. It runs as a
    /// <see cref="TaskQueue.TaskKind.Mutating"/> <see cref="TaskQueue"/> item, so "is Hub busy" has exactly one
    /// answer — the scheduler — instead of a field here that the list of running work knew nothing about.
    ///
    /// <para>The signature is unchanged because twenty call sites use it and none of them should have to care
    /// about scheduling. Second-scale work holds the gate without taking a row: a task that finished before
    /// the popover could open is noise, not information, and the page already shows its own result.</para>
    /// </summary>
    public Task ExecuteAsync(string title, Func<CancellationToken, Task> action)
        => RunGated(title, title, null, (_, token) => action(token), listed: false);

    /// <summary>
    /// The same lifecycle with a row, for the minute-scale work the user is entitled to watch and to cancel
    /// from the status strip rather than from the page it happened to be started on: a project build, an
    /// engine host build, the engine's setup script.
    /// </summary>
    private Task RunTaskAsync(string identity, string titleKey, string? subject,
        Func<TaskQueue.Item, CancellationToken, Task> work, bool retryable = true)
        => RunGated(identity, titleKey, subject, work, listed: true, retryable: retryable);

    /// <summary>
    /// The question an entry point asks <b>before</b> it shows a dialog it would then have to take back: is
    /// the exclusive gate taken? If it is, the press is answered with one sentence on the strip and in the log
    /// — no modal, because an action that did nothing does not get to cover the composer, and no grey page,
    /// because this round's whole point is that the surface stays live while work runs.
    /// </summary>
    public bool RefuseIfBusy()
    {
        if (!IsBusy)
        {
            return false;
        }

        var sentence = HubStrings.Get("DeepLinkBusy");
        SetFeedback(UserFeedback.Warning(sentence, "workspace-busy-operation"));
        Log.Write(sentence);
        return true;
    }

    private async Task RunGated(string identity, string titleKey, string? subject,
        Func<TaskQueue.Item, CancellationToken, Task> work, bool listed, bool retryable = true)
    {
        // A change does not queue behind another change: two of them interleaving can leave the disk in a
        // state no sentence describes. It is refused — out loud, in the one place every entry point asks.
        if (RefuseIfBusy())
        {
            return;
        }

        LastError = "";
        LastFailureInLog = false;
        await EnqueueTask(identity, titleKey, subject, titleKey, work, TaskQueue.TaskKind.Mutating, listed, retryable);
    }

    /// <summary>
    /// The one way a failure reaches the user: the status line, the log, the typed advice. Shared by the
    /// gated operations and by the launch path, which runs outside the gate and so has no <c>catch</c> above
    /// it — a refusal must not be able to land quieter than an operation.
    /// </summary>
    private async Task ReportFailureAsync(Exception error, long? taskToken = null, string? taskStatus = null)
    {
        LastError = error.ToString();
        LastFailureInLog = error is ProcessFailedException;
        // The queue already wrote task failures with a location before notifying the shell.
        if (taskStatus is null) Log.Write(LastError, HubLog.Level.Error);
        var message = taskStatus ?? (HubStrings.Get("ErrorHint") + " " + HubStrings.Get(error.Message.Split('\n')[0]));
        if (taskToken is { } owner) SetTaskStatus(message, owner, StatusPhase.Error);
        else SetStatus(message, StatusPhase.Error);
        Failed?.Invoke();
        // In verification mode don't pop up: ExpectedFailure is the norm for this group (e.g.
        // importing an incomplete engine), and a dialog would make the await never return (see
        // SuppressDialogs).
        // Child-process failures already streamed their output into the log drawer that Failed just
        // opened, so a modal box would only cover the log and duplicate it.
        if (!SuppressDialogs && !LastFailureInLog)
        {
            await ShowOperationErrorAsync(error);
        }
    }

    public void Cancel()
    {
        if (_tasks.ActiveMutating is { } item)
        {
            _tasks.Cancel(item.Identity);
        }
    }

    /// <summary>Cancellable while a change is running (previously had to avoid non-interruptible steps like the MSVC installer; that path has been handed back to the engine). The assistant's command is not in this set: its ✕ is the one on the reply, and stopping Hub's bookkeeping while the process kept building would report a cancellation that never happened.</summary>
    public bool CanCancel => _tasks.ActiveMutating is { CanCancel: true };

    /// <summary>
    /// Each accepted attempt, including a retry, owns a fresh status token from enqueue to settlement.
    /// Transfers and gated changes share that lifecycle, whether or not they need a visible queue row.
    /// </summary>
    /// <returns>A task that completes when the transfer settles — the same thing
    /// <see cref="ExecuteAsync"/> awaited, so a caller that needs "is it installed yet" (the deep link,
    /// the version picker) keeps meaning it. Null from the queue means "already running"; that is not an
    /// error, and the row already on screen is the answer.</returns>
    private Task EnqueueTask(
        string identity,
        string titleKey,
        string? subject,
        string logTitleKey,
        Func<TaskQueue.Item, CancellationToken, Task> work,
        TaskQueue.TaskKind kind = TaskQueue.TaskKind.Transfer, bool listed = true, bool retryable = true)
    {
        long taskToken = 0;
        var item = _tasks.Enqueue(identity, titleKey, subject,
            async (queuedItem, cancellationToken) =>
            {
                var previous = _taskStatusContext.Value;
                _taskStatusContext.Value = taskToken;
                try
                {
                    await work(queuedItem, cancellationToken);
                    Store.Save(State);
                }
                finally
                {
                    _taskStatusContext.Value = previous;
                }
            },
            onFinished: finished => FinishTask(finished, logTitleKey, taskToken), kind: kind,
            listed: listed, retryable: retryable, getFailureLog: () => Log,
            onQueued: queued =>
            {
                taskToken = BeginTaskStatus(queued.Title);
                Log.Write(logTitleKey);
            });
        if (item is null && kind == TaskQueue.TaskKind.Mutating) Refresh();
        return item?.Completion ?? Task.CompletedTask;
    }

    /// <summary>What a settled transfer leaves behind. Mirrors the success / cancel / failure arms of
    /// <see cref="ExecuteAsync"/> one-for-one, including the reason a failure keeps its exception **type**:
    /// <see cref="ShowOperationErrorAsync"/> chooses the advice the user can act on from that type.</summary>
    private void FinishTask(TaskQueue.Item item, string logTitleKey, long taskToken)
    {
        if (item.Fault is { } error)
        {
            _ = ReportFailureAsync(error, taskToken, item.TitleWithPhase);
        }
        else
        {
            var done = item.State == TaskQueue.Phase.Done;
            var transfer = item.Kind == TaskQueue.TaskKind.Transfer;
            var title = transfer ? HubStrings.Get(logTitleKey) : item.Title;
            var text = title + " · " + HubStrings.Get(done ? "Done" : "Cancelled");
            SetTaskStatus(text, taskToken, StatusPhase.Ready);
            if (transfer || !done) Log.Write(text);
        }

        Refresh();
    }

    /// <summary>Wraps a queue row as the byte reporter a Core transport expects. The row is what carries
    /// the identity that this used to throw away into one status sentence.</summary>
    private static IProgress<DownloadProgress> ByteProgress(TaskQueue.Item item)
        => new Progress<DownloadProgress>(item.ReportBytes);

    private async Task ShowOperationErrorAsync(Exception error)
    {
        // The dialog shows only the reason the user can act on; the full stack trace stays in the log.
        var message = error switch
        {
            PrebuiltUnavailableException prebuilt =>
                HubStrings.Get("PrebuiltUnavailable") + "\n\n"
                + string.Format(HubStrings.Get("PrebuiltUnavailableFormat"), prebuilt.TargetName, prebuilt.Configuration) + "\n"
                + HubStrings.Get(prebuilt.Availability.TextKey) + "\n\n"
                + HubStrings.Get("PrebuiltUnavailableAction"),
            ProjectDestinationExistsException exists =>
                HubStrings.Get("ProjectAlreadyExists") + "\n\n" + exists.Destination + "\n\n" + HubStrings.Get("ProjectAlreadyExistsAction"),
            HostShellInstallException shell => HostShellErrorText(shell),
            _ => HubLog.StripAnsi(HubStrings.Get(error.Message)) + "\n\n" + HubStrings.Get("ErrorHint"),
        };

        await HubDialog.ShowAsync(Owner, HubStrings.Get("OperationFailed"), message);
    }

    /// <summary>
    /// The host-shell failure text, assembled from the verdict instead of a message string. Two of its branches
    /// are the reason it needs a type of its own: a declined elevation is retried by pressing the same button,
    /// while "no terminal on this host" has exactly one answer — the engine's command, printed so it can be
    /// copied. Neither is expressible through the generic <c>HubStrings.Get(ex.Message)</c> path, and showing the
    /// command is the difference between Hub admitting a limit and pretending an install failed.
    /// </summary>
    private static string HostShellErrorText(HostShellInstallException error)
    {
        var sentence = string.Format(HubStrings.Get(error.TextKey), HostPowerShellInstaller.BootstrapCommand);
        var technical = error.Result.Outcome == HostShellInstallOutcome.NoTerminal ? "" : error.Result.Detail;
        return sentence + "\n\n" + error.Status.Describe()
               + (technical.Length > 0 ? "\n" + technical : "")
               + "\n\n" + HubStrings.Get("ErrorHint");
    }

    /// <summary>
    /// A line sink for one task's <b>own</b> process. The pump that calls it is a worker thread and the row is
    /// data the shell reads on the UI thread, so the reading is posted rather than applied there — the same
    /// pairing the log above needs for its TextBox, and for the same reason.
    /// </summary>
    private Action<string> OwnLines(TaskQueue.Item item) => line => Dispatcher.UIThread.Post(() =>
        item.ApplyProgress(TaskQueue.TaskFeed.Parse(line)));

    private Action<string, string> OwnCommand(TaskQueue.Item item, Action? onStarted = null) => (command, directory) =>
        Dispatcher.UIThread.Post(() =>
        {
            item.ReportCommand(command, directory);
            onStarted?.Invoke();
        });

    private void RecordProjectActivity(ProjectEntry project)
    {
        // Keep the stored field name so existing activity history needs no migration.
        project.LastOpened = DateTimeOffset.Now;
        Store.Save(State);
        Changed?.Invoke();
    }

    /// <summary>
    /// The WPF version's <c>Refresh()</c>: after an operation ends, recompute all lists and derived
    /// copy. Deliberately keeps "full repaint" over incremental notification — these lists are
    /// tiny, and the correspondences incremental notification must maintain (who depends on whose
    /// selection) cost far more than the repaint it saves.
    /// </summary>
    public void Refresh()
    {
        var selectedProject = SelectedProject;
        var selectedEngine = SelectedEngine;
        var moduleEngine = ToolchainEngine;

        SelectedProject = State.Projects.FirstOrDefault(p => selectedProject is not null && p.Path == selectedProject.Path)
                          ?? State.Projects.FirstOrDefault();
        SelectedEngine = State.Engines.FirstOrDefault(e => selectedEngine is not null && e.Path == selectedEngine.Path)
                         ?? State.Engines.FirstOrDefault();
        ToolchainEngine = State.Engines.FirstOrDefault(e => moduleEngine is not null && e.Path == moduleEngine.Path)
                       ?? SelectedEngine;

        UpdateTargetHint();
        Changed?.Invoke();
    }

    private void UpdateTargetHint()
    {
        if (ToolTarget is { } toolsTarget)
        {
            ToolTargetHint = DescribeToolTarget(toolsTarget);
        }
    }

    private string DescribeToolTarget(BuildTarget? target) => target is null
        ? ""
        : HubStrings.Get("RequiresHost") + " " + string.Join(" / ", target.Hosts) + " · " + HubStrings.Get(
            target.Family == "android" ? "AndroidNativeNote"
            : target.Family == "uwp" ? "UwpPending"
            : "PlatformToolsNote");

    // ───────────────────────── Engines ─────────────────────────

    public async Task<EngineEntry?> ImportEngineAsync(string? path)
    {
        if (path is null)
        {
            return null;
        }

        EngineEntry? imported = null;
        await ExecuteAsync("Import engine", _ =>
        {
            imported = AddEngine(StateStore.ValidateEngine(path));
            return Task.CompletedTask;
        });
        return imported;
    }

    public async Task<EngineEntry?> ChooseAndInstallEngineAsync()
    {
        // No busy guard here any more: an engine download is a transfer, and a transfer does not own the
        // app. The picker is the place that stops asking for a version that is already arriving.
        // Pre-select the currently selected engine version: when installing the same version twice,
        // the second time at least doesn't require hunting from scratch.
        var preferred = SelectedEngine?.Version;
        var release = await EngineVersionDialog.PickAsync(Owner, _releases, preferred, RefreshEngineIndexAsync,
            Preferences.DownloadSource, engine => EngineIsTransferring(engine.Version, engine.Channel));
        if (release is null)
        {
            return null;
        }

        return await InstallEngineAsync(release.Version);
    }

    /// <summary>The installable official engine versions. Remote index first; the built-in manifest when the pull fails.</summary>
    public EngineReleases Releases() => _releases;

    /// <summary>
    /// Installs the specified official engine version. When <paramref name="version"/> is null it
    /// picks the latest LTS in the manifest — the CLI and verification programs follow this default
    /// path, while the interactive UI lets the user pick first.
    ///
    /// This is a download, so it runs on <see cref="TaskQueue"/> rather than under the exclusive
    /// lock: the returned task still completes when the transfer settles (so <c>await</c> means what it
    /// meant), but the page stays live while it runs and a second engine can arrive alongside it.
    /// </summary>
    public async Task<EngineEntry?> InstallEngineAsync(string? version = null, string? downloadSourceOverride = null)
    {
        if (downloadSourceOverride is not null && !DownloadSources.IsKnown(downloadSourceOverride))
        {
            throw new InvalidOperationException("The requested engine download source is not supported.");
        }

        EngineEntry? installed = null;
        await EnqueueTask(
            EngineInstallIdentity(version),
            "TaskEnginePackage",
            version,
            "Install official engine",
            async (item, token) =>
            {
                // A website link names a version from the current online catalog. Wait for any
                // startup or manual refresh to finish before resolving that version.
                if (downloadSourceOverride is not null && _engineIndexRefreshTask is { } refresh)
                {
                    await refresh;
                }

                var catalog = Releases();
                // A mistyped version must stop here: the manifest has id/url/sha256, and picking an
                // arbitrary "closest" one means downloading an engine the user didn't ask for — which
                // Hub wouldn't discover until the build fails.
                var release = version is null ? catalog.LatestLts()
                    : catalog.Find(version) ?? throw new InvalidOperationException(
                        string.Format(HubStrings.Get("EngineReleaseNotInManifestFormat"), version));

                var package = WithDownloadSource(release.Package, downloadSourceOverride);
                var path = await _installer.InstallAsync(package, ByteProgress(item), token, item.MarkFinalizing);
                installed = AddEngine(StateStore.ValidateEngine(path, package.Channel));
            });
        return installed;
    }

    /// <summary>
    /// The queue identity of an engine install, keyed on the version that was asked for so asking twice
    /// cannot fetch twice. The no-version default path shares one identity, which is the conservative
    /// reading: a second "get me the latest" is refused while the first is still arriving rather than
    /// racing it for the same bytes.
    /// </summary>
    internal static string EngineInstallIdentity(string? version) => $"engine:install:{version ?? "latest"}";

    /// <summary>
    /// Points a manifest package at the configured download source.
    ///
    /// The rewrite happens **here and only here**: the manifest (and the remote index) stays the
    /// description of *what* an engine is, while "where it comes from" is a user choice applied at
    /// download time. The digest is untouched — a mirror that serves different bytes must fail.
    /// </summary>
    private PackageEntry WithDownloadSource(PackageEntry package, string? sourceOverride = null)
    {
        var source = sourceOverride ?? Preferences.DownloadSource;
        var custom = Preferences.CustomDownloadSource;
        if (!DownloadSources.IsKnown(source)) throw new InvalidOperationException("The configured engine download source is not supported.");
        // Invalid custom input is rejected before a single byte is downloaded: silently falling back
        // to GitHub would look exactly like "the mirror worked".
        if (DownloadSources.Validate(source, custom) is { } problem) throw new InvalidOperationException(problem);

        var resolved = DownloadSources.Apply(package, source, custom);
        if (!ReferenceEquals(resolved, package)) Log.Write($"Download source '{source}': {resolved.Url}");
        return resolved;
    }

    private EngineEntry AddEngine(EngineEntry engine)
    {
        var registered = State.Engines.FirstOrDefault(e => e.Path.Equals(engine.Path, StringComparison.OrdinalIgnoreCase));
        if (registered is null) State.Engines.Add(registered = engine);

        State.DefaultEnginePath ??= engine.Path;
        SelectedEngine = registered;
        return registered;
    }

    public async Task SetDefaultEngineAsync(EngineEntry? requested = null) => await ExecuteAsync("Set default engine", _ =>
    {
        var engine = RequiredEngine(requested);
        State.DefaultEnginePath = engine.Path;
        return Task.CompletedTask;
    });

    public async Task VerifyEngineAsync(EngineEntry? requested = null) => await ExecuteAsync("Verify engine", _ =>
    {
        var engine = RequiredEngine(requested);
        if (StateStore.ValidateEngine(engine.Path).Version != engine.Version)
        {
            throw new InvalidDataException("Engine version changed.");
        }

        return Task.CompletedTask;
    });

    public async Task RemoveEngineAsync(EngineEntry? requested = null) => await ExecuteAsync("Remove engine from list", _ =>
    {
        var engine = RequiredEngine(requested);
        State.Engines.Remove(engine);
        if (State.DefaultEnginePath == engine.Path)
        {
            State.DefaultEnginePath = State.Engines.FirstOrDefault()?.Path;
        }

        return Task.CompletedTask;
    });

    private PackageEntry ManagedEnginePackage(EngineEntry engine)
    {
        var package = PackageManifest.Read(Path.Combine(Manifests, "engine-manifest.json")).Packages
            .SingleOrDefault(p => p.Version == engine.Version && p.Channel == engine.Channel &&
                PackageInstaller.SafePath(Store.Root, p.Destination).Equals(engine.Path, StringComparison.OrdinalIgnoreCase));

        return package ?? throw new InvalidOperationException(HubStrings.Get("EngineManageImportedUnsupported"));
    }

    /// <summary>
    /// Re-downloads a Hub-installed engine over the current one, keeping the previous install as a
    /// backup.
    ///
    /// Both the engine lookup and the confirmation now happen **before** anything is queued. The worker
    /// has no window of its own to hold a dialog against, and a modal that surfaces after the user has
    /// moved on to another page is the thing this queue exists to stop.
    /// </summary>
    public async Task RepairEngineAsync(EngineEntry? requested = null)
    {
        EngineEntry engine;
        try
        {
            engine = RequiredEngine(requested);
            RequireEngineAtRest(engine);
        }
        catch (Exception ex)
        {
            // The report the locked action used to give: logged, the drawer open, the typed dialog — not
            // an exception escaping into a button handler that has no catcher.
            LastError = ex.ToString();
            LastFailureInLog = false;
            Log.Write(LastError, HubLog.Level.Error);
            Failed?.Invoke();
            if (!SuppressDialogs)
            {
                await ShowOperationErrorAsync(ex);
            }

            return;
        }

        var prompt = string.Format(HubStrings.Get("RepairPrompt"), engine.Version);
        if (await HubDialog.ShowAsync(Owner, HubStrings.Get("Repair"), prompt, HubDialogButtons.OkCancel, danger: true) != HubDialogResult.Ok)
        {
            return;
        }

        await EnqueueTask(
            EngineRepairIdentity(engine.Version, engine.Channel),
            "TaskEnginePackage",
            engine.Version,
            "Repair engine",
            async (item, token) =>
            {
                await _installer.RepairAsync(WithDownloadSource(ManagedEnginePackage(engine)), ByteProgress(item), token, item.MarkFinalizing);
                StateStore.ValidateEngine(engine.Path, engine.Channel);
                foreach (var project in State.Projects.Where(p => p.Version == engine.Version && p.Channel == engine.Channel))
                {
                    project.BuildStatus = "Not built";
                }
            });
    }

    /// <summary>Repairs are keyed per engine, so a second click on the same engine cannot fetch it twice
    /// while the first is still arriving.</summary>
    internal static string EngineRepairIdentity(string version, string channel) => $"engine:repair:{version}:{channel}";

    /// <summary>
    /// Whether a transfer is writing this engine's own directory right now — an install of the same
    /// version, or a repair of it.
    ///
    /// The exclusive operation lock used to keep this from happening by accident: nothing else could run
    /// while a download did. Taking downloads off that lock was the point, so the rule has to be said on
    /// purpose instead — an engine is not a stable thing to uninstall, repair, or build against until the
    /// transfer that is replacing it has settled.
    /// </summary>
    private bool EngineIsTransferring(string version, string channel)
        => _tasks.FindActive(EngineInstallIdentity(version)) is not null
           || _tasks.FindActive(EngineRepairIdentity(version, channel)) is not null;

    /// <summary>The answer every engine operation gives when its own download has not landed yet.</summary>
    private void RequireEngineAtRest(EngineEntry engine)
    {
        if (EngineIsTransferring(engine.Version, engine.Channel))
        {
            throw new InvalidOperationException(HubStrings.Get("EngineBusyTransferring"));
        }
    }

    /// <summary>
    /// Delete a managed engine directory. Check availability and ask for confirmation
    /// before taking up the work; keep <see cref="RequireEngineAtRest"/> as the guard against moving a tree
    /// a transfer is still writing into.
    /// </summary>
    public async Task UninstallEngineAsync(EngineEntry? requested = null)
    {
        if (RefuseIfBusy())
        {
            return;
        }

        EngineEntry engine;
        PackageEntry package;
        bool? useRecycleBin;
        try
        {
            engine = RequiredEngine(requested);
            RequireEngineAtRest(engine);
            package = ManagedEnginePackage(engine);
            if (State.Projects.Any(p => p.Version == engine.Version && p.Channel == engine.Channel))
            {
                throw new InvalidOperationException(HubStrings.Get("EngineUninstallInUse"));
            }

            var prompt = string.Format(HubStrings.Get("UninstallPrompt"), engine.Version);
            useRecycleBin = await DeleteConfirmation.ShowAsync(Owner, HubStrings.Get("UninstallEngineTitle"),
                "Axmol " + engine.Version, engine.Path, prompt, HubStrings.Get("Uninstall"));
            if (useRecycleBin is null)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(ex);
            return;
        }

        // The directory goes and the bookkeeping follows, so the gated body needs nothing but the package it
        // was handed: every question that could change the answer has already been answered above.
        await ExecuteAsync("Uninstall engine", async token =>
        {
            var result = await _installer.UninstallAsync(package, token, useRecycleBin.Value);
            if (result.Kind == FileOperationResultKind.Cancelled) return;
            if (result.Kind != FileOperationResultKind.Succeeded)
                throw new IOException(string.Format(HubStrings.Get("UninstallFailed"), DeleteConfirmation.FailureReason(result)));
            State.Engines.Remove(engine);
            if (State.DefaultEnginePath == engine.Path)
            {
                State.DefaultEnginePath = State.Engines.FirstOrDefault()?.Path;
            }
        });
    }

    private EngineEntry RequiredEngine(EngineEntry? requested = null) => requested ?? SelectedEngine
        ?? throw new InvalidOperationException("Select an engine first.");

    // ───────────────────────── Engine mirror ─────────────────────────

    /// <summary>
    /// The mirror an engine currently uses, in the form the status line prints.
    ///
    /// Not a Hub setting: the value lives in the engine tree (<c>1k/.env</c> or <c>1k/.gitee</c>),
    /// so it travels with the engine and survives reinstalling Hub. An engine Hub can't map to
    /// either mechanism reports that instead of guessing.
    /// </summary>
    public string MirrorOf(EngineEntry? engine)
    {
        if (engine is null) return HubStrings.Get("MirrorNoEngine");
        return EngineMirror.IsSupported(engine) ? EngineMirror.Current(engine) : HubStrings.Get("MirrorUnknown");
    }

    /// <summary>The mirrors this engine offers; empty when the tree is neither v2 nor v3.</summary>
    public IReadOnlyList<MirrorOption> MirrorOptionsOf(EngineEntry? engine)
        => engine is null ? [] : EngineMirror.Options(engine);

    /// <summary>
    /// Writes the mirror into the engine tree. Nothing is re-downloaded here: the engine reads the
    /// setting the next time it fetches (setup / configure / build), which is exactly why the dialog
    /// says so.
    /// </summary>
    public async Task ApplyEngineMirrorAsync(string mirror, EngineEntry? requested = null) => await ExecuteAsync("SwitchEngineMirror", _ =>
    {
        var engine = RequiredEngine(requested);
        EngineMirror.Apply(engine, mirror);
        Log.Write($"Engine mirror: {engine.Path} -> {mirror} (now {EngineMirror.Current(engine)})");
        return Task.CompletedTask;
    });

    // ───────────────────────── Projects ─────────────────────────

    public async Task<ProjectEntry?> CreateProjectAsync(string name, string parent, EngineEntry? engine, string projectType,
        bool usePrebuilt = false, string? cameraMode = null, bool portrait = false, bool isolated = false,
        bool repair = false, bool forceOverwrite = false)
    {
        ProjectEntry? created = null;
        await RunTaskAsync($"project:create:{parent}:{name}", "Create project", name.Trim(), async (task, token) =>
        {
            var target = engine ?? throw new InvalidOperationException("Install or import an engine first.");
            var prebuiltTarget = BuildTargets.DefaultForHost(target.Version);
            var enablePrebuilt = usePrebuilt && !repair && EnginePrebuilt.Supported(prebuiltTarget);
            if (enablePrebuilt)
            {
                var availability = InspectPrebuilt(target, prebuiltTarget, BuildConfigurations.Default);
                if (!availability.Usable) throw new PrebuiltUnavailableException(prebuiltTarget.Name, BuildConfigurations.Default, availability);
            }
            var project = await _projects.CreateAsync(name.Trim(), parent.Trim(), target, token, projectType, cameraMode,
                portrait, isolated, repair, forceOverwrite, OwnLines(task), OwnCommand(task));
            token.ThrowIfCancellationRequested();
            if (enablePrebuilt) new PrebuiltSettings { Enabled = true }.Save(project);

            var registered = State.Projects.FirstOrDefault(entry => PathEquals(entry.Path, project.Path));
            if (registered is null) State.Projects.Add(project);
            else registered.LastOpened = project.LastOpened;
            SelectedProject = registered ?? project;
            created = SelectedProject;
        }, retryable: false);
        return created;
    }

    public async Task<ProjectEntry?> OpenProjectAsync(string? path)
    {
        if (path is null)
        {
            return null;
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        await ExecuteAsync("Open project", _ =>
        {
            var registered = State.Projects.FirstOrDefault(p => PathEquals(p.Path, fullPath));
            if (registered is not null)
            {
                if (!CheckProjectDirectory(registered)) return Task.CompletedTask;
                ReloadProject(registered);
                SetFeedback(UserFeedback.Info(HubStrings.Get("ProjectAlreadyAdded"), "project-already-added"));
                return Task.CompletedTask;
            }

            var project = StateStore.IsPlainCmakeDirectory(fullPath)
                ? StateStore.CreatePlainCmakeProject(fullPath, ActiveCmakeEngine()?.Version)
                : StateStore.ReadProject(fullPath);
            if (!File.Exists(StateStore.MetadataPath(fullPath))) StateStore.LockProject(project);
            // Adding an existing project counts as project activity.
            project.LastOpened = DateTimeOffset.Now;
            State.Projects.Add(project);
            return Task.CompletedTask;
        });
        return State.Projects.FirstOrDefault(p => PathEquals(p.Path, fullPath));
    }

    public Task ReloadProjectAsync(ProjectEntry? requested = null) => ExecuteAsync("ReloadProject", _ =>
    {
        ReloadProject(requested ?? RequiredProject());
        return Task.CompletedTask;
    });

    private void ReloadProject(ProjectEntry project)
    {
        if (!CheckProjectDirectory(project)) return;
        // Without project metadata, do not replace the entry with import defaults.
        if (!File.Exists(StateStore.MetadataPath(project.Path)))
            throw new FileNotFoundException("Project settings file not found.", StateStore.MetadataPath(project.Path));
        project.ReloadSettings(StateStore.ReadProject(project.Path));
        Log.Write($"{project.Name}: project settings reloaded ({project.Platform} · {project.Configuration}).");
    }

    /// <summary>Default valid engine, or newest valid installed engine, used to invoke axmol CLI for plain CMake projects.</summary>
    private EngineEntry? ActiveCmakeEngine()
        => State.Engines
            .Where(EngineIsValid)
            .DistinctBy(engine => engine.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderByDescending(engine => State.DefaultEnginePath is not null && PathEquals(engine.Path, State.DefaultEnginePath))
            .ThenByDescending(engine => engine.Version, Comparer<string>.Create(EngineReleases.CompareVersions))
            .ThenBy(engine => engine.Channel, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    /// <summary>Installed engines newer than the project's exact binding, ordered with same-major upgrades first.</summary>
    public IReadOnlyList<EngineEntry> ProjectEngineUpgradeCandidates(ProjectEntry project)
        => State.Engines
            .Where(engine => EngineIsValid(engine)
                && EngineReleases.CompareVersions(engine.Version, project.Version) > 0)
            .DistinctBy(engine => engine.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderByDescending(engine => BuildTargets.MajorVersion(engine.Version) == BuildTargets.MajorVersion(project.Version))
            .ThenByDescending(engine => engine.Version, Comparer<string>.Create(EngineReleases.CompareVersions))
            .ThenBy(engine => engine.Channel, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool EngineIsValid(EngineEntry engine)
    {
        try
        {
            var actual = StateStore.ValidateEngine(engine.Path, engine.Channel);
            return actual.Version == engine.Version && actual.Channel == engine.Channel;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Rebinds a registered project to a newer installed engine and invalidates its old build.</summary>
    public async Task UpgradeProjectEngineAsync(ProjectEntry? requested = null)
    {
        if (RefuseIfBusy()) return;

        var project = requested ?? SelectedProject;
        if (project is null || !CheckProjectDirectory(project)) return;
        if (_launchedApps.TryGetValue(project.Path, out var pid) && ProcessRunner.IsRunning(pid))
        {
            await ReportFailureAsync(new InvalidOperationException("ProjectStillRunning"));
            return;
        }
        if (IsProjectPreviewRunning(project))
        {
            await ReportFailureAsync(new InvalidOperationException("UpgradeEngineStopPreview"));
            return;
        }

        var candidates = ProjectEngineUpgradeCandidates(project);
        if (candidates.Count == 0)
        {
            await ReportFailureAsync(new InvalidOperationException("UpgradeEngineNoCandidates"));
            return;
        }

        var selected = await EngineUpgradeDialog.PickAsync(Owner, project, candidates);
        if (selected is null) return;
        if (BuildTargets.MajorVersion(selected.Version) != BuildTargets.MajorVersion(project.Version)
            && await HubDialog.ShowAsync(Owner, HubStrings.Get("UpgradeEngineTitle"),
                string.Format(HubStrings.Get("UpgradeEngineCrossMajorPrompt"), project.Version, selected.Version),
                HubDialogButtons.OkCancel) != HubDialogResult.Ok)
        {
            return;
        }

        await ExecuteAsync("UpgradeEngineTitle", _ =>
        {
            var diskProject = StateStore.ReadProject(project.Path);
            RequireEngineAtRest(selected);
            if (diskProject.Version != project.Version || diskProject.Channel != project.Channel)
                throw new InvalidOperationException("Project metadata changed. Reopen the project before upgrading.");
            if (EngineReleases.CompareVersions(selected.Version, diskProject.Version) <= 0)
                throw new InvalidOperationException("UpgradeEngineNoLongerNewer");
            if (!EngineIsValid(selected)) throw new InvalidOperationException("EngineMissing");

            var oldStatus = project.BuildStatus;
            Action? restore = null;
            try
            {
                restore = ProjectService.UpdateEngineBinding(project, selected);
                project.BuildStatus = "Not built";
                Store.Save(State);
                restore = null;
            }
            catch
            {
                restore?.Invoke();
                project.BuildStatus = oldStatus;
                throw;
            }

            return Task.CompletedTask;
        });
    }

    public async Task RemoveProjectAsync(ProjectEntry? requested = null) => await ExecuteAsync("Remove project from list", _ =>
    {
        var project = requested ?? RequiredProject();
        State.Projects.Remove(project);
        return Task.CompletedTask;
    });

    public async Task<bool> DeleteProjectAsync(ProjectEntry project, bool useRecycleBin = true)
    {
        ValidateProjectDeleteAvailability(project);

        var moved = false;
        await ExecuteAsync("Delete project", async token =>
        {
            var directoryExists = ValidateProjectDeletePath(project);
            if (_launchedApps.TryGetValue(project.Path, out var pid) && ProcessRunner.IsRunning(pid))
                throw new InvalidOperationException(HubStrings.Get("ProjectStillRunning"));
            if (PathEquals(_webPreviewProjectPath, project.Path))
                throw new InvalidOperationException(HubStrings.Get("StopProjectPreviewFirst"));
            if (directoryExists)
            {
                var result = await FileOperation.DeleteAsync(project.Path, useRecycleBin, token);
                if (result.Kind == FileOperationResultKind.Cancelled) return;
                if (result.Kind != FileOperationResultKind.Succeeded)
                    throw new IOException(string.Format(HubStrings.Get("DeleteProjectFailed"), DeleteConfirmation.FailureReason(result)));
            }

            State.Projects.Remove(project);
            try
            {
                Store.Save(State);
            }
            catch (Exception ex)
            {
                State.Projects.Add(project);
                throw new IOException(HubStrings.Get("ProjectDeletedButListSaveFailed"), ex);
            }
            moved = true;
        });
        if (moved)
            SetFeedback(UserFeedback.Success(string.Format(HubStrings.Get("ProjectDeleted"), project.Name), "project-deleted"));
        return moved;
    }

    public void ValidateProjectDeleteAvailability(ProjectEntry project)
    {
        if (IsBusy) throw new InvalidOperationException(HubStrings.Get("DeepLinkBusy"));
        ValidateProjectDeletePath(project);
        if (_launchedApps.TryGetValue(project.Path, out var pid) && ProcessRunner.IsRunning(pid))
            throw new InvalidOperationException(HubStrings.Get("ProjectStillRunning"));
        if (PathEquals(_webPreviewProjectPath, project.Path))
            throw new InvalidOperationException(HubStrings.Get("StopProjectPreviewFirst"));
    }

    internal bool ValidateProjectDeletePath(ProjectEntry project)
    {
        if (!State.Projects.Any(item => PathEquals(item.Path, project.Path)))
            throw new InvalidOperationException(HubStrings.Get("ProjectNoLongerRegistered"));

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Path));
        var root = Path.GetPathRoot(path);
        if (root is not null && PathEquals(path, Path.TrimEndingDirectorySeparator(root)))
            throw new InvalidOperationException(HubStrings.Get("UnsafeProjectDeletePath"));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (IsSameOrParent(path, home) || IsSameOrParent(path, Store.Root))
            throw new InvalidOperationException(HubStrings.Get("UnsafeProjectDeletePath"));

        foreach (var engine in State.Engines)
        {
            if (IsSameOrParent(path, engine.Path))
                throw new InvalidOperationException(HubStrings.Get("UnsafeProjectDeletePath"));
        }

        foreach (var other in State.Projects)
        {
            if (!PathEquals(other.Path, project.Path) && IsWithin(other.Path, path))
                throw new InvalidOperationException(string.Format(HubStrings.Get("ProjectContainsRegisteredProject"), other.Name));
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
            throw new InvalidOperationException(HubStrings.Get("UnsafeProjectDeletePath"));
        return true;
    }

    private static bool PathEquals(string? left, string? right)
        => left is not null && right is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsWithin(string candidate, string parent)
    {
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, comparison);
    }

    private static bool IsSameOrParent(string candidate, string protectedPath)
        => PathEquals(candidate, protectedPath) || IsWithin(protectedPath, candidate);

    private bool CheckProjectDirectory(ProjectEntry project)
    {
        if (Directory.Exists(project.Path)) return true;
        SetFeedback(UserFeedback.Warning(
            string.Format(HubStrings.Get("ProjectFolderMissingHint"), project.Name, project.Path),
            "project-folder-missing:" + project.Path));
        Refresh();
        return false;
    }

    private ProjectEntry RequiredProject() => SelectedProject
        ?? throw new InvalidOperationException("Select a project first.");

    private EngineEntry RequiredEngine(ProjectEntry project)
    {
        var engine = project.IsPlainCmake
            ? ActiveCmakeEngine() ?? throw new InvalidOperationException(HubStrings.Get("CmakeBuildRequiresEngine"))
            : State.Engines.FirstOrDefault(e => e.Version == project.Version && e.Channel == project.Channel)
                ?? throw new InvalidOperationException(HubStrings.Get("EngineMissing"));
        // Every caller of this is about to read the engine tree — a build, a run, a packaging dialog — and
        // a repair swaps that tree underneath them while it lands. Same at-rest rule as the destructive
        // engine operations, stated here so no caller has to remember it.
        RequireEngineAtRest(engine);
        return engine;
    }

    /// <summary>
    /// Entry point for build/run. When <paramref name="selection"/> is null it first pops the
    /// "select build platform" dialog (corresponding to WPF's <c>PickBuildTarget</c>); when a
    /// selection already exists it runs directly.
    /// </summary>
    public async Task BuildAsync(bool configureOnly, BuildSelection? selection = null, ProjectEntry? requested = null)
    {
        if (RefuseIfBusy())
        {
            return;
        }

        var selected = requested ?? SelectedProject;
        if (selected is null)
        {
            return;
        }

        if (!CheckProjectDirectory(selected)) return;

        // A running app holds its own output directory open, so a rebuild started now would fail in a minute
        // with a Windows sharing-conflict sentence from inside the compiler. Hub launched that process, so it
        // says which file is really the reason — and says it before asking for a target, not after the user
        // has answered a dialog for nothing.
        if (_launchedApps.TryGetValue(selected.Path, out var appPid) && ProcessRunner.IsRunning(appPid))
        {
            await ReportFailureAsync(new InvalidOperationException("ProjectStillRunning"));
            return;
        }

        BuildSelection? chosen;
        try
        {
            var selectedEngine = selected.IsPlainCmake
                ? ActiveCmakeEngine()
                : State.Engines.FirstOrDefault(engine => engine.Version == selected.Version && engine.Channel == selected.Channel);
            chosen = selection;
            if (chosen is null)
            {
                var draft = await BuildTargetDialog.PickAsync(Owner, selected,
                    !selected.IsPlainCmake && PrebuiltSettings.Load(selected)?.Enabled == true,
                    (window, target, configuration) => PrebuiltChoiceFor(window, selectedEngine, target, configuration),
                    selectedEngine?.Version);
                if (draft.EngineBuild is { } request)
                {
                    await RunEngineBuildAsync(request);
                    return;
                }
                chosen = draft.Selection;
            }
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(ex);
            return;
        }
        if (chosen is null)
        {
            return;
        }

        var target = chosen.Target;
        var configuration = chosen.Configuration;
        try
        {
            ProjectBuildArguments.Parse(chosen.AdvancedBuildEnabled, chosen.AdditionalBuildParameters);
        }
        catch (InvalidDataException ex)
        {
            await ReportFailureAsync(ex);
            return;
        }

        // Android Release must first obtain the signing configuration when packaging an APK/AAB via Gradle.
        if (target.Family == "android" && configuration == "Release"
            && AndroidReleaseSettings.UsesAndroidGradle(selected)
            && !await EditAndroidReleaseAsync(selected))
        {
            return;
        }

        // A build is the one thing the user waits on with the app open, so it takes a row: an identity that
        // says which project and which target, and a title that reads the same way in the popover as the
        // status line used to.
        await RunTaskAsync($"project:build:{selected.Name}:{target.Id}",
            configureOnly ? "Configure CMake" : "Build project",
            selected.Name + " · " + target.Name,
            async (task, token) =>
        {
            var project = selected;
            SetBuildingProject(project.Path, task);
            try
            {
                if (!CheckProjectDirectory(project)) return;
                token.ThrowIfCancellationRequested();
                BuildTargets.Select(project, target.Id, configuration, chosen.AdvancedBuildEnabled, chosen.AdditionalBuildParameters);
                var engine = RequiredEngine(project);
                if (chosen.UsePrebuilt is bool usePrebuilt)
                    ApplyPrebuiltPreference(project, engine, usePrebuilt);

                if (project.Platform == "windows-x64")
                {
                    UpdateTools(await DetectAsync(token));
                }

                project.BuildStatus = configureOnly ? "Configuring" : "Building";
                Store.Save(State);

                try
                {
                    _androidPasswords.TryGetValue(project.Path, out var passwords);
                    await _projects.BuildAsync(project, engine, configureOnly, token, passwords, OwnLines(task),
                        OwnCommand(task, () => RecordProjectActivity(project)), chosen.Cleanup);
                    project.BuildStatus = configureOnly ? "Configured" : "Succeeded";
                }
                catch (OperationCanceledException)
                {
                    project.BuildStatus = "Cancelled";
                    throw;
                }
                catch
                {
                    project.BuildStatus = "Failed";
                    throw;
                }
                finally
                {
                    Store.Save(State);
                }
            }
            finally
            {
                if (ReferenceEquals(_activeBuildTask, task)) SetBuildingProject(null, null);
            }

        }, retryable: chosen.Cleanup is null);
    }

    internal static bool RunsOutsideWorkspaceGate(string family) => family is "windows" or "wasm";

    /// <summary>
    /// Launch the app. This is neither a task nor an operation: no row, no gate, nothing to cancel, no exit
    /// code to report. The ruling was 「Hub 不做调试器」 — Hub starts the artifact and lets go — so an app left
    /// running for an hour must not grey out a page, hold the exclusive slot, or turn "the user closed the
    /// window" into an error dialog. Two things stay Hub's own failures: the process that never came up, and
    /// the one that died on contact.
    /// </summary>
    public async Task RunAsync(ProjectEntry? requested = null,
        Func<IReadOnlyList<AndroidDevice>, Task<AndroidDevice?>>? pickAndroidDevice = null)
    {
        if (_webPreview is not null && (requested is null || PathEquals(_webPreviewProjectPath, requested.Path)))
        {
            StopWebPreview();
            return;
        }

        long? launchToken = null;
        var ownsAndroidRun = false;
        string? androidOutcome = null;
        var androidFailed = false;
        try
        {
            var project = requested ?? RequiredProject();
            if (!CheckProjectDirectory(project)) return;
            if (_webPreview is not null)
                throw new InvalidOperationException(HubStrings.Get("AnotherProjectPreviewRunning"));
            if (project.BuildStatus != "Succeeded")
            {
                throw new InvalidOperationException("Build successfully before Run.");
            }

            var family = BuildTargets.Get(project.Platform).Family;
            var engine = RequiredEngine(project);
            string? androidSerial = null;
            string? androidDeviceName = null;
            if (RunsOutsideWorkspaceGate(family))
            {
                var title = HubStrings.Get("Run project") + " · " + project.Name;
                launchToken = BeginTaskStatus(title);
                if (family == "windows")
                {
                    UpdateTools(await DetectAsync(CancellationToken.None));
                    var pid = await _projects.LaunchAsync(project, engine);
                    _launchedApps[project.Path] = pid;
                    RecordProjectActivity(project);
                    Log.Write($"{project.Name} launched (pid {pid}).");
                    SetTaskStatus(title, launchToken.Value, StatusPhase.Ready);
                    WatchEarlyExit(project, pid, launchToken.Value);
                }
                else
                {
                    var preview = await _platformBuilds.StartWebPreviewAsync(project, engine, openBrowser: true, CancellationToken.None);
                    _webPreview = preview;
                    _webPreviewProjectPath = project.Path;
                    RecordProjectActivity(project);
                    SetTaskStatus(HubStrings.Get("Run project") + " · " + preview.Url, launchToken.Value, StatusPhase.Ready);
                    _ = WatchWebPreviewExitAsync(preview);
                }
                return;
            }

            if (family == "android")
            {
                if (project.IsPlainCmake)
                {
                    ProjectService.ValidateBuildReceipt(project, engine);
                    _ = PlatformBuildService.FindArtifact(project);
                }
                if (_androidRunPending || RefuseIfBusy()) return;
                _androidRunPending = ownsAndroidRun = true;
                SetAndroidRunState(project.Path, "AndroidRunDetecting");
                launchToken = BeginTaskStatus(HubStrings.Get("AndroidRunDetectingStatus"));
                var devices = await QueryAndroidDevicesAsync(engine, CancellationToken.None);
                var available = devices.Where(device => device.State == "device").ToArray();
                if (available.Length == 0)
                {
                    var detail = devices.Count == 0 ? HubStrings.Get("AndroidNoDevices")
                        : string.Join("\n", devices.Select(device => device.Serial + " · " + HubStrings.Get(device.State)));
                    throw new InvalidOperationException(detail + "\n\n" + HubStrings.Get("AndroidDeviceHint"));
                }

                AndroidDevice? chosen;
                if (available.Length == 1) chosen = available[0];
                else if (pickAndroidDevice is not null)
                {
                    SetAndroidRunState(project.Path, "AndroidRunChoosing");
                    SetTaskStatus(HubStrings.Get("AndroidRunChoosingStatus"), launchToken.Value);
                    chosen = await pickAndroidDevice(devices);
                }
                else throw new InvalidOperationException(HubStrings.Get("SelectAndroidDevice"));
                if (chosen is null)
                {
                    androidOutcome = HubStrings.Get("AndroidRunCancelled");
                    return;
                }
                if (!available.Any(device => device.Serial == chosen.Serial))
                    throw new InvalidOperationException(HubStrings.Get("SelectAndroidDevice"));
                androidSerial = chosen.Serial;
                androidDeviceName = chosen.DisplayName;
                Log.Write("Android run device: " + androidSerial);
            }

            // Every other target goes through the engine's own command, and that one is awaited: for a deploy,
            // the command returning is the answer rather than the app exiting, so the exit code still means
            // something Hub can act on.
            var launchRequested = false;
            var launchStarted = false;
            await ExecuteAsync("Run project", async token =>
            {
                launchStarted = true;
                if (ownsAndroidRun)
                {
                    SetAndroidRunState(project.Path, "AndroidRunStarting");
                    SetStatus(string.Format(HubStrings.Get("AndroidRunStartingStatus"), project.Name, androidDeviceName));
                }
                var result = await _projects.RunAsync(project, engine, token, androidSerial,
                    onCommand: (_, _) => Dispatcher.UIThread.Post(() => RecordProjectActivity(project)));
                if (result.ExitCode != 0)
                {
                    throw new InvalidOperationException($"Application exited with code {result.ExitCode}.");
                }
                launchRequested = true;
            });
            if (ownsAndroidRun && launchStarted)
            {
                androidFailed = !launchRequested && LastError.Length > 0;
                androidOutcome = launchRequested
                    ? string.Format(HubStrings.Get("AndroidRunRequested"), androidDeviceName)
                    : HubStrings.Get(androidFailed ? "AndroidRunFailed" : "AndroidRunCancelled");
            }
        }
        catch (Exception ex)
        {
            // Not on the gate, so nothing upstream catches this: the launch path has to be as loud as the
            // operations that still run under it.
            if (ownsAndroidRun)
            {
                androidFailed = true;
                androidOutcome = HubStrings.Get("AndroidRunFailed");
            }
            await ReportFailureAsync(ex, launchToken);
        }
        finally
        {
            if (ownsAndroidRun)
            {
                _androidRunPending = false;
                SetAndroidRunState(null, null);
                if (launchToken is { } owner)
                    ShowAndroidRunOutcome(androidOutcome ?? HubStrings.Get("AndroidRunCancelled"), owner, androidFailed);
            }
        }
    }

    /// <summary>
    /// An app that is gone after three seconds never got going; anything later is the user closing it,
    /// which is not an event Hub reports. The pid is polled rather than waited on precisely because no handle
    /// is kept: Hub asked for a launch, not for a session.
    /// </summary>
    private async void WatchEarlyExit(ProjectEntry project, int pid, long owner)
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (ProcessRunner.IsRunning(pid))
        {
            return;
        }

        _launchedApps.Remove(project.Path);
        var sentence = string.Format(HubStrings.Get("AppExitedEarly"), project.Name);
        Log.Write(sentence);
        if (_displayedTaskToken == owner) SetStatus(sentence, StatusPhase.Error);
        if (!SuppressDialogs)
        {
            await HubDialog.ShowAsync(Owner, HubStrings.Get("OperationFailed"), sentence);
        }
    }

    /// <summary>Whether the wasm preview server is up — the answer the 运行 button needs in order to say
    /// 停止 instead, and the reason this is a property rather than a local in <see cref="RunAsync"/>.</summary>
    public bool WebPreviewRunning => _webPreview is not null;
    public bool IsProjectPreviewRunning(ProjectEntry project) => PathEquals(_webPreviewProjectPath, project.Path);

    public string WebPreviewUrl => _webPreview?.Url ?? "";

    private async Task WatchWebPreviewExitAsync(PlatformBuildService.WebPreview preview)
    {
        Exception? failure = null;
        try
        {
            await preview.Server;
        }
        catch (OperationCanceledException) when (preview.Stop.IsCancellationRequested)
        {
            // The runner confirms exit before propagating cancellation.
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        var requested = preview.Stop.IsCancellationRequested;
        preview.Stop.Dispose();
        if (!ReferenceEquals(_webPreview, preview)) return;
        _webPreview = null;
        _webPreviewProjectPath = null;
        Changed?.Invoke();

        if (failure is not null)
            await ReportFailureAsync(requested
                ? new IOException(HubStrings.Get("WebPreviewStopFailed") + " · " + preview.Url, failure)
                : failure);
        else if (requested)
            SetStatus(HubStrings.Get("WebPreviewStopped") + " · " + preview.Url);
    }

    private void StopWebPreview()
    {
        if (_webPreview is not { } preview || preview.Stop.IsCancellationRequested) return;
        SetStatus(HubStrings.Get("WebPreviewStopping") + " · " + preview.Url, StatusPhase.Working);
        PlatformBuildService.StopWebPreview(preview);
    }

    /// <summary>Opens the Android release settings. The projects page's "Android release settings" button calls it directly.</summary>
    public async Task<bool> EditAndroidReleaseAsync(ProjectEntry project)
    {
        if (!CheckProjectDirectory(project)) return false;
        try
        {
            _androidPasswords.TryGetValue(project.Path, out var previous);
            var dialog = new AndroidReleaseWindow(project, EngineTools(RequiredEngine(project)), _runner, previous);
            var result = Owner is null ? await dialog.ShowDialog<HubDialogResult>(null!) : await dialog.ShowDialog<HubDialogResult>(Owner);
            if (result != HubDialogResult.Ok)
            {
                return false;
            }

            if (!CheckProjectDirectory(project)) return false;
            _androidPasswords[project.Path] = dialog.Passwords!;
            project.BuildStatus = "Not built";
            Store.Save(State);
            Refresh();
            return true;
        }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(Owner, HubStrings.Get("AndroidReleaseSettings"), ex.Message);
            return false;
        }
    }

    // ───────────────────────── Open and editors ─────────────────────────

    public void Open(string path, params string[] arguments) => _runner.Open(path, arguments.Length == 0 ? null : arguments);

    public async Task OpenProjectFolderAsync(ProjectEntry? requested = null) => await ExecuteAsync("Open project folder", _ =>
    {
        var project = requested ?? RequiredProject();
        if (!CheckProjectDirectory(project)) return Task.CompletedTask;
        Open(project.Path);
        return Task.CompletedTask;
    });

    public async Task OpenProjectTerminalAsync(ProjectEntry? requested = null)
    {
        try
        {
            var project = requested ?? RequiredProject();
            if (!CheckProjectDirectory(project)) return;
            var engineRoot = project.IsPlainCmake
                ? ActiveCmakeEngine()?.Path
                : State.Engines.FirstOrDefault(e => e.Version == project.Version && e.Channel == project.Channel)?.Path;
            await OpenTerminalAsync(project.Path, engineRoot);
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(ex);
        }
    }

    public async Task OpenEngineFolderAsync(EngineEntry? requested = null) => await ExecuteAsync("Open engine folder", _ =>
    {
        Open(RequiredEngine(requested).Path);
        return Task.CompletedTask;
    });

    public async Task OpenEngineTerminalAsync(EngineEntry? requested = null)
    {
        try
        {
            var engine = RequiredEngine(requested);
            await OpenTerminalAsync(engine.Path, engine.Path);
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(ex);
        }
    }

    private async Task OpenTerminalAsync(string directory, string? engineRoot)
    {
        if (!await TerminalLauncher.TryOpenAsync(directory, engineRoot, Log.Write))
            await ReportFailureAsync(new InvalidOperationException("OpenTerminalFailed"));
    }

    // ───────────────────────── Prebuilt engine libraries ─────────────────────────

    public PrebuiltAvailability InspectPrebuilt(EngineEntry engine, BuildTarget target, string configuration)
        => EnginePrebuilt.Inspect(engine, target, configuration, _prebuiltState);

    internal PrebuiltChoiceState PrebuiltChoiceFor(Window owner, EngineEntry? engine, BuildTarget target, string configuration)
    {
        if (engine is null || !EnginePrebuilt.Supported(target)) return default;
        var availability = InspectPrebuilt(engine, target, configuration);
        return new(availability, PrebuiltBuildOffer(engine, target, configuration, availability) is { } offer
            ? () => offer(owner) : null);
    }

    private Func<Window, Task<EngineBuildRequest?>>? PrebuiltBuildOffer(EngineEntry engine, BuildTarget target,
        string configuration, PrebuiltAvailability availability)
        => !availability.Usable && EnginePrebuilt.BuildableTargets(engine).Contains(target)
            ? owner => RefuseIfBusy() ? Task.FromResult<EngineBuildRequest?>(null)
                : EngineBuildWindow.PickAsync(owner, engine, [target], configuration,
                    (selectedTarget, selectedConfig) => InspectPrebuilt(engine, selectedTarget, selectedConfig))
            : null;

    public async Task BuildEngineAsync(EngineEntry? requested = null)
    {
        if (RefuseIfBusy()) return;
        var engine = RequiredEngine(requested);
        var request = await EngineBuildWindow.PickAsync(Owner, engine, EnginePrebuilt.BuildableTargets(engine),
            inspectPrebuilt: (target, configuration) => InspectPrebuilt(engine, target, configuration));
        if (request is not null) await RunEngineBuildAsync(request);
    }

    internal async Task RunEngineBuildAsync(EngineBuildRequest request)
    {
        var (engine, target, configuration, cleanup) = request;
        await RunTaskAsync($"engine:hostbuild:{engine.Path}:{target.Id}:{configuration}", "Build engine",
            $"{engine.Version} · {target.Name} · {configuration}", async (task, token) =>
        {
            RequireEngineAtRest(engine);
            await _engineBuild.BuildAsync(engine, target, configuration, token, OwnLines(task), OwnCommand(task), cleanup);
        }, retryable: cleanup is null);
        Refresh();
    }

    /// <summary>
    /// Opens the project's "prebuilt library settings". Changing the link mode invalidates old
    /// artifacts, so the build status is reset after saving.
    /// </summary>
    public async Task<bool> EditPrebuiltAsync(ProjectEntry project)
    {
        if (RefuseIfBusy() || !CheckProjectDirectory(project)) return false;
        try
        {
            var target = BuildTargets.Get(project.Platform);
            if (!EnginePrebuilt.Supported(target) || !target.CanBuildOn(BuildTargets.Host)) return false;
            var engine = RequiredEngine(project);
            var availability = InspectPrebuilt(engine, target, project.Configuration);
            var enabled = PrebuiltSettings.Load(project)?.Enabled == true;
            var dialog = new PrebuiltWindow(project, engine, target, availability, enabled,
                PrebuiltBuildOffer(engine, target, project.Configuration, availability));
            var result = await dialog.ShowDialog<HubDialogResult>(Owner!);
            if (dialog.BuildRequest is { } request) await RunEngineBuildAsync(request);
            if (result != HubDialogResult.Ok || RefuseIfBusy() || !CheckProjectDirectory(project)) return false;
            if (!ApplyPrebuiltPreference(project, engine, dialog.Enabled)) return false;
            Store.Save(State);
            Refresh();
            return true;
        }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(Owner, HubStrings.Get("PrebuiltSettings"), ex.Message);
            return false;
        }
    }

    private bool ApplyPrebuiltPreference(ProjectEntry project, EngineEntry engine, bool enabled)
    {
        if (!_projects.SetPrebuiltPreference(project, engine, enabled)) return false;
        Log.Write(HubStrings.Get("PrebuiltSaved"));
        return true;
    }

    // ───────────────────────── Code editors ─────────────────────────

    private IReadOnlyList<EditorBinding>? _detectedEditors;

    /// <summary>
    /// Editors found on this machine, probed on first use and then cached: existence tests, one <c>vswhere</c>
    /// spawn and — on macOS — a scan of <c>/Applications</c> are not something a page should pay for on every
    /// repaint. What was found is logged once, so "the list is missing an application" can be answered from the
    /// log instead of by guesswork.
    /// </summary>
    public IReadOnlyList<EditorBinding> DetectedEditors => _detectedEditors ??= DetectAndLog();

    /// <summary>Probes again, for the editor the user installed while Hub was open.</summary>
    public void RefreshDetectedEditors()
    {
        _detectedEditors = DetectAndLog();
        Changed?.Invoke();
    }

    private IReadOnlyList<EditorBinding> DetectAndLog()
    {
        var found = CodeEditors.Detect();
        Log.Write($"Editors detected ({found.Count}): " + string.Join(", ", found.Select(binding => binding.Preset.DisplayName)));
        return found;
    }

    /// <summary>
    /// What a project would open with right now: the global default, then the first editor found.
    /// Null means nothing usable is configured — a state the pages show, rather than an exception at launch time.
    /// </summary>
    public EditorBinding? EffectiveEditor() => CodeEditors.Resolve(DetectedEditors, State);

    /// <summary>Opens the project in the effective editor.</summary>
    public async Task OpenEditorAsync(ProjectEntry? requested = null) => await ExecuteAsync("OpenInEditor", _ =>
    {
        var project = requested ?? RequiredProject();
        if (!CheckProjectDirectory(project)) return Task.CompletedTask;
        var binding = EffectiveEditor();
        if (binding is null)
        {
            throw new InvalidOperationException(HubStrings.Get("NoEditorFound"));
        }

        // Hub opens its workspace in this window; only external editors need a process. Their launch
        // convention still comes from the binding's path (bundle versus executable), not the product.
        if (binding.Preset.Id == CodeEditors.BuiltInId)
        {
            var open = OpenWorkspaceRequested ?? throw new InvalidOperationException("The workspace host is unavailable.");
            open(project.Path);
        }
        else
        {
            var (fileName, arguments) = CodeEditors.LaunchPlan(binding.Path, EditorTargets.ForEditor(project, binding));
            _runner.Launch(fileName, arguments);
        }
        RecordProjectActivity(project);
        return Task.CompletedTask;
    });

    /// <summary>Opens a single file in an external editor, jumping to optional 1-based line and column.</summary>
    public void OpenFileInExternalEditor(EditorBinding binding, string filePath, int? line = null, int? column = null)
    {
        var (fileName, arguments) = CodeEditors.LaunchFilePlan(binding, filePath, line, column);
        _runner.Launch(fileName, arguments);
    }

    /// <summary>
    /// Records the global default editor and returns whether the path was accepted.
    /// The caller gets the verdict because "select an editor" failing silently is how a saved application came to
    /// look unselected forever; an unacceptable path is refused here and said out loud by the page.
    /// </summary>
    public async Task<bool> SelectEditorAsync(string id, string path)
    {
        var editor = new CodeEditor(id, path);
        if (CodeEditors.Bind(editor) is not { } binding)
        {
            // Say *why* in the log: "not found" and "a folder that is not an application" are different mistakes,
            // and a silent refusal is what made browsing for an editor look like a button that does nothing.
            var folded = CodeEditors.ApplicationBundle(path) ?? path;
            Log.Write($"Editor selection rejected: {id} · {path} (bundle: {folded}, on disk: {File.Exists(folded) || Directory.Exists(folded)})");
            SetFeedback(UserFeedback.Error(HubStrings.Get("NoEditorFound"), "editor-not-found"));
            return false;
        }

        State.CodeEditor = new CodeEditor(binding.Preset.Id, binding.Path);
        Store.Save(State);
        Log.Write($"Selected editor: {binding.Preset.DisplayName} · {binding.Path}");
        Refresh();
        await Task.CompletedTask;
        return true;
    }

    // ───────────────────────── Toolchains ─────────────────────────

    private void UpdateTools(List<ToolchainComponent> values)
    {
        Components = values;
        ComponentsChanged?.Invoke();
    }

    /// <summary>
    /// The engine currently used for probing on the toolchains page: the page's engine selection
    /// first, then the default engine, then the first one.
    /// A toolchain belongs to a **specific engine tree** (one set per version), so it must bind to a
    /// concrete engine rather than being global.
    /// </summary>
    /// <summary>The tool root inside the engine tree (<c>&lt;engine&gt;/tools/external</c>) — where Hub gets the tools it still calls directly.</summary>
    private static string EngineTools(EngineEntry engine) => EngineToolchain.ToolRoot(engine);

    private EngineEntry? ToolEngine =>
        ToolchainEngine
        ?? State.Engines.FirstOrDefault(engine => engine.Path == State.DefaultEnginePath)
        ?? State.Engines.FirstOrDefault();

    /// <summary>
    /// Toolchain probing. The source of truth is the engine's bundled <c>1k/build.profiles</c>
    /// (expected versions) + the official install location <c>&lt;engine&gt;/tools/external</c>
    /// (what's actually installed) — Hub no longer keeps its own tool version manifest.
    /// </summary>
    public Task<List<ToolchainComponent>> DetectAsync(CancellationToken token = default)
    {
        var target = ToolTarget ?? BuildTargets.All[0];
        if (ToolEngine is not { } engine)
        {
            return Task.FromResult<List<ToolchainComponent>>(
                [new("Axmol engine", ComponentStatus.Missing, "Import an Axmol engine to inspect its toolchain.")]);
        }

        return _engineToolchain.InspectAsync(engine, target.Id, token);
    }

    public async Task VerifyToolchainsAsync() =>
        await ExecuteAsync("Verify toolchains", async token => UpdateTools(await DetectAsync(token)));

    public async Task ChangeToolTargetAsync(BuildTarget? target)
    {
        if (!_targetReady)
        {
            return;
        }

        ToolTarget = target;
        UpdateTargetHint();
        await ExecuteAsync("Verify toolchains", async token => UpdateTools(await DetectAsync(token)));
    }

    /// <summary>
    /// Environment prep: runs the engine's own <c>setup.ps1</c>.
    ///
    /// **This is not "Hub installing tools"** — the toolchain is installed by the engine's
    /// <c>1k/1kiss.ps1</c> into <c>&lt;engine&gt;/tools/external</c>. Hub passes <c>-hub</c> so
    /// <c>AX_ROOT</c> and <c>PATH</c> remain process-local; on Windows setup may still change the
    /// current user's PowerShell execution policy, so callers must **confirm with the user first**.
    /// </summary>
    public async Task RunEngineSetupAsync(string? platform = null)
    {
        // The engine's own setup.ps1 is minutes of installs, and Hub cannot say how long: it is the third
        // change that takes a row. The identity is per engine version because that is what the row is about,
        // and pressing it again for the same version must not stack a second row.
        await RunTaskAsync($"engine:setup:{ToolEngine?.Version ?? "none"}", "Run engine setup",
            ToolEngine?.Version, async (task, token) =>
        {
            var engine = ToolEngine ?? throw new InvalidOperationException("Import an Axmol engine first.");
            var target = ToolTarget ?? BuildTargets.All[0];
            if (platform is null && !target.CanBuildOn(BuildTargets.Host))
            {
                throw new PlatformNotSupportedException(HubStrings.Get("RequiresHost") + string.Join(" / ", target.Hosts));
            }

            var effective = platform ?? AxmolCommandMap.Target(target).Platform;
            var result = await _setup.RunAsync(engine, new SetupOptions(effective), token, OwnLines(task), OwnCommand(task));
            Log.Write($"{effective}: {result.Describe()}");
            if (result.Outcome == SetupOutcome.NeedsPowerShell)
            {
                // The host-shell card directly above this button is the fix, so it must be showing the reason the
                // dialog just gave. Re-probing is a filesystem walk: cheap at the one moment it matters, and it
                // needs no chained confirmation dialog (the error dialog already named the cause).
                HostShell = HostPowerShell.Probe();
                HostShellChanged?.Invoke();
            }

            // When developer mode is off, setup.ps1 exits 0 but installs nothing — that fake success must be reported as failure.
            if (!result.Succeeded)
            {
                if (result.Outcome == SetupOutcome.Failed && result.ExitCode != 0)
                    throw new ProcessFailedException(result.Describe(), result.ExitCode, result.Output, result.Error);
                throw new InvalidOperationException(result.Outcome == SetupOutcome.Failed && result.Error.Length > 0
                    ? result.Error : result.Describe());
            }
            UpdateTools(await DetectAsync(token));
        });
    }

    /// <summary>
    /// Completes asynchronous host discovery: Unix user shell environment, then the PowerShell version.
    /// Filesystem probes use the resulting cached snapshot without spawning a shell on the UI thread.
    ///
    /// Never awaited and hard-bounded, for the same reasons as <see cref="RefreshEngineIndexAsync"/>: the window
    /// must come up without waiting on a child process, and a pwsh that hangs must not hang the shell with it.
    /// The result is applied only if nothing else changed the verdict meanwhile — a user who pressed Re-check or
    /// installed in the meantime must not be overwritten by a stale answer, which is why the guard compares both
    /// the state it asked about.
    /// </summary>
    private async void CompleteHostShellVersionAsync()
    {
        var initial = HostShell;
        if (OperatingSystem.IsWindows() && initial.State != HostShellState.Unknown) return;

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.Run(() => HostEnvironment.EnsureAsync(deadline.Token), deadline.Token);
            var probed = HostPowerShell.Probe();
            if (probed == initial && initial.State != HostShellState.Unknown) return;
            var refined = await HostPowerShell.ProbeVersionAsync(_runner, probed, deadline.Token);
            Dispatcher.UIThread.Post(() =>
            {
                if (HostShell != initial) return;
                HostShell = refined;
                HostShellChanged?.Invoke();
                Log.Write(refined.Describe());
            });
        }
        catch (Exception ex)
        {
            // The card keeps saying "unconfirmed", which is the truth. A version probe that failed is not a
            // reason to interrupt anyone.
            Log.Write("Host PowerShell version probe: " + ex.Message);
        }
    }

    /// <summary>
    /// Re-probes the host PowerShell and resolves the version. Together with
    /// <see cref="CompleteHostShellVersionAsync"/> this is the only place a pwsh process is started (once,
    /// ~190 ms measured); the page constructor and <c>Refresh()</c> use the process-free
    /// <see cref="HostPowerShell.Probe"/>.
    /// </summary>
    public async Task RefreshHostShellAsync()
    {
        await ExecuteAsync("Check PowerShell 7", async token =>
        {
            await HostEnvironment.RefreshAsync(token);
            var probed = HostPowerShell.Probe();
            Log.Write(probed.Describe());
            HostShell = await HostPowerShell.ProbeVersionAsync(_runner, probed, token);
            HostShellAwaitingTerminal = false;
            HostShellChanged?.Invoke();
            Log.Write(HostShell.Describe());
        });
    }

    /// <summary>
    /// Installs PowerShell 7 on this machine. The one operation in Hub that writes outside the engine tree and
    /// the only one whose confirmation has to name the road it will take (UAC prompt, sudo password in a
    /// terminal window, or "Hub cannot do this here").
    ///
    /// Success is decided by the probe afterwards, never by an installer's exit code — the same distrust
    /// <see cref="EngineSetupService"/> applies to <c>setup.ps1</c> exiting 0 having installed nothing.
    /// </summary>
    public async Task InstallHostShellAsync()
    {
        var preflight = BeginTaskStatus(HubStrings.Get("Install PowerShell 7"));
        try
        {
            await HostEnvironment.EnsureAsync();
            HostShell = HostPowerShell.Probe();
            HostShellChanged?.Invoke();
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(ex, preflight);
            return;
        }
        SetTaskStatus(HubStrings.Get("Ready"), preflight, StatusPhase.Ready);

        // Only the MSI road is a download, so only it goes on the queue. <see cref="HostShellPlan"/> answers
        // MSI exactly when nothing named winget is on PATH, and <c>InstallAsync</c>'s own rule then has no
        // other road to take — so this branch cannot flip after the decision. The other two stay under the
        // lock: winget is a subprocess Hub cannot meter, and the terminal bootstrap hands a script to a
        // window Hub can neither read nor close. A queue row for either would show numbers it does not have
        // and a cancel that stops nothing.
        if (HostShellPlan != HostShellMethod.GitHubMsi)
        {
            await ExecuteAsync("Install PowerShell 7", token => InstallHostShellAsync(token, DownloadProgress()));
            return;
        }

        await EnqueueTask("hostshell:msi", "TaskHostShell", null, "Install PowerShell 7",
            (item, token) => InstallHostShellAsync(token, ByteProgress(item)));
    }

    private async Task InstallHostShellAsync(CancellationToken token, IProgress<DownloadProgress> progress)
    {
        Log.Write($"Installing the host PowerShell; planned road: {HostShellPlan}.");
        var result = await _hostShellInstaller.InstallAsync(progress, token);
        Log.Write($"{result.Method}: {result.Detail}");
        await HostEnvironment.RefreshAsync(token);
        HostShell = await HostPowerShell.ProbeVersionAsync(_runner, HostPowerShell.Probe(), token);
        HostShellChanged?.Invoke();
        Log.Write(HostShell.Describe());
        if (result.Outcome == HostShellInstallOutcome.LaunchedInTerminal)
        {
            // Hub handed the script to a terminal it cannot read. Reporting that as a completed install
            // would be a false success, and reporting it as a failure would be a false alarm: the status
            // line says where it went and what to press afterwards.
            SetStatus(HubStrings.Get("HostShellInTerminal"));
            HostShellAwaitingTerminal = true;
            HostShellChanged?.Invoke();
            return;
        }

        if (result.Outcome != HostShellInstallOutcome.Ready)
        {
            throw new HostShellInstallException(result, HostShell);
        }
    }

    // ───────────────────────── Android devices ─────────────────────────

    private Task<IReadOnlyList<AndroidDevice>> QueryAndroidDevicesAsync(EngineEntry engine, CancellationToken token)
        => new AndroidDeviceService(_runner, engine).DevicesAsync(cancellation: token);

    // ───────────────────────── Settings ─────────────────────────

    public void SetProjectDirectory(string directory)
    {
        var path = PreferencesStore.VerifyDirectory(directory);
        var previous = Preferences.ProjectDirectory;
        Preferences.ProjectDirectory = path;
        try
        {
            PreferencesStore.Save(Preferences);
        }
        catch
        {
            Preferences.ProjectDirectory = previous;
            throw;
        }

        ProjectDirectory = path;
        Refresh();
        SetFeedback(UserFeedback.Success(HubStrings.Get("DefaultProjectsChanged"), "project-directory-changed"));
    }

    public void Dispose()
    {
        _tasks.Changed -= OnTaskQueueChanged;
        // A preview server outlives the page that started it, so shutdown has to take it with the rest of the
        // things this class leaves no orphans in.
        if (_webPreview is { } preview)
        {
            PlatformBuildService.StopWebPreview(preview);
        }

        _http.Dispose();
    }
}
