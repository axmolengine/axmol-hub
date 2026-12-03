using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>A lazy, native-engine browser. No page messages are wired to Hub tools or credentials.</summary>
internal sealed partial class WorkspaceBrowserView : Grid, IDisposable
{
    private static readonly double[] ZoomSteps = [0.5, 0.67, 0.75, 0.8, 0.9, 1.0, 1.1, 1.25, 1.5, 1.75, 2.0];
    private readonly TextBox _address = new() { Name = "WorkspaceBrowserAddress", MinWidth = 40,
        Height = 26, MinHeight = 26, Margin = default, FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Grid _bar = new() { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(6), ColumnSpacing = 4 };
    private readonly Button _back;
    private readonly Button _forward;
    private readonly Button _reload;
    private readonly Button _zoomButton;
    private readonly MenuFlyout _zoomMenu = new();
    private readonly Control _reloadIcon = BrowserIcon("Hub.Icon.Refresh");
    private readonly Control _stopIcon = BrowserIcon("Hub.Icon.Close");
    private readonly Control _zoomIcon = BrowserIcon("Hub.Icon.Search");
    private readonly TextBlock _zoomLabel = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _surface = new() { ClipToBounds = true };
    private readonly SelectableTextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 480 };
    private readonly Action<string> _log;
    private readonly WorkspaceBrowserHost? _host;
    private readonly string _logId = Guid.NewGuid().ToString("N")[..8];
    private readonly record struct NavigationOutcome(bool Success, Uri? Request, string? Error = null);
    private NativeWebView? _web;
    private IPlatformHandle? _platformHandle;
    private MacWebViewPointerLock? _pointerLock;
    private MacWebViewNavigationBridge? _navigationBridge;
    private double _zoom = 1.0;
    private bool _loading;
    private bool _disposed;
    private bool _active;
    private bool _initializing;
    private TaskCompletionSource _initialized = new();
    private TaskCompletionSource<NavigationOutcome>? _navigationWaiter;
    internal event Action? Released;
    internal Task Ready => _initializing ? _initialized.Task : Task.CompletedTask;
    internal MenuFlyout ZoomMenu => _zoomMenu;
    internal double ZoomFactor => _zoom;
    private Uri? _requested;
    private volatile Uri? _committedUri;
    private string? _lastErrorKey;
    private string? _lastErrorDetail;
    private readonly HashSet<string> _localDirectories = new(StringComparer.Ordinal);
    private string? _pageTitle;
    private int _navigationVersion;
    private int _metadataVersion;
    private IImage? _favicon;
    private string? _faviconSourceUrl;
    private string? _faviconCandidates;
    private CancellationTokenSource? _faviconCancellation;
    internal string TabId { get; } = "browser:" + Guid.NewGuid().ToString("N");
    internal event Action<WorkspaceBrowserView>? StateChanged;
    internal bool Loading => !_disposed && (_loading || _initializing);
    internal Uri? CurrentUri => _committedUri;
    internal Uri? RequestedUri => _requested;
    internal string? LastErrorDetail => _lastErrorDetail;
    internal string? PageTitle => _pageTitle;
    internal string? TabTitle => _pageTitle ?? (_requested?.IsFile == true
        ? Path.GetFileName(_requested.LocalPath) : _requested?.Host);
    internal IImage? Favicon => _favicon;

