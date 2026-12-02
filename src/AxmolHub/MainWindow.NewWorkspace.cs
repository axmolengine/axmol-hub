using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

public partial class MainWindow
{
    private NewWorkspaceView? _newWorkspace;
    private CloneRepositoryView? _cloneRepository;
    private Control? _workspacePickerFocus;
    private bool _pickingWorkspaceFolder;
    private string? _lastCloneParent;

    private async Task OpenWorkspaceFolderAsync()
    {
        if (_pickingWorkspaceFolder) return;
        _pickingWorkspaceFolder = true;
        CloseGlobalSearch(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseSettings(restoreFocus: false);
        var chat = _chat;
        try
        {
            var result = await Pickers.PickFolderAsync(this, HubStrings.Get("GroupNewWorkspaceTip"));
            // A data-root switch or window close can invalidate the destination while the native picker is up.
            if (!IsVisible || !ReferenceEquals(chat, _chat) || result.Outcome == PickOutcome.Cancelled) return;
            string? error = result.Outcome == PickOutcome.NotLocal ? HubStrings.Get("ChatFolderNotLocal")
                : result.Path is not { Length: > 0 } ? HubStrings.Get("LocalPathRequired")
                : OpenWorkspaceFolder(result.Path) is { } verdict ? WorkspaceRejectionMessage(verdict, result.Path)
                : null;
            if (error is not null) ShowFeedback(UserFeedback.Warning(error, "open-workspace"));
        }
        catch (Exception ex)
        {
            ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace"));
        }
        finally { _pickingWorkspaceFolder = false; }
    }

    internal WorkspacePathVerdict? OpenWorkspaceFolder(string path)
    {
        using var batch = BeginNavigationHistoryBatch();
        var (_, verdict) = _chat.OpenWorkspaceConversation(path);
        if (verdict is not null) return verdict;
        CloseGlobalSearch(restoreFocus: false);
        CloseNewWorkspace(restoreFocus: false);
        CloseSettings(restoreFocus: false);
        NavigateTo("Assistant");
        BuildWorkspaceContent();
        ShowWorkspace();
        _workspaceView?.ShowFiles();
        batch.Commit();
        return null;
    }

    private void OpenWorkspaceWithFeedback(string path)
    {
        try
        {
            if (OpenWorkspaceFolder(path) is { } verdict)
                ShowFeedback(UserFeedback.Warning(WorkspaceRejectionMessage(verdict, path), "open-workspace"));
        }
        catch (Exception ex)
        {
            ShowFeedback(UserFeedback.Warning(ex.Message, "open-workspace"));
        }
    }

    private void OpenEngineWorkspace(string path) => OpenWorkspaceWithFeedback(path);

    private void RegisterCreatedWorkspace(ProjectEntry project)
    {
        try
        {
            if (_chat.AddWorkspace(project.Path) is { } verdict)
            {
                ShowFeedback(UserFeedback.Warning(string.Format(HubStrings.Get("ProjectWorkspaceFailed"),
                    WorkspaceRejectionMessage(verdict, project.Path)), "project-workspace"));
                return;
            }
            SetStatus(HubStrings.Get("ProjectWorkspaceCreated"));
        }
        catch (Exception ex)
        {
            ShowFeedback(UserFeedback.Warning(string.Format(HubStrings.Get("ProjectWorkspaceFailed"), ex.Message),
                "project-workspace"));
        }
    }

    internal static string WorkspaceRejectionMessage(WorkspacePathVerdict verdict, string path) => verdict switch
    {
        WorkspacePathVerdict.ProtectedRoot => HubStrings.Get("ChatWorkspaceProtected"),
        WorkspacePathVerdict.OutsideRoots => HubStrings.Get("ChatWorkspaceOutside"),
        _ => HubStrings.Get("ChatWorkspaceRejected") + path,
    };

    private void InitializeNewWorkspace()
    {
        NewWorkspaceScrim.PointerPressed += (_, e) => { CloseNewWorkspace(); e.Handled = true; };
        NewWorkspaceOverlayHost.SizeChanged += (_, _) => SyncNewWorkspaceSize();
        AddHandler(KeyDownEvent, OnNewWorkspaceKeyDown, RoutingStrategies.Tunnel);
    }

    private void SyncNewWorkspaceSize()
    {
        var preferred = _newWorkspace?.PreferredHeight ?? _cloneRepository?.PreferredHeight ?? 244;
        NewWorkspaceCard.Width = Math.Min(600, Math.Max(0, NewWorkspaceOverlayHost.Bounds.Width - 48));
        NewWorkspaceCard.Height = Math.Min(preferred,
            Math.Max(0, NewWorkspaceOverlayHost.Bounds.Height - 28));
    }

    private void OpenNewWorkspace()
    {
        if (NewWorkspaceOverlayHost.IsVisible) return;
        _workspacePickerFocus = _globalSearchFocusHandoff ?? FocusManager?.GetFocusedElement() as Control;
        CloseGlobalSearch(restoreFocus: false);
        CloseSettings(restoreFocus: false);
        _newWorkspace = new NewWorkspaceView(_chat, _workspace.State.Projects,
            OpenWorkspaceFolder, () => CloseNewWorkspace());
        _newWorkspace.LayoutChanged += SyncNewWorkspaceSize;
        NewWorkspaceHost.Content = _newWorkspace;
        NewWorkspaceOverlayHost.IsVisible = true;
        SyncNewWorkspaceSize();
        SyncWorkspaceBrowserOverlay();
        Dispatcher.UIThread.Post(() => _newWorkspace?.FocusInitialControl(), DispatcherPriority.Loaded);
    }

    private void OpenCloneRepository()
    {
        if (NewWorkspaceOverlayHost.IsVisible) return;
        _workspacePickerFocus = _globalSearchFocusHandoff ?? FocusManager?.GetFocusedElement() as Control;
        CloseGlobalSearch(restoreFocus: false);
        CloseSettings(restoreFocus: false);
        _cloneRepository = new CloneRepositoryView(
            _lastCloneParent ?? _workspace.ProjectDirectory,
            _chat.ValidateNewWorkspacePath,
            BrowseCloneParentAsync,
            StartCloneRepository,
            () => CloseNewWorkspace());
        _cloneRepository.LayoutChanged += SyncNewWorkspaceSize;
        NewWorkspaceHost.Content = _cloneRepository;
        NewWorkspaceOverlayHost.IsVisible = true;
        SyncNewWorkspaceSize();
        SyncWorkspaceBrowserOverlay();
        Dispatcher.UIThread.Post(() => _cloneRepository?.FocusInitialControl(), DispatcherPriority.Loaded);
    }

    private async Task<string?> BrowseCloneParentAsync()
    {
        var result = await Pickers.PickFolderAsync(this, HubStrings.Get("WorkspaceCloneParent"));
        if (!IsVisible || !NewWorkspaceOverlayHost.IsVisible || result.Outcome == PickOutcome.Cancelled) return null;
        if (result.Outcome == PickOutcome.NotLocal)
        {
            ShowFeedback(UserFeedback.Warning(HubStrings.Get("ChatFolderNotLocal"), "clone-workspace"));
            return null;
        }
        return result.Path is { Length: > 0 } ? result.Path : null;
    }

    private void StartCloneRepository(CloneRepositoryRequest request)
    {
        if (Path.GetDirectoryName(request.TargetDirectory) is { Length: > 0 } parent)
            _lastCloneParent = parent;

        if (_chat.ValidateNewWorkspacePath(request.TargetDirectory) is { } verdict)
        {
            ShowFeedback(UserFeedback.Warning(WorkspaceRejectionMessage(verdict, request.TargetDirectory), "clone-workspace"));
            return;
        }

        var chat = _chat;
        var identity = "git:clone:" + (WorkspacePaths.CanonicalRoot(request.TargetDirectory) ?? request.TargetDirectory);
        Action? finishStatus = null;
        TaskQueue.Instance.Enqueue(
            identity,
            "WorkspaceCloneTitle",
            request.FolderName,
            async (item, token) =>
            {
                token.ThrowIfCancellationRequested();
                finishStatus ??= _workspace.BeginGitStatus(item);
                item.ApplyProgress(new("GitCloning", null, null, null, false, null));
                var gitHubToken = chat.ReadGitHubCloneToken();
                var result = await GitRepository.CloneAsync(
                    request.Url,
                    request.TargetDirectory,
                    new ProcessRunner(_workspace.Log.Write),
                    line =>
                    {
                        var (percent, finalizing) = GitRepository.ParseCloneProgress(line);
                        if (percent is { } value)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (item.IsActive)
                                    item.ApplyProgress(new("GitCloning", value, null, null, false, null));
                            });
                        }
                        else if (finalizing)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (item.IsActive)
                                {
                                    item.ApplyProgress(new("GitCloning", null, null, null, false, null));
                                    item.MarkFinalizing();
                                }
                            });
                        }
                    },
                    gitHubToken,
                    token);
                if (!result.Success)
                    throw new InvalidOperationException(CloneErrorMessage(result));
            },
            item =>
            {
                finishStatus?.Invoke();
                finishStatus = null;
                if (item.State == TaskQueue.Phase.Done)
                {
                    if (!IsVisible || !ReferenceEquals(chat, _chat)) return;
                    if (OpenWorkspaceFolder(request.TargetDirectory) is { } openVerdict)
                    {
                        ShowFeedback(UserFeedback.Warning(WorkspaceRejectionMessage(openVerdict, request.TargetDirectory), "open-workspace"));
                        return;
                    }
                    ShowFeedback(UserFeedback.Success(string.Format(CultureInfo.CurrentCulture,
                        HubStrings.Get("GitCloneSucceededFormat"), request.FolderName), "git-clone-succeeded"));
                }
                else if (item.State == TaskQueue.Phase.Failed && item.Error is { Length: > 0 } error)
                {
                    ShowFeedback(UserFeedback.Error(error, "git-clone-failed"));
                }
            },
            kind: TaskQueue.TaskKind.Transfer,
            retryable: true,
            getFailureLog: () => _workspace.Log,
            onQueued: item => finishStatus = _workspace.BeginGitStatus(item));
    }

    private static string CloneErrorMessage(GitCommitResult result)
    {
        var key = result.FailureKey switch
        {
            "git-missing" => "GitCloneGitMissing",
            "clone-invalid-url" => "WorkspaceCloneInvalidUrl",
            "clone-invalid-target" => "WorkspaceCloneInvalidParent",
            "clone-target-exists" => "WorkspaceCloneTargetExists",
            "push-auth" => "GitPushAuthFailed",
            "push-ssh-auth" => "GitPushSshFailed",
            "push-network" => "GitPushNetworkFailed",
            "git-auth-bridge" => "GitAuthBridgeFailed",
            "clone-timeout" => "GitCloneTimedOut",
            _ => "GitCloneFailed",
        };
        if (result.FailureKey == "clone-target-exists")
            return string.Format(CultureInfo.CurrentCulture, HubStrings.Get(key), result.Detail ?? "");
        var summary = HubStrings.Get(key);
        return string.IsNullOrWhiteSpace(result.Detail) ? summary : summary + "\n" + result.Detail;
    }

    private void CloseNewWorkspace(bool restoreFocus = true)
    {
        if (!NewWorkspaceOverlayHost.IsVisible) return;
        NewWorkspaceOverlayHost.IsVisible = false;
        NewWorkspaceHost.Content = null;
        _newWorkspace = null;
        _cloneRepository = null;
        SyncWorkspaceBrowserOverlay();
        var target = _workspacePickerFocus;
        _workspacePickerFocus = null;
        if (restoreFocus && target is { IsEffectivelyVisible: true })
        {
            target.Focus();
        }
    }

    private void OnNewWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (!NewWorkspaceOverlayHost.IsVisible || GlobalSearchOverlayHost.IsVisible) return;
        if (e.Key == Key.Escape) { CloseNewWorkspace(); e.Handled = true; }
        else if (e.Key == Key.Enter && FocusManager?.GetFocusedElement() is not Button)
        {
            if (_newWorkspace is not null) _newWorkspace.SubmitSelection();
            else _cloneRepository?.Submit();
            e.Handled = true;
        }
    }
}