    internal WorkspaceBrowserView(Action<string> log, WorkspaceBrowserHost? host = null)
    {
        _log = log;
        _host = host;
        // Stay hidden until WorkspaceView activates this tab so background-workspace opens cannot bleed over the active pane.
        IsVisible = false;
        RowDefinitions = new RowDefinitions("Auto,*");
        ClipToBounds = true;
        _suggestionsScroll = new ScrollViewer
        {
            Content = _suggestionsList,
            MaxHeight = 320,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _suggestionsBorder = new Border
        {
            Name = "WorkspaceBrowserSuggestionsBorder",
            Child = _suggestionsScroll,
            Classes = { "browser-suggestions-popover" },
            ClipToBounds = false,
        };
        _suggestionsPopup = new Popup { Name = "WorkspaceBrowserSuggestionsPopup" };
        _back = Action("WorkspaceBrowserBack", BrowserIcon("Hub.Icon.Back"), () => _web?.GoBack());
        _forward = Action("WorkspaceBrowserForward", BrowserIcon("Hub.Icon.Forward"), () => _web?.GoForward());
        _reload = Action("WorkspaceBrowserReload", _reloadIcon, ReloadOrStop);
        _zoomButton = BuildZoomButton();
        var external = Action("WorkspaceBrowserExternal", BrowserIcon("Hub.Icon.OpenFile"), OpenExternal);
        _address.Bind(TextBox.PlaceholderTextProperty, new DynamicResourceExtension("WorkspaceBrowserAddressHint"));
        InitializeAddressSuggestions();
        foreach (var (control, column) in new (Control, int)[] { (_back, 0), (_forward, 1), (_reload, 2), (_addressHost, 3), (_zoomButton, 4), (external, 5) })
        { Grid.SetColumn(control, column); _bar.Children.Add(control); }
        Children.Add(_bar);
        Grid.SetRow(_surface, 1);
        Children.Add(_surface);
        _surface.Children.Add(_message);
        ShowMessage("WorkspaceBrowserEmpty");
        // Detect missing Linux libraries before asking for a URL, without creating a native view.
        if (OperatingSystem.IsLinux()) RuntimeAvailable(WebViewAdapterType.WebKitGtk);
        AddHandler(KeyDownEvent, OnBrowserKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SyncNavigation();
    }

    private Button BuildZoomButton()
    {
        var shortcutModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        MenuItem ZoomItem(string textKey, Key key, Action action)
        {
            var item = new MenuItem { InputGesture = new KeyGesture(key, shortcutModifier), Classes = { "has-gesture" } };
            item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(textKey));
            item.Click += (_, _) => action();
            return item;
        }
        _zoomMenu.Items.Add(ZoomItem("WorkspaceBrowserZoomIn", Key.OemPlus, () => StepZoom(+1)));
        _zoomMenu.Items.Add(ZoomItem("WorkspaceBrowserZoomOut", Key.OemMinus, () => StepZoom(-1)));
        _zoomMenu.Items.Add(ZoomItem("WorkspaceBrowserZoomReset", Key.D0, () => SetZoom(1.0)));

        var button = new Button
        {
            Name = "WorkspaceBrowserZoom",
            Content = _zoomIcon,
            Height = 24,
            MinWidth = 24,
            Padding = new Thickness(4, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "viewer-action" },
            Flyout = _zoomMenu,
        };
        button.Bind(ToolTip.TipProperty, new DynamicResourceExtension("WorkspaceBrowserZoom"));
        button.PointerWheelChanged += (_, e) =>
        {
            if (Math.Abs(e.Delta.Y) < 0.001) return;
            StepZoom(e.Delta.Y > 0 ? +1 : -1);
            e.Handled = true;
        };
        return button;
    }

    private void OnBrowserKeyDown(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if ((e.KeyModifiers & modifier) == 0) return;
        switch (e.Key)
        {
            case Key.OemPlus:
            case Key.Add:
                StepZoom(+1);
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                StepZoom(-1);
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                SetZoom(1.0);
                e.Handled = true;
                break;
        }
    }

    internal void StepZoom(int delta)
    {
        var index = Array.FindLastIndex(ZoomSteps, step => step <= _zoom + 0.001);
        if (index < 0) index = 0;
        SetZoom(ZoomSteps[Math.Clamp(index + delta, 0, ZoomSteps.Length - 1)]);
    }

    internal void SetZoom(double zoom)
    {
        var clamped = Math.Clamp(zoom, ZoomSteps[0], ZoomSteps[^1]);
        if (Math.Abs(clamped - 1.0) < 0.01) clamped = 1.0;
        _zoom = clamped;
        SyncZoomChrome();
        WebViewNative.SetZoom(_platformHandle, _zoom);
    }

    private void SyncZoomChrome()
    {
        var zoomed = Math.Abs(_zoom - 1.0) > 0.005;
        if (zoomed)
        {
            _zoomLabel.Text = $"{Math.Round(_zoom * 100):0}%";
            _zoomButton.Content = _zoomLabel;
            _zoomButton.Padding = new Thickness(6, 0);
        }
        else
        {
            _zoomButton.Content = _zoomIcon;
            _zoomButton.Padding = new Thickness(4, 0);
        }
    }

    private static Control BrowserIcon(string key)
    {
        var icon = HubActionIcon.Create(key);
        icon.Width = icon.Height = 11;
        return icon;
    }

    private static Button Action(string name, object content, System.Action click)
    {
        var button = new Button { Name = name, Content = content, Width = 24, Height = 24, Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "viewer-action" } };
        button.Bind(ToolTip.TipProperty, new DynamicResourceExtension(name));
        button.Click += (_, _) => click();
        return button;
    }

    internal void SetActive(bool active, bool obscured)
    {
        _active = active && !obscured && !_disposed;
        IsVisible = active && !_disposed;
        if (!_active) CloseSuggestions();
        if (_web is not null) _web.IsVisible = _active && !_message.IsVisible;
    }

    internal IDisposable? BeginReparenting() => _web?.BeginReparenting(false);
    internal NativeWebView? WebViewForCheck => _web;
    internal TextBox AddressForCheck => _address;
    internal bool LoadingForCheck => _loading || _initializing;
    internal bool IsNativeVisible => _web?.IsEffectivelyVisible == true;
    internal bool DisposedForCheck => _disposed;
    internal bool CanNavigateForCheck(Uri uri) => CanNavigate(uri);
    internal void NavigateForCheck(Uri uri) { SetAddressText(uri.AbsoluteUri); NavigateAddress(); }

    private void NavigateAddress()
    {
        SuppressSuggestionsUntilIdle();
        ClearAddressFocus();
        CloseSuggestions();
        var text = _address.Text?.Trim() ?? "";
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var isLoopback = text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("127.0.0.1", StringComparison.Ordinal)
                || text.StartsWith("[::1]", StringComparison.Ordinal);
            text = (isLoopback ? "http://" : "https://") + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !(IsWebAddress(uri) || IsLocalFileAddress(uri)))
        { ShowMessage("WorkspaceBrowserInvalidAddress"); return; }
        if (uri.IsFile)
        {
            var folder = Path.GetDirectoryName(uri.LocalPath)!;
            if (!WorkspacePaths.ResolveRead(folder, uri.LocalPath, new WorkspaceGuards(null, [])).IsAllowed)
            { ShowMessage("WorkspaceBrowserFileMissing"); return; }
            // Only the address bar can open a new local directory. Page links and popups cannot.
            _localDirectories.Add(folder);
        }
        if (!BeginNavigation(uri, out var version)) return;
        Log("navigation requested");
        _ = NavigatePageAsync(uri, version);
    }

    private bool BeginNavigation(Uri uri, out int version, TaskCompletionSource<NavigationOutcome>? waiter = null)
    {
        _requested = uri;
        SetAddressText(uri.AbsoluteUri);
        _loading = true;
        _lastErrorKey = null;
        _lastErrorDetail = null;
        version = ++_navigationVersion;
        ResetMetadata();
        _navigationWaiter = waiter;
        if (!EnsureWebView())
        {
            _loading = false;
            CompleteNavigationWaiter(false, null, _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? MissingRuntimeKey()));
            SyncNavigation();
            return false;
        }
        _message.IsVisible = false;
        _web!.IsVisible = _active;
        SyncNavigation();
        return true;
    }

    private async Task NavigatePageAsync(Uri uri, int version)
    {
        try
        {
            // WKWebView's file API needs the adapter handle, which does not exist until initialization finishes.
            await Ready;
            if (_disposed || version != _navigationVersion || _web is not { } web) return;
            if (OperatingSystem.IsMacOS() && uri.IsFile) MacWebViewFiles.Navigate(web.TryGetPlatformHandle(), uri);
            else web.Navigate(uri);
            Log("navigation request returned");
        }
        catch (Exception ex)
        {
            if (_disposed || version != _navigationVersion) return;
            Log("navigation request failed: " + ex.Message);
            _loading = false;
            _lastErrorDetail = ex.Message;
            ShowMessage("WorkspaceBrowserLoadFailed", ex.Message);
            CompleteNavigationWaiter(false, uri, ex.Message);
            SyncNavigation();
        }
    }

    private static bool IsWebAddress(Uri? uri) => uri is { Scheme: "http" or "https", Host.Length: > 0 };
    private static bool IsLocalFileAddress(Uri? uri) => uri is { IsFile: true, IsUnc: false, IsLoopback: true }
        && Path.IsPathFullyQualified(uri.LocalPath)
        && Path.GetExtension(uri.LocalPath).ToLowerInvariant() is ".html" or ".htm" or ".xhtml";

    private bool CanNavigate(Uri? uri) => IsWebAddress(uri) || (IsLocalFileAddress(uri)
        && _localDirectories.Any(root => WorkspacePaths.ResolveRead(root, uri!.LocalPath, new WorkspaceGuards(null, [])).IsAllowed));

    private bool RuntimeAvailable(WebViewAdapterType type)
    {
        try
        {
            Log($"runtime detection started: adapter={type}");
            var info = WebViewAdapterInfo.GetAdapterInfo(type);
            Log($"runtime detection returned: installed={info.IsInstalled}, supported={info.IsSupported}");
            if (info.IsInstalled && info.IsSupported) return true;
        }
        catch (Exception error)
        {
            Log("runtime detection failed: " + error);
        }
        ShowMessage(MissingRuntimeKey());
        return false;
    }

    private bool EnsureWebView()
    {
        if (_disposed) return false;
        if (_web is not null) return true;
        var type = OperatingSystem.IsWindows() ? WebViewAdapterType.WebView2
            : OperatingSystem.IsMacOS() ? WebViewAdapterType.WkWebView : WebViewAdapterType.WebKitGtk;
        if (!RuntimeAvailable(type)) return false;
        try
        {
            // Set the native page canvas, not the surrounding Hub surface or the document's CSS.
            var web = _web = new NativeWebView { Name = "WorkspaceBrowserWebView", AdapterPreference = [type],
                Background = Brushes.White, IsVisible = _active };
            web.EnvironmentRequested += (_, args) =>
            {
                Log($"environment requested: {args.GetType().Name}");
                args.EnableDevTools = false;
                // Never borrow a user's browser profile. All browsing state is transient to this tab.
                if (args is WindowsWebView2EnvironmentRequestedEventArgs windows)
                {
                    windows.UserDataFolder = Path.Combine(Path.GetTempPath(), "AxmolHub-WebView", Environment.ProcessId.ToString());
                    windows.ProfileName = "tab-" + Guid.NewGuid().ToString("N");
                    windows.IsInPrivateModeEnabled = true;
                    windows.AllowSingleSignOnUsingOSPrimaryAccount = false;
                }
                else if (args is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
                else if (args is GtkWebViewEnvironmentRequestedEventArgs gtk)
                {
                    gtk.EphemeralDataManager = true;
                    gtk.ForceX11GdkBackend = true;
                }
            };
            web.NavigationStarted += (_, args) =>
            {
                if (_disposed) { args.Cancel = true; return; }
                if (args.Request?.AbsoluteUri == "about:blank") return;
                if (!CanNavigate(args.Request)) { args.Cancel = true; return; }
                _requested = args.Request;
                SetAddressText(args.Request!.AbsoluteUri);
                _loading = true;
                _lastErrorKey = null;
                _lastErrorDetail = null;
                ResetMetadata(keepWaiter: true);
                // GTK's policy callback waits for this handler. Reading native history here waits for
                // GTK in turn, so refresh the toolbar only after the synchronous decision returns.
                Dispatcher.UIThread.Post(() => { if (!_disposed) SyncNavigation(); });
            };
            web.NavigationCompleted += (_, args) =>
            {
                if (_disposed) return;
                // Ignore initial about:blank completion while navigating to a real http(s) or file target.
                if (args.Request?.AbsoluteUri == "about:blank"
                    && _requested is not null
                    && !string.Equals(_requested.AbsoluteUri, "about:blank", StringComparison.OrdinalIgnoreCase))
                    return;
                Log("navigation completed: success=" + args.IsSuccess);
                _loading = false;
                var landed = CanNavigate(args.Request) ? args.Request : _requested;
                if (args.IsSuccess)
                {
                    if (landed is not null) _committedUri = landed;
                    if (CanNavigate(args.Request))
                    {
                        _requested = args.Request;
                        SetAddressText(args.Request!.AbsoluteUri);
                    }
                    _lastErrorKey = null;
                    _lastErrorDetail = null;
                    _message.IsVisible = false;
                    web.IsVisible = _active;
                    if (_committedUri is { } visited && CanNavigate(visited))
                        _host?.HistoryStore().RecordVisit(visited, _pageTitle, _faviconSourceUrl);
                }
                else
                {
                    _lastErrorDetail ??= HubStrings.Get("WorkspaceBrowserLoadFailed");
                    ShowMessage("WorkspaceBrowserLoadFailed", _lastErrorDetail);
                }
                SyncNavigation();
                CompleteNavigationWaiter(args.IsSuccess, landed, args.IsSuccess ? null : _lastErrorDetail);
                if (args.IsSuccess) _ = OnNavigationSucceededAsync();
            };
            web.NewWindowRequested += (_, args) =>
            {
                // A popup stays in this tab; it cannot silently start another app or invoke a custom protocol.
                args.Handled = true;
                if (CanNavigate(args.Request)) Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && CanNavigate(args.Request))
                    {
                        var popupVersion = ++_navigationVersion;
                        _ = NavigatePageAsync(args.Request!, popupVersion);
                    }
                });
            };
            _initialized = new TaskCompletionSource();
            _initializing = true;
            SyncNavigation();
            WebViewInitialization.Watch(web, error =>
            {
                Log("asynchronous initialization failed: " + error);
                _initializing = false;
                _loading = false;
                _lastErrorDetail = error.Message;
                _initialized.TrySetResult();
                _surface.Children.Remove(web);
                _web = null;
                ShowMessage(MissingRuntimeKey());
                CompleteNavigationWaiter(false, null, error.Message);
                SyncNavigation();
                if (_disposed) Release();
            });
            web.AdapterCreated += (_, args) =>
            {
                Log("adapter created");
                _platformHandle = args.TryGetPlatformHandle();
                WebViewNative.EnableBackground(_platformHandle);
                if (Math.Abs(_zoom - 1.0) > 0.005) WebViewNative.SetZoom(_platformHandle, _zoom);
                _pointerLock = MacWebViewPointerLock.Install(_platformHandle,
                    () => _active && !_disposed && !_message.IsVisible, Log);
                _navigationBridge = MacWebViewNavigationBridge.Install(
                    _platformHandle, ConsoleHookScript, OnNativeNavigationFailed, Log);
                WebViewInitialization.Finished(web);
                _initializing = false;
                _initialized.TrySetResult();
                SyncNavigation();
                if (_disposed) Dispatcher.UIThread.Post(Release);
            };
            web.AdapterDestroyed += (_, _) =>
            {
                _platformHandle = null;
                _navigationBridge?.Dispose();
                _navigationBridge = null;
                _pointerLock?.Dispose();
                _pointerLock = null;
            };
            Log("native host attachment started");
            _surface.Children.Insert(0, web);
            Log("native host attachment returned");
            return true;
        }
        catch (Exception error)
        {
            Log("initialization failed: " + error);
            if (_web is not null) { WebViewInitialization.Finished(_web); _surface.Children.Remove(_web); }
            _initializing = false;
            _loading = false;
            _initialized.TrySetResult();
            _web = null;
            ShowMessage(MissingRuntimeKey());
            return false;
        }
    }

    private void OnNativeNavigationFailed(MacWebViewNavigationError error)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnNativeNavigationFailed(error));
            return;
        }
        if (_disposed) return;
        if (error.IsCancelled)
        {
            Log($"native navigation cancelled: domain={error.Domain}, code={error.Code}");
            return;
        }
        var detail = string.IsNullOrWhiteSpace(error.Description)
            ? $"{error.Domain} ({error.Code})"
            : $"{error.Description} ({error.Domain} {error.Code})";
        Log($"native navigation failed: provisional={error.IsProvisional}, domain={error.Domain}, code={error.Code}");
        _loading = false;
        _lastErrorDetail = detail;
        ShowMessage("WorkspaceBrowserLoadFailed", detail);
        SyncNavigation();
        CompleteNavigationWaiter(false, _requested, detail);
    }

    // Log stages, never addresses: URLs can carry credentials or private query strings.
    private void Log(string message) => _log($"Workspace browser {_logId}: {message}");

    private static string MissingRuntimeKey() => OperatingSystem.IsWindows() ? "WorkspaceBrowserMissingWindows"
        : OperatingSystem.IsMacOS() ? "WorkspaceBrowserMissingMac" : "WorkspaceBrowserMissingLinux";

    private void ReloadOrStop()
    {
        if (_loading)
        {
            _web?.Stop();
            _loading = false;
            _navigationVersion++;
            CompleteNavigationWaiter(false, _requested, "Navigation stopped.");
            CancelFavicon();
            SyncNavigation();
        }
        else if (_web is not null && _committedUri is not null)
        {
            _message.IsVisible = false;
            _web.IsVisible = _active;
            _loading = true;
            _lastErrorKey = null;
            _lastErrorDetail = null;
            ResetMetadata();
            SyncNavigation();
            if (!_web.Refresh()) { _loading = false; SyncNavigation(); }
        }
        else NavigateAddress();
    }

    private sealed record PageMetadata(string? Title, string[]? Icons);
    internal async Task RefreshMetadataAsync()
    {
        if (_disposed || Loading || _message.IsVisible || _web is not { } web) return;
        var version = _metadataVersion;
        PageMetadata? metadata;
        try
        {
            var result = await InvokeScriptStringAsync(web, """
                JSON.stringify({ Title: document.title,
                    Icons: Array.from(document.querySelectorAll('link[rel~="icon" i]')).slice(0, 4).map(link => link.href) })
                """);
            metadata = result is not null ? JsonSerializer.Deserialize<PageMetadata>(result) : null;
        }
        catch (Exception)
        {
            // Page metadata is optional. Keep the fallbacks without logging page content or addresses.
            return;
        }
        if (_disposed || version != _metadataVersion || !ReferenceEquals(web, _web)) return;
        var title = TextEol.ToLf(metadata?.Title ?? "").Trim();
        _pageTitle = title.Length > 0 ? title : null;
        StateChanged?.Invoke(this);
        if (_committedUri is not { } address) return;
        _host?.HistoryStore().UpdateMetadata(address, _pageTitle, _faviconSourceUrl);
        var candidates = (metadata?.Icons ?? []).Where(icon => !string.IsNullOrWhiteSpace(icon) && icon.Length <= 4096).Take(4);
        // Favicon decoding never reads local disk. The page engine can load its own relative icon;
        // Hub's tab accepts only self-contained data icons or ordinary network icons.
        var icons = (address.IsFile ? candidates : candidates.Append(new Uri(address, "/favicon.ico").AbsoluteUri))
            .Distinct().ToArray();
        var key = string.Join("\n", icons);
        if (_faviconCandidates == key) return;
        _faviconCandidates = key;
        CancelFavicon();
        var cancellation = _faviconCancellation = new CancellationTokenSource();
        var loaded = await BrowserFavicon.LoadWithSourceAsync(icons, address, cancellation.Token);
        if (_disposed || version != _metadataVersion || !ReferenceEquals(cancellation, _faviconCancellation))
            return;
        _faviconSourceUrl = loaded?.SourceUrl;
        SetFavicon(loaded?.Image);
        if (loaded is not null) _host?.HistoryStore().UpdateMetadata(address, _pageTitle, loaded.SourceUrl);
    }

    private void ResetMetadata(bool keepWaiter = false)
    {
        _metadataVersion++;
        if (!keepWaiter) CompleteNavigationWaiter(false, null, "Navigation superseded by a newer request.");
        _pageTitle = null;
        _faviconSourceUrl = null;
        _faviconCandidates = null;
        CancelFavicon();
        SetFavicon(null);
    }

    private void CancelFavicon()
    {
        _faviconCancellation?.Cancel();
        _faviconCancellation?.Dispose();
        _faviconCancellation = null;
    }

    private void SetFavicon(IImage? image)
    {
        _favicon = image;
        StateChanged?.Invoke(this);
    }

    private void OpenExternal()
    {
        if (CanNavigate(_requested) && !UrlLauncher.TryOpen(_requested!.AbsoluteUri)) ShowMessage("WorkspaceBrowserExternalFailed");
    }

    private void ShowMessage(string key, string? detail = null)
    {
        _lastErrorKey = key;
        if (string.IsNullOrWhiteSpace(detail) || string.Equals(detail, HubStrings.Get(key), StringComparison.Ordinal))
        {
            _message.Bind(TextBlock.TextProperty, new DynamicResourceExtension(key));
        }
        else
        {
            _message.ClearValue(TextBlock.TextProperty);
            _message.Text = $"{HubStrings.Get(key)}\n{detail}";
        }
        _message.IsVisible = true;
        if (_web is not null) _web.IsVisible = false;
    }

    private void SyncNavigation()
    {
        _back.IsEnabled = _web?.CanGoBack == true;
        _forward.IsEnabled = _web?.CanGoForward == true;
        _reload.Content = _loading ? _stopIcon : _reloadIcon;
        _reload.Bind(ToolTip.TipProperty, new DynamicResourceExtension(_loading ? "WorkspaceBrowserStop" : "WorkspaceBrowserReload"));
        StateChanged?.Invoke(this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseSuggestions();
        _navigationVersion++;
        CompleteNavigationWaiter(false, null);
        StateChanged = null;
        CancelFavicon();
        SetFavicon(null);
        _active = false;
        IsVisible = false;
        if (_web is not null) _web.IsVisible = false;
        // An initializing WebView2 controller must keep its HWND until its callback completes.
        if (!_initializing) Release();
    }

    private void Release()
    {
        _platformHandle = null;
        _navigationBridge?.Dispose();
        _navigationBridge = null;
        _pointerLock?.Dispose();
        _pointerLock = null;
        _web?.Stop();
        if (_web is not null) WebViewInitialization.Finished(_web);
        _surface.Children.Clear();
        _web = null;
        Released?.Invoke();
    }
}
