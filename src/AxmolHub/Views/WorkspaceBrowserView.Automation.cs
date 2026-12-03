using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed partial class WorkspaceBrowserView
{
    internal const string ConsoleHookScript = """
        (() => {
          if (window.__axmolHubConsoleHooked) return 'ok';
          window.__axmolHubConsoleHooked = true;
          const buf = window.__axmolHubConsoleLog = [];
          const maxEntries = 200;
          const push = (level, parts) => {
            try {
              const text = parts.map(v => {
                if (v instanceof Error) return v.stack || v.message || String(v);
                if (typeof v === 'string') return v;
                try { return JSON.stringify(v); } catch (_) { return String(v); }
              }).join(' ');
              const clipped = text.length > 500 ? text.slice(0, 500) + '...' : text;
              buf.push({ level, text: clipped });
              if (buf.length > maxEntries) buf.splice(0, buf.length - maxEntries);
            } catch (_) {}
          };
          for (const level of ['log', 'info', 'warn', 'error']) {
            const orig = console[level];
            if (typeof orig === 'function') {
              console[level] = function(...args) {
                push(level.toUpperCase(), args);
                return orig.apply(this, args);
              };
            }
          }
          window.addEventListener('error', e => {
            const loc = e.filename ? ` (${e.filename}:${e.lineno || 0})` : '';
            push('ERROR', [e.message || 'Script error', loc]);
          });
          window.addEventListener('unhandledrejection', e => {
            push('ERROR', ['Unhandled promise rejection:', e.reason]);
          });
          return 'ok';
        })()
        """;

    private void CompleteNavigationWaiter(bool success, Uri? request, string? error = null)
    {
        var waiter = _navigationWaiter;
        _navigationWaiter = null;
        waiter?.TrySetResult(new NavigationOutcome(success, request, error));
    }

    private async Task OnNavigationSucceededAsync()
    {
        await InstallConsoleHookAsync();
        await RefreshMetadataAsync();
    }

    private async Task InstallConsoleHookAsync()
    {
        if (_disposed || _message.IsVisible || _web is not { } web) return;
        try
        {
            await InvokeScriptStringAsync(web, ConsoleHookScript);
        }
        catch (Exception)
        {
            // Console hook is best-effort; never disrupt normal browsing if a page blocks execution.
        }
    }

    internal static async Task<string?> InvokeScriptStringAsync(NativeWebView web, string script)
    {
        var result = await web.InvokeScript(script);
        // WebView2 JSON-encodes script return values; WebKit returns strings directly.
        if (OperatingSystem.IsWindows() && result is not null)
            return JsonSerializer.Deserialize<string>(result);
        return result;
    }

    internal async Task<BrowserOpenResult> NavigateAndWaitAsync(Uri uri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_disposed)
            return new BrowserOpenResult(false, TabId, null, null, "The browser tab was closed.", RequestedUrl: uri.AbsoluteUri);
        if (!(IsWebAddress(uri) || IsLocalFileAddress(uri)))
            return new BrowserOpenResult(false, TabId, null, null, "Unsupported URL for the embedded browser.", RequestedUrl: uri.AbsoluteUri);
        if (uri.IsFile)
        {
            var folder = Path.GetDirectoryName(uri.LocalPath);
            if (string.IsNullOrEmpty(folder) || !File.Exists(uri.LocalPath))
                return new BrowserOpenResult(false, TabId, null, null, "The local HTML file does not exist.", RequestedUrl: uri.AbsoluteUri);
            _localDirectories.Add(folder);
        }

        _requested = uri;
        SetAddressText(uri.AbsoluteUri);
        _loading = true;
        _lastErrorKey = null;
        _lastErrorDetail = null;
        var version = ++_navigationVersion;
        ResetMetadata();
        var waiter = new TaskCompletionSource<NavigationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigationWaiter = waiter;

        if (!EnsureWebView())
        {
            _loading = false;
            var initError = _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? MissingRuntimeKey());
            CompleteNavigationWaiter(false, null, initError);
            SyncNavigation();
            return new BrowserOpenResult(false, TabId, _committedUri?.AbsoluteUri, null, initError,
                RequestedUrl: uri.AbsoluteUri);
        }

        _message.IsVisible = false;
        _web!.IsVisible = _active;
        SyncNavigation();
        Log("assistant navigation requested");
        _ = NavigatePageAsync(uri, version);

        var (completed, outcome) = await WaitForNavigationAsync(waiter, timeout, cancellationToken);
        if (!completed)
        {
            var (actualUrl, readyState, actualTitle) = await ProbeActualStateAsync(_web, cancellationToken);
            return new BrowserOpenResult(
                Ok: false,
                TabId: TabId,
                Url: actualUrl ?? _committedUri?.AbsoluteUri,
                Title: actualTitle ?? _pageTitle,
                Error: _lastErrorDetail ?? $"No navigation completion after {(int)timeout.TotalSeconds}s.",
                TimedOut: true,
                RequestedUrl: uri.AbsoluteUri,
                ReadyState: readyState,
                Loading: Loading);
        }
        if (!outcome.Success)
        {
            var message = _disposed
                ? "The browser tab was closed during navigation."
                : outcome.Error ?? _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed");
            return new BrowserOpenResult(
                Ok: false,
                TabId: TabId,
                Url: _committedUri?.AbsoluteUri,
                Title: _pageTitle,
                Error: message,
                TimedOut: false,
                RequestedUrl: uri.AbsoluteUri,
                Loading: false);
        }

        await InstallConsoleHookAsync();
        await RefreshMetadataAsync();
        var consoleOutput = await ReadConsoleOnlyAsync();
        return new BrowserOpenResult(
            Ok: true,
            TabId: TabId,
            Url: _committedUri?.AbsoluteUri ?? outcome.Request?.AbsoluteUri ?? uri.AbsoluteUri,
            Title: _pageTitle,
            Error: null,
            TimedOut: false,
            ConsoleOutput: consoleOutput,
            RequestedUrl: uri.AbsoluteUri,
            ReadyState: "complete",
            Loading: false);
    }

    private async Task<(string? Url, string? ReadyState, string? Title)> ProbeActualStateAsync(
        NativeWebView? web, CancellationToken cancellationToken)
    {
        if (_disposed || web is null || _initializing) return (null, null, null);
        try
        {
            var invoke = InvokeScriptStringAsync(web,
                "JSON.stringify({ url: location.href || '', readyState: document.readyState || '', title: document.title || '' })");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(500, cancel.Token);
            var finished = await Task.WhenAny(invoke, delay);
            if (!ReferenceEquals(finished, invoke)) return (null, null, null);
            cancel.Cancel();
            var raw = await invoke;
            if (string.IsNullOrWhiteSpace(raw)) return (null, null, null);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var url = StringProp(root, "url");
            var ready = StringProp(root, "readyState");
            var title = StringProp(root, "title");
            return (string.IsNullOrWhiteSpace(url) ? null : url,
                string.IsNullOrWhiteSpace(ready) ? null : ready,
                string.IsNullOrWhiteSpace(title) ? null : title);
        }
        catch (Exception)
        {
            return (null, null, null);
        }
    }

    internal async Task<BrowserReadResult> ReadPageAsync(BrowserReadRequest request, CancellationToken cancellationToken)
    {
        if (_disposed)
            return new BrowserReadResult(false, TabId, null, null, false, null, null, false, null, null, "The browser tab was closed.");
        if (_web is null)
            return new BrowserReadResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, false, null, null, false, null, null,
                "This browser tab has no loaded page yet. Call browser_open first.");

        await WaitReadyAsync(WorkspaceBrowserPolicy.DefaultActionTimeout, cancellationToken);
        if (_disposed || _web is not { } web)
            return new BrowserReadResult(false, TabId, null, null, false, null, null, false, null, null, "The browser tab was closed.");
        if (_message.IsVisible)
            return new BrowserReadResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, false, null, null, false, null, null,
                _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed"));

        try
        {
            await InstallConsoleHookAsync();
            var raw = await InvokeScriptStringAsync(web, BuildReadPageScript(request));
            if (string.IsNullOrWhiteSpace(raw))
                return new BrowserReadResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, Loading, null, null, false, null, null,
                    "The page returned no readable snapshot.");

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (StringProp(root, "error") is { Length: > 0 } readError)
                return new BrowserReadResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, Loading, null, null, false, null, null, readError);
            var url = StringProp(root, "url") ?? _committedUri?.AbsoluteUri;
            var title = StringProp(root, "title");
            if (!string.IsNullOrWhiteSpace(title) && !string.Equals(_pageTitle, title, StringComparison.Ordinal))
            {
                _pageTitle = title;
                StateChanged?.Invoke(this);
            }
            var viewport = StringProp(root, "viewport");
            var text = StringProp(root, "text");
            var truncated = BoolProp(root, "textTruncated");
            var elements = StringProp(root, "elements");
            var consoleOutput = StringProp(root, "console");
            return new BrowserReadResult(true, TabId, url, title ?? _pageTitle, Loading, viewport, text, truncated,
                elements, consoleOutput, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BrowserReadResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, Loading, null, null, false, null, null,
                $"Could not inspect page DOM: {ex.Message}");
        }
    }

    internal async Task<BrowserScreenshotResult> CaptureScreenshotAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        BrowserScreenshotResult Failed(string error) => new(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null, error);
        const string hidden = "The embedded browser is no longer visible. Reveal the tab before taking a screenshot.";

        if (_disposed) return Failed("The browser tab was closed.");
        if (_web is not { } web) return Failed("This browser tab has no loaded page yet. Call browser_open first.");

        var clock = Stopwatch.StartNew();
        var hidPointer = false;
        var pointerChecked = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) return Failed("The browser tab was closed.");
                if (_message.IsVisible) return Failed(HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed"));
                if (!_active || !ReferenceEquals(_web, web)) return Failed(hidden);

                var remaining = timeout - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return Failed(Loading ? "Timed out waiting for the browser page to finish loading before taking a screenshot."
                        : $"Timed out waiting for the browser viewport. {WebViewSnapshot.ViewportNotReady}");

                if (!Loading && IsNativeVisible && web.Bounds is { Width: > 1, Height: > 1 }
                    && web.TryGetPlatformHandle() is { Handle: not 0 } handle)
                {
                    if (!pointerChecked)
                    {
                        pointerChecked = true;
                        hidPointer = await SetVirtualPointerHiddenAsync(web, hidden: true);
                        if (hidPointer) await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(35, remaining.TotalMilliseconds)), cancellationToken);
                        // Recheck visibility and the remaining budget after the page script completes.
                        continue;
                    }

                    var navigation = _navigationVersion;
                    var (frame, error) = await WebViewSnapshot.CaptureAsync(handle, TryGetWindowBounds(web), remaining, cancellationToken, Log);
                    if (!Loading && navigation == _navigationVersion)
                    {
                        if (_disposed) return Failed("The browser tab was closed.");
                        if (_message.IsVisible) return Failed(HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed"));
                        if (!_active || !IsNativeVisible || !ReferenceEquals(_web, web)) return Failed(hidden);
                        if (frame is not null)
                            return new BrowserScreenshotResult(true, TabId, _committedUri?.AbsoluteUri, _pageTitle, frame, null);
                        if (error != WebViewSnapshot.ViewportNotReady)
                            return Failed(error ?? "Could not capture the embedded browser screenshot.");
                    }
                }

                // Let navigation and native layout progress before checking screenshot readiness again.
                remaining = timeout - clock.Elapsed;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(25, remaining.TotalMilliseconds)), cancellationToken);
            }
        }
        finally
        {
            if (hidPointer && !_disposed && ReferenceEquals(_web, web)) await SetVirtualPointerHiddenAsync(web, hidden: false);
        }
    }

    private static WebViewWindowBounds? TryGetWindowBounds(NativeWebView web)
    {
        if (TopLevel.GetTopLevel(web) is not Window window) return null;
        if (web.Bounds.Width <= 0 || web.Bounds.Height <= 0) return null;
        if (window.ClientSize.Width <= 0 || window.ClientSize.Height <= 0) return null;
        if (web.TranslatePoint(new Point(0, 0), window) is not { } origin) return null;
        return new WebViewWindowBounds(origin.X, origin.Y, web.Bounds.Width, web.Bounds.Height,
            window.ClientSize.Width, window.ClientSize.Height);
    }

    internal async Task<BrowserActResult> ExecuteActionAsync(BrowserActRequest request, CancellationToken cancellationToken)
    {
        if (_disposed)
            return new BrowserActResult(false, TabId, null, null, null, "The browser tab was closed.");
        if (_web is null)
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                "This browser tab has no loaded page yet. Call browser_open first.");

        await WaitReadyAsync(request.Timeout, cancellationToken);
        if (_disposed || _web is not { } web)
            return new BrowserActResult(false, TabId, null, null, null, "The browser tab was closed.");
        if (_message.IsVisible && request.Action != "reload")
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed"));

        switch (request.Action)
        {
            case "back":
                if (!web.CanGoBack)
                    return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                        "Cannot go back: there is no previous history entry.");
                return await NavigateHistoryAsync(() => web.GoBack(), "Navigated back.", request.Timeout, cancellationToken);

            case "forward":
                if (!web.CanGoForward)
                    return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                        "Cannot go forward: there is no forward history entry.");
                return await NavigateHistoryAsync(() => web.GoForward(), "Navigated forward.", request.Timeout, cancellationToken);

            case "reload":
                if (_committedUri is null && _requested is { } retryTarget)
                {
                    var retried = await NavigateAndWaitAsync(retryTarget, request.Timeout, cancellationToken);
                    return new BrowserActResult(retried.Ok && !retried.TimedOut, TabId, retried.Url, retried.Title,
                        retried.Ok && !retried.TimedOut ? "Reloaded page." : null,
                        retried.Ok && !retried.TimedOut ? null : retried.Error);
                }
                return await NavigateHistoryAsync(() =>
                {
                    _message.IsVisible = false;
                    web.IsVisible = _active;
                    _loading = true;
                    _lastErrorKey = null;
                    _lastErrorDetail = null;
                    ResetMetadata(keepWaiter: true);
                    SyncNavigation();
                    return web.Refresh();
                }, "Reloaded page.", request.Timeout, cancellationToken);

            case "wait":
                return await ExecuteWaitAsync(web, request, cancellationToken);

            case "drag":
                return await ExecuteDragAsync(web, request, cancellationToken);

            case "click":
            case "double_click":
            case "right_click":
            case "wheel":
            case "type":
            case "select":
            case "press_key":
            case "hover":
            case "scroll":
            case "eval":
                return await ExecuteScriptActionAsync(web, request, cancellationToken);

            default:
                return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                    $"Unsupported browser action '{request.Action}'.");
        }
    }

    private async Task<BrowserActResult> NavigateHistoryAsync(Func<bool> trigger, string output, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource<NavigationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigationWaiter = waiter;
        if (!trigger())
        {
            CompleteNavigationWaiter(false, null, "The embedded browser refused the navigation command.");
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                "The embedded browser refused the navigation command.");
        }
        var (completed, outcome) = await WaitForNavigationAsync(waiter, timeout, cancellationToken);
        if (!completed)
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                $"Navigation timed out after {(int)timeout.TotalSeconds}s.");
        if (!outcome.Success)
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                outcome.Error ?? _lastErrorDetail ?? HubStrings.Get(_lastErrorKey ?? "WorkspaceBrowserLoadFailed"));
        await InstallConsoleHookAsync();
        await RefreshMetadataAsync();
        return new BrowserActResult(true, TabId, _committedUri?.AbsoluteUri, _pageTitle, output, null);
    }

    private async Task<BrowserActResult> ExecuteWaitAsync(NativeWebView web, BrowserActRequest request, CancellationToken cancellationToken)
    {
        if (request.ElementRef is null && string.IsNullOrWhiteSpace(request.Selector))
        {
            await Task.Delay(request.WaitMs, cancellationToken);
            return new BrowserActResult(true, TabId, _committedUri?.AbsoluteUri, _pageTitle, $"Waited {request.WaitMs} ms.", null);
        }

        var checkScript = BuildCheckTargetScript(request.ElementRef, request.Selector);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(web, _web))
                return new BrowserActResult(false, TabId, null, null, null, "The browser tab was closed while waiting.");
            var raw = await InvokeScriptStringAsync(web, checkScript);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                using var doc = JsonDocument.Parse(raw);
                if (BoolProp(doc.RootElement, "found"))
                {
                    return new BrowserActResult(true, TabId, _committedUri?.AbsoluteUri, _pageTitle,
                        StringProp(doc.RootElement, "summary") ?? "Target element appeared.", null);
                }
            }
            if (watch.ElapsedMilliseconds >= request.WaitMs)
                return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                    $"Timed out after {request.WaitMs} ms waiting for element.");
            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task<BrowserActResult> ExecuteDragAsync(NativeWebView web, BrowserActRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await InstallConsoleHookAsync();
            var moved = await GlideVirtualPointerAsync(web, request, cancellationToken);
            if (moved is not null) return moved;

            var resolveRaw = await InvokeScriptStringAsync(web,
                BuildResolveDragPointsScript(request.ElementRef, request.Selector, request.X, request.Y, request.ToX!.Value, request.ToY!.Value));
            if (string.IsNullOrWhiteSpace(resolveRaw))
                return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null, "Could not resolve drag coordinates.");

            using var doc = JsonDocument.Parse(resolveRaw);
            var root = doc.RootElement;
            if (!BoolProp(root, "ok"))
                return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                    StringProp(root, "error") ?? "Could not resolve drag coordinates.");

            var sx = root.GetProperty("sx").GetDouble();
            var sy = root.GetProperty("sy").GetDouble();
            var ex = root.GetProperty("ex").GetDouble();
            var ey = root.GetProperty("ey").GetDouble();
            var steps = Math.Clamp(request.Steps ?? 8, 1, 30);

            await InvokeScriptStringAsync(web, BuildDragEventScript("down", sx, sy, request.ElementRef, request.Selector));
            for (var i = 1; i <= steps; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals(web, _web))
                    return new BrowserActResult(false, TabId, null, null, null, "The browser tab was closed during drag.");
                var t = (double)i / steps;
                var ix = sx + (ex - sx) * t;
                var iy = sy + (ey - sy) * t;
                await InvokeScriptStringAsync(web, BuildDragEventScript("move", ix, iy, request.ElementRef, request.Selector));
                await Task.Delay(16, cancellationToken);
            }
            var endRaw = await InvokeScriptStringAsync(web, BuildDragEventScript("up", ex, ey, request.ElementRef, request.Selector));
            string? url = _committedUri?.AbsoluteUri;
            string? title = _pageTitle;
            if (!string.IsNullOrWhiteSpace(endRaw))
            {
                using var endDoc = JsonDocument.Parse(endRaw);
                url = StringProp(endDoc.RootElement, "url") ?? url;
                title = StringProp(endDoc.RootElement, "title") ?? title;
            }
            return new BrowserActResult(true, TabId, url, title,
                $"Dragged from ({Math.Round(sx)}, {Math.Round(sy)}) to ({Math.Round(ex)}, {Math.Round(ey)}) in {steps} step(s).", null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                $"Browser 'drag' failed: {ex.Message}");
        }
    }

    private async Task<BrowserActResult> ExecuteScriptActionAsync(NativeWebView web, BrowserActRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await InstallConsoleHookAsync();
            if (request.Action is "click" or "double_click" or "right_click" or "hover" or "type" or "select")
            {
                var moved = await GlideVirtualPointerAsync(web, request, cancellationToken);
                if (moved is not null) return moved;
            }
            var script = request.Action switch
            {
                "click" => BuildClickScript(request.ElementRef, request.Selector, request.X, request.Y, button: 0, doubleClick: false),
                "double_click" => BuildClickScript(request.ElementRef, request.Selector, request.X, request.Y, button: 0, doubleClick: true),
                "right_click" => BuildClickScript(request.ElementRef, request.Selector, request.X, request.Y, button: 2, doubleClick: false),
                "wheel" => BuildWheelScript(request.ElementRef, request.Selector, request.X, request.Y, request.DeltaX, request.DeltaY),
                "type" => BuildTypeScript(request.ElementRef, request.Selector, request.Text ?? "", request.Submit),
                "select" => BuildSelectScript(request.ElementRef, request.Selector, request.Text ?? ""),
                "press_key" => BuildPressKeyScript(request.ElementRef, request.Selector, request.Key ?? "", request.Modifiers),
                "hover" => BuildHoverScript(request.ElementRef, request.Selector, request.X, request.Y),
                "scroll" => BuildScrollScript(request.ElementRef, request.Selector, request.DeltaX, request.DeltaY),
                "eval" => BuildEvalScript(request.Script ?? ""),
                _ => throw new InvalidOperationException($"Unsupported action {request.Action}"),
            };
            var raw = await InvokeScriptStringAsync(web, script);
            if (string.IsNullOrWhiteSpace(raw))
                return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                    $"Browser '{request.Action}' script returned no response (check syntax or page state).");

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var ok = BoolProp(root, "ok");
            var url = StringProp(root, "url") ?? _committedUri?.AbsoluteUri;
            var title = StringProp(root, "title") ?? _pageTitle;
            var output = StringProp(root, "output");
            var error = StringProp(root, "error");
            return new BrowserActResult(ok, TabId, url, title, output, error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                $"Browser '{request.Action}' failed: {ex.Message}");
        }
    }

    private async Task<BrowserActResult?> GlideVirtualPointerAsync(NativeWebView web, BrowserActRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await InvokeScriptStringAsync(web, VirtualPointerScript);
            var raw = await InvokeScriptStringAsync(web, BuildPreparePointerScript(request.ElementRef, request.Selector, request.X, request.Y));
            if (!string.IsNullOrWhiteSpace(raw))
            {
                using var doc = JsonDocument.Parse(raw);
                if (!BoolProp(doc.RootElement, "ok"))
                {
                    return new BrowserActResult(false, TabId, _committedUri?.AbsoluteUri, _pageTitle, null,
                        StringProp(doc.RootElement, "error") ?? "Target element not found.");
                }
            }
            // Let the user watch the pointer glide smoothly onto the target when the tab is visible on screen.
            if (_active) await Task.Delay(230, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Visual pointer animation is best-effort; never block the underlying action if overlay setup fails.
        }
        return null;
    }

    private async Task<bool> SetVirtualPointerHiddenAsync(NativeWebView web, bool hidden)
    {
        if (_disposed || _message.IsVisible) return false;
        try
        {
            var flag = hidden ? "true" : "false";
            var raw = await InvokeScriptStringAsync(web,
                $"window.__axmolHubPointer ? window.__axmolHubPointer.setHidden({flag}) : 'none'");
            return string.Equals(raw, "hidden", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<string?> ReadConsoleOnlyAsync()
    {
        if (_disposed || _message.IsVisible || _web is not { } web) return null;
        try
        {
            var raw = await InvokeScriptStringAsync(web, """
                JSON.stringify((window.__axmolHubConsoleLog || []).map(e => `[${e.level}] ${e.text}`).join('\n'))
                """);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var text = JsonSerializer.Deserialize<string>(raw);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task WaitReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!_initializing) return;
        using var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(timeout, delayCancel.Token);
        var finished = await Task.WhenAny(Ready, delay);
        if (ReferenceEquals(finished, Ready))
        {
            delayCancel.Cancel();
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<(bool Completed, NavigationOutcome Outcome)> WaitForNavigationAsync(
        TaskCompletionSource<NavigationOutcome> waiter,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(timeout, delayCancel.Token);
        var finished = await Task.WhenAny(waiter.Task, delay);
        if (ReferenceEquals(finished, waiter.Task))
        {
            delayCancel.Cancel();
            return (true, await waiter.Task);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (false, default);
    }

    private static string BuildReadPageScript(BrowserReadRequest request)
    {
        var includeText = request.IncludeText ? "true" : "false";
        var includeElements = request.IncludeElements ? "true" : "false";
        var includeConsole = request.IncludeConsole ? "true" : "false";
        var clearConsole = request.ClearConsole ? "true" : "false";
        var maxChars = request.MaxCharacters;
        var encodedScope = request.Selector is { Length: > 0 } sel ? JsonSerializer.Serialize(sel) : "null";
        return $$"""
            (() => {
              let scopeEl = document.body;
              let scopeInfo = '';
              const scopeSelector = {{encodedScope}};
              if (scopeSelector) {
                try {
                  scopeEl = document.querySelector(scopeSelector);
                } catch (e) {
                  return JSON.stringify({ error: `Invalid CSS selector: ${e && e.message ? e.message : String(e)}` });
                }
                if (!scopeEl) return JSON.stringify({ error: `Selector '${scopeSelector}' did not match any element on the page.` });
                const sr = scopeEl.getBoundingClientRect();
                scopeInfo = ` · scope=${scopeSelector} (${Math.round(sr.left)},${Math.round(sr.top)} ${Math.round(sr.width)}x${Math.round(sr.height)})`;
              }
              const out = {
                url: location.href,
                title: document.title || '',
                viewport: `${window.innerWidth}x${window.innerHeight} (scrollY=${Math.round(window.scrollY)}/${document.documentElement ? document.documentElement.scrollHeight : 0})${scopeInfo}`,
                text: '',
                textTruncated: false,
                elements: '',
                console: ''
              };
              if ({{includeText}}) {
                const raw = ((scopeEl && scopeEl.innerText) || '').replace(/\r\n/g, '\n').replace(/\n{3,}/g, '\n\n').trim();
                out.textTruncated = raw.length > {{maxChars}};
                out.text = out.textTruncated ? raw.slice(0, {{maxChars}}) : raw;
              }
              if ({{includeElements}}) {
                document.querySelectorAll('[data-axmol-ref]').forEach(el => el.removeAttribute('data-axmol-ref'));
                const selector = 'a[href],button,input,textarea,select,[role="button"],[role="link"],[role="textbox"],[contenteditable="true"],canvas';
                const rootNode = scopeEl || document;
                const nodes = [];
                if (scopeSelector && scopeEl && typeof scopeEl.matches === 'function' && scopeEl.matches(selector)) nodes.push(scopeEl);
                if (rootNode && typeof rootNode.querySelectorAll === 'function') nodes.push(...rootNode.querySelectorAll(selector));
                const lines = [];
                let ref = 0;
                for (const el of nodes) {
                  if (ref >= 80) break;
                  if (el.closest && el.closest('[data-axmol-hub-overlay]')) continue;
                  const style = window.getComputedStyle(el);
                  if (style.display === 'none' || style.visibility === 'hidden') continue;
                  const rect = el.getBoundingClientRect();
                  if (rect.width <= 0 && rect.height <= 0) continue;
                  ref++;
                  el.setAttribute('data-axmol-ref', String(ref));
                  const tag = el.tagName.toLowerCase();
                  const attrs = [];
                  if (el.id) attrs.push(`id="${el.id}"`);
                  const type = el.getAttribute('type');
                  if (type) attrs.push(`type="${type}"`);
                  const role = el.getAttribute('role');
                  if (role) attrs.push(`role="${role}"`);
                  const expanded = el.getAttribute('aria-expanded');
                  if (expanded) attrs.push(`aria-expanded="${expanded}"`);
                  if (el.disabled) attrs.push('disabled');
                  if (tag === 'a' && el.getAttribute('href')) attrs.push(`href="${el.getAttribute('href').slice(0, 120)}"`);
                  if (tag === 'canvas') attrs.push(`size=${el.width}x${el.height}`);
                  const label = (el.getAttribute('aria-label') || el.getAttribute('placeholder') || (tag === 'select' ? '' : el.innerText) || el.getAttribute('title') || '').replace(/\s+/g, ' ').trim().slice(0, 80);
                  let val = '';
                  if (tag === 'input' || tag === 'textarea' || tag === 'select') {
                    if ((type || '').toLowerCase() === 'password') val = ' value="***"';
                    else if ((type || '').toLowerCase() === 'checkbox' || (type || '').toLowerCase() === 'radio') val = el.checked ? ' checked' : '';
                    else if (tag === 'select') {
                      const opt = el.options && el.selectedIndex >= 0 ? el.options[el.selectedIndex] : null;
                      const optText = opt ? opt.text.trim().slice(0, 60) : '';
                      val = ` value="${String(el.value).slice(0, 60)}"${optText && optText !== el.value ? ` (${optText})` : ''}`;
                    }
                    else if (el.value) val = ` value="${String(el.value).slice(0, 80)}"`;
                  }
                  const attrText = attrs.length ? ' ' + attrs.join(' ') : '';
                  const labelText = label ? ` "${label}"` : '';
                  lines.push(`[${ref}] <${tag}${attrText}>${labelText}${val}`);
                }
                out.elements = lines.join('\n');
              }
              if ({{includeConsole}}) {
                const buf = window.__axmolHubConsoleLog || [];
                out.console = buf.map(e => `[${e.level}] ${e.text}`).join('\n');
                if ({{clearConsole}} && Array.isArray(window.__axmolHubConsoleLog)) window.__axmolHubConsoleLog.length = 0;
              }
              return JSON.stringify(out);
            })()
            """;
    }

    private static string TargetLookupJs(int? elementRef, string? selector)
    {
        if (elementRef is { } r)
            return $"document.querySelector('[data-axmol-ref=\"{r}\"]')";
        return $"document.querySelector({JsonSerializer.Serialize(selector ?? "")})";
    }

    private static string BuildCheckTargetScript(int? elementRef, string? selector)
    {
        var lookup = TargetLookupJs(elementRef, selector);
        return $$"""
            (() => {
              try {
                const el = {{lookup}};
                if (!el) return JSON.stringify({ found: false });
                const text = (el.innerText || el.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim().slice(0, 80);
                return JSON.stringify({ found: true, summary: `Found <${el.tagName.toLowerCase()}>${text ? ' "' + text + '"' : ''}` });
              } catch (e) {
                return JSON.stringify({ found: false });
              }
            })()
            """;
    }

    private const string VirtualPointerScript = """
        (() => {
          if (window.__axmolHubPointer) return 'ok';
          let host = null, cursor = null, svg = null;
          let tapTimer = 0;
          let visible = false;
          let pos = null;

          const ensure = () => {
            if (host && host.isConnected) return true;
            const root = document.documentElement;
            if (!root) return false;
            if (!document.querySelector('style[data-axmol-hub-overlay="1"]')) {
              const style = document.createElement('style');
              style.setAttribute('data-axmol-hub-overlay', '1');
              style.textContent = '@keyframes axmolHubRipple{0%{transform:translate(-50%,-50%) scale(.35);opacity:.9}100%{transform:translate(-50%,-50%) scale(1.9);opacity:0}}';
              root.appendChild(style);
            }
            host = document.createElement('div');
            host.setAttribute('data-axmol-hub-overlay', '1');
            host.setAttribute('aria-hidden', 'true');
            host.style.cssText = 'position:fixed!important;inset:0!important;pointer-events:none!important;user-select:none!important;z-index:2147483647!important;overflow:hidden!important;margin:0!important;padding:0!important;border:0!important;';

            cursor = document.createElement('div');
            cursor.style.cssText = 'position:fixed;left:0;top:0;width:24px;height:24px;opacity:0;pointer-events:none;will-change:transform,opacity;transition:transform 220ms cubic-bezier(0.22,1,0.36,1),opacity 260ms ease;';
            const ns = 'http://www.w3.org/2000/svg';
            svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 24 24');
            svg.setAttribute('width', '22');
            svg.setAttribute('height', '22');
            svg.style.cssText = 'display:block;overflow:visible;transform-origin:4.5px 3.8px;transition:transform 110ms ease;filter:drop-shadow(0 0 5px rgba(59,130,246,0.55)) drop-shadow(0 1.5px 3px rgba(0,0,0,0.48));';
            const d = 'M 4.5 3.8 L 10.1 19.3 L 12.6 13.0 L 19.2 10.6 Z';
            const halo = document.createElementNS(ns, 'path');
            halo.setAttribute('d', d);
            halo.setAttribute('fill', '#FFFFFF');
            halo.setAttribute('stroke', '#FFFFFF');
            halo.setAttribute('stroke-width', '4.2');
            halo.setAttribute('stroke-linejoin', 'round');
            halo.setAttribute('stroke-linecap', 'round');
            const body = document.createElementNS(ns, 'path');
            body.setAttribute('d', d);
            body.setAttribute('fill', '#000000');
            body.setAttribute('stroke', '#000000');
            body.setAttribute('stroke-width', '0.6');
            body.setAttribute('stroke-linejoin', 'round');
            svg.appendChild(halo);
            svg.appendChild(body);
            cursor.appendChild(svg);
            host.appendChild(cursor);
            root.appendChild(host);
            return true;
          };

          const clamp = (x, y) => ({
            x: Math.max(2, Math.min(Math.max(2, window.innerWidth - 4), Number.isFinite(x) ? x : 0)),
            y: Math.max(2, Math.min(Math.max(2, window.innerHeight - 4), Number.isFinite(y) ? y : 0))
          });

          const move = (x, y) => {
            if (!ensure()) return;
            const p = clamp(x, y);
            const tipOffsetX = 4.5, tipOffsetY = 3.8;
            if (!pos) {
              const start = clamp(p.x + 28, p.y + 24);
              cursor.style.transition = 'none';
              cursor.style.transform = `translate3d(${start.x - tipOffsetX}px,${start.y - tipOffsetY}px,0)`;
              cursor.style.opacity = '0';
              void cursor.offsetWidth;
              cursor.style.transition = 'transform 220ms cubic-bezier(0.22,1,0.36,1),opacity 260ms ease';
            }
            pos = p;
            visible = true;
            cursor.style.opacity = '1';
            cursor.style.transform = `translate3d(${p.x - tipOffsetX}px,${p.y - tipOffsetY}px,0)`;
          };

          const click = (x, y) => {
            if (!ensure()) return;
            const p = clamp(x, y);
            move(p.x, p.y);
            clearTimeout(tapTimer);
            if (svg) {
              svg.style.transform = 'scale(0.84)';
              tapTimer = setTimeout(() => { if (svg) svg.style.transform = 'scale(1)'; }, 120);
            }
            const ring = document.createElement('div');
            ring.style.cssText = `position:fixed;left:${p.x}px;top:${p.y}px;width:24px;height:24px;border-radius:50%;pointer-events:none;box-sizing:border-box;border:1.5px solid rgba(255,255,255,0.88);background:rgba(59,130,246,0.16);box-shadow:0 0 6px rgba(59,130,246,0.5);animation:axmolHubRipple 420ms cubic-bezier(0.22,1,0.36,1) forwards;`;
            host.appendChild(ring);
            setTimeout(() => ring.remove(), 460);
          };

          const setHidden = (hidden) => {
            if (!host || !host.isConnected) return 'none';
            if (hidden) {
              if (!visible) return 'none';
              host.style.visibility = 'hidden';
              return 'hidden';
            }
            host.style.visibility = '';
            return 'shown';
          };

          const hideOnUserInput = (e) => {
            if (!e || !e.isTrusted || !visible) return;
            visible = false;
            if (cursor) cursor.style.opacity = '0';
          };
          for (const evt of ['pointerdown', 'mousedown', 'wheel', 'keydown', 'touchstart']) {
            window.addEventListener(evt, hideOnUserInput, { capture: true, passive: true });
          }

          window.__axmolHubPointer = { move, click, setHidden };
          return 'ok';
        })()
        """;

    private static string ResolvePointJs(int? elementRef, string? selector, double? x, double? y)
    {
        var hasTarget = elementRef is not null || !string.IsNullOrWhiteSpace(selector);
        var hasCoords = x.HasValue && y.HasValue;
        var xJs = hasCoords ? x!.Value.ToString("0.###", CultureInfo.InvariantCulture) : "null";
        var yJs = hasCoords ? y!.Value.ToString("0.###", CultureInfo.InvariantCulture) : "null";
        var lookup = hasTarget ? TargetLookupJs(elementRef, selector) : "null";
        return $$"""
            let el = {{lookup}};
            const reqX = {{xJs}}, reqY = {{yJs}};
            if ({{(hasTarget ? "true" : "false")}}) {
              if (!el) return JSON.stringify({ ok: false, error: 'Target element not found. Call browser_read to refresh element refs.' });
              el.scrollIntoView({ block: 'center', inline: 'nearest' });
            }
            const rect = el ? el.getBoundingClientRect() : null;
            let cx, cy;
            if (rect && reqX !== null && reqY !== null) {
              cx = rect.left + reqX;
              cy = rect.top + reqY;
            } else if (rect) {
              cx = rect.left + rect.width / 2;
              cy = rect.top + rect.height / 2;
            } else {
              cx = reqX;
              cy = reqY;
              el = document.elementFromPoint(cx, cy);
            }
            """;
    }

    private static string BuildPreparePointerScript(int? elementRef, string? selector, double? x, double? y)
    {
        var resolve = ResolvePointJs(elementRef, selector, x, y);
        return $$"""
            (() => {
              try {
                {{resolve}}
                if (window.__axmolHubPointer) window.__axmolHubPointer.move(cx, cy);
                return JSON.stringify({ ok: true, cx, cy });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildClickScript(int? elementRef, string? selector, double? x, double? y, int button, bool doubleClick)
    {
        var hasCoords = x.HasValue && y.HasValue;
        var resolve = ResolvePointJs(elementRef, selector, x, y);
        var buttonsMask = button == 2 ? 2 : 1;
        var isRight = button == 2 ? "true" : "false";
        var isDouble = doubleClick ? "true" : "false";
        return $$"""
            (() => {
              try {
                {{resolve}}
                if (window.__axmolHubPointer) window.__axmolHubPointer.click(cx, cy);
                const target = el || document.body || document.documentElement;
                if (!target) return JSON.stringify({ ok: false, error: 'No clickable element found at the target coordinates.' });
                const tag = target.tagName ? target.tagName.toLowerCase() : 'document';
                // Only focus editable controls or canvas; calling focus() on a button/link triggers keyboard :focus-visible rings.
                if ((tag === 'input' || tag === 'textarea' || tag === 'select' || tag === 'canvas' || target.isContentEditable)
                    && typeof target.focus === 'function') target.focus();
                const firePress = (detail) => {
                  const opts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: {{button}}, buttons: {{buttonsMask}}, detail };
                  if (typeof PointerEvent === 'function') {
                    target.dispatchEvent(new PointerEvent('pointerover', opts));
                    target.dispatchEvent(new PointerEvent('pointerenter', { ...opts, bubbles: false }));
                    target.dispatchEvent(new PointerEvent('pointermove', opts));
                    target.dispatchEvent(new PointerEvent('pointerdown', opts));
                  }
                  target.dispatchEvent(new MouseEvent('mouseover', opts));
                  target.dispatchEvent(new MouseEvent('mousedown', opts));
                  const upOpts = { ...opts, buttons: 0 };
                  if (typeof PointerEvent === 'function') target.dispatchEvent(new PointerEvent('pointerup', upOpts));
                  target.dispatchEvent(new MouseEvent('mouseup', upOpts));
                  if ({{isRight}}) {
                    target.dispatchEvent(new MouseEvent('contextmenu', upOpts));
                  } else if (tag === 'canvas' || {{(hasCoords ? "true" : "false")}} || {{isDouble}}) {
                    target.dispatchEvent(new MouseEvent('click', upOpts));
                  } else if (typeof target.click === 'function') {
                    target.click();
                  } else {
                    target.dispatchEvent(new MouseEvent('click', upOpts));
                  }
                };
                firePress(1);
                if ({{isDouble}}) {
                  firePress(2);
                  target.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: {{button}}, buttons: 0, detail: 2 }));
                }
                const label = (target.innerText || (target.getAttribute && target.getAttribute('aria-label')) || '').replace(/\s+/g, ' ').trim().slice(0, 80);
                const coordText = ` at (${Math.round(cx)}, ${Math.round(cy)})`;
                const verb = {{isRight}} ? 'Right-clicked' : ({{isDouble}} ? 'Double-clicked' : 'Clicked');
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `${verb} <${tag}>${label ? ' "' + label + '"' : ''}${coordText}` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildResolveDragPointsScript(int? elementRef, string? selector, double? x, double? y, double toX, double toY)
    {
        var resolve = ResolvePointJs(elementRef, selector, x, y);
        var txJs = toX.ToString("0.###", CultureInfo.InvariantCulture);
        var tyJs = toY.ToString("0.###", CultureInfo.InvariantCulture);
        return $$"""
            (() => {
              try {
                {{resolve}}
                const ex = rect ? rect.left + {{txJs}} : {{txJs}};
                const ey = rect ? rect.top + {{tyJs}} : {{tyJs}};
                return JSON.stringify({ ok: true, sx: cx, sy: cy, ex, ey });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildDragEventScript(string phase, double x, double y, int? elementRef, string? selector)
    {
        var hasTarget = elementRef is not null || !string.IsNullOrWhiteSpace(selector);
        var lookup = hasTarget ? TargetLookupJs(elementRef, selector) : "null";
        var xJs = x.ToString("0.###", CultureInfo.InvariantCulture);
        var yJs = y.ToString("0.###", CultureInfo.InvariantCulture);
        var phaseJs = JsonSerializer.Serialize(phase);
        return $$"""
            (() => {
              try {
                const cx = {{xJs}}, cy = {{yJs}};
                const target = {{lookup}} || document.elementFromPoint(cx, cy) || document.body || document.documentElement;
                if (!target) return JSON.stringify({ ok: false, error: 'No drag target found.' });
                const phase = {{phaseJs}};
                if (window.__axmolHubPointer) window.__axmolHubPointer.move(cx, cy);
                const buttons = phase === 'up' ? 0 : 1;
                const opts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: 0, buttons, pointerId: 1, pointerType: 'mouse', isPrimary: true };
                if (phase === 'down') {
                  if (typeof target.focus === 'function' && target.tagName && target.tagName.toLowerCase() === 'canvas') target.focus();
                  if (typeof PointerEvent === 'function') {
                    target.dispatchEvent(new PointerEvent('pointerover', opts));
                    target.dispatchEvent(new PointerEvent('pointermove', opts));
                    target.dispatchEvent(new PointerEvent('pointerdown', opts));
                  }
                  target.dispatchEvent(new MouseEvent('mouseover', opts));
                  target.dispatchEvent(new MouseEvent('mousemove', opts));
                  target.dispatchEvent(new MouseEvent('mousedown', opts));
                } else if (phase === 'move') {
                  if (typeof PointerEvent === 'function') target.dispatchEvent(new PointerEvent('pointermove', opts));
                  target.dispatchEvent(new MouseEvent('mousemove', opts));
                } else {
                  if (typeof PointerEvent === 'function') target.dispatchEvent(new PointerEvent('pointerup', opts));
                  target.dispatchEvent(new MouseEvent('mouseup', opts));
                }
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '' });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildWheelScript(int? elementRef, string? selector, double? x, double? y, int deltaX, int deltaY)
    {
        var hasTarget = elementRef is not null || !string.IsNullOrWhiteSpace(selector);
        var hasCoords = x.HasValue && y.HasValue;
        var pointBlock = hasTarget || hasCoords
            ? ResolvePointJs(elementRef, selector, x, y)
            : "let cx = window.innerWidth / 2, cy = window.innerHeight / 2; let el = document.elementFromPoint(cx, cy);";
        return $$"""
            (() => {
              try {
                {{pointBlock}}
                const target = el || document.body || document.documentElement;
                if (!target) return JSON.stringify({ ok: false, error: 'No target element found for wheel event.' });
                const ev = new WheelEvent('wheel', { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, deltaX: {{deltaX}}, deltaY: {{deltaY}}, deltaMode: 0 });
                target.dispatchEvent(ev);
                const tag = target.tagName ? target.tagName.toLowerCase() : 'document';
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Dispatched wheel ({{deltaX}}, {{deltaY}}) on <${tag}> at (${Math.round(cx)}, ${Math.round(cy)})` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildTypeScript(int? elementRef, string? selector, string text, bool submit)
    {
        var lookup = TargetLookupJs(elementRef, selector);
        var encodedText = JsonSerializer.Serialize(text);
        var doSubmit = submit ? "true" : "false";
        return $$"""
            (() => {
              try {
                const el = {{lookup}};
                if (!el) return JSON.stringify({ ok: false, error: 'Target element not found. Call browser_read to refresh element refs.' });
                el.scrollIntoView({ block: 'center', inline: 'nearest' });
                if (typeof el.focus === 'function') el.focus();
                const value = {{encodedText}};
                const tag = el.tagName.toLowerCase();
                if (tag === 'input' || tag === 'textarea') {
                  const proto = tag === 'textarea' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                  const desc = Object.getOwnPropertyDescriptor(proto, 'value');
                  if (desc && desc.set) desc.set.call(el, value);
                  else el.value = value;
                  el.dispatchEvent(new Event('input', { bubbles: true }));
                  el.dispatchEvent(new Event('change', { bubbles: true }));
                } else if (el.isContentEditable) {
                  el.textContent = value;
                  el.dispatchEvent(new Event('input', { bubbles: true }));
                } else {
                  return JSON.stringify({ ok: false, error: `Element <${tag}> is not an editable input, textarea, or contenteditable element.` });
                }
                if ({{doSubmit}}) {
                  if (el.form && typeof el.form.requestSubmit === 'function') el.form.requestSubmit();
                  else if (el.form && typeof el.form.submit === 'function') el.form.submit();
                  else {
                    el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
                    el.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', bubbles: true }));
                  }
                }
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Typed ${value.length} character(s) into <${tag}>${{{doSubmit}} ? ' and submitted' : ''}.` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildScrollScript(int? elementRef, string? selector, int deltaX, int deltaY)
    {
        var hasTarget = elementRef is not null || !string.IsNullOrWhiteSpace(selector);
        var targetBlock = hasTarget
            ? $$"""
                const el = {{TargetLookupJs(elementRef, selector)}};
                if (!el) return JSON.stringify({ ok: false, error: 'Scroll target element not found.' });
                el.scrollIntoView({ block: 'center', inline: 'nearest' });
                """
            : $"window.scrollBy({deltaX}, {deltaY});";
        return $$"""
            (() => {
              try {
                {{targetBlock}}
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Scrolled to (${Math.round(window.scrollX)}, ${Math.round(window.scrollY)})` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildSelectScript(int? elementRef, string? selector, string option)
    {
        var lookup = TargetLookupJs(elementRef, selector);
        var encodedOption = JsonSerializer.Serialize(option);
        return $$"""
            (() => {
              try {
                const el = {{lookup}};
                if (!el) return JSON.stringify({ ok: false, error: 'Target element not found. Call browser_read to refresh element refs.' });
                if (el.tagName.toLowerCase() !== 'select')
                  return JSON.stringify({ ok: false, error: `Element <${el.tagName.toLowerCase()}> is not a <select> element.` });
                const wanted = {{encodedOption}};
                const opts = Array.from(el.options || []);
                const match = opts.find(o => o.value === wanted)
                  || opts.find(o => o.text.trim() === wanted.trim())
                  || opts.find(o => o.text.trim().toLowerCase() === wanted.trim().toLowerCase());
                if (!match) {
                  const available = opts.slice(0, 12).map(o => `${o.value} (${o.text.trim()})`).join(', ');
                  return JSON.stringify({ ok: false, error: `Option '${wanted}' not found in <select>. Available: ${available}` });
                }
                el.scrollIntoView({ block: 'center', inline: 'nearest' });
                if (typeof el.focus === 'function') el.focus();
                el.value = match.value;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Selected option "${match.text.trim()}" (value="${match.value}")` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildPressKeyScript(int? elementRef, string? selector, string key, string[]? modifiers)
    {
        var hasTarget = elementRef is not null || !string.IsNullOrWhiteSpace(selector);
        var lookup = hasTarget ? TargetLookupJs(elementRef, selector) : "null";
        var encodedKey = JsonSerializer.Serialize(key);
        var ctrl = modifiers?.Any(m => m is "ctrl" or "control") == true ? "true" : "false";
        var alt = modifiers?.Contains("alt") == true ? "true" : "false";
        var shift = modifiers?.Contains("shift") == true ? "true" : "false";
        var meta = modifiers?.Any(m => m is "meta" or "cmd" or "command") == true ? "true" : "false";
        return $$"""
            (() => {
              try {
                let target = {{lookup}};
                if ({{(hasTarget ? "true" : "false")}} && !target)
                  return JSON.stringify({ ok: false, error: 'Target element not found. Call browser_read to refresh element refs.' });
                if (target) {
                  target.scrollIntoView({ block: 'center', inline: 'nearest' });
                  if (typeof target.focus === 'function') target.focus();
                } else {
                  target = document.activeElement || document.body || document.documentElement;
                }
                const rawKey = {{encodedKey}};
                const key = rawKey === 'Space' ? ' ' : rawKey;
                const code = rawKey === 'Space' ? 'Space'
                  : (key.length === 1 && /[a-zA-Z]/.test(key)) ? 'Key' + key.toUpperCase()
                  : (key.length === 1 && /[0-9]/.test(key)) ? 'Digit' + key
                  : rawKey;
                const init = { key, code, bubbles: true, cancelable: true, ctrlKey: {{ctrl}}, altKey: {{alt}}, shiftKey: {{shift}}, metaKey: {{meta}} };
                target.dispatchEvent(new KeyboardEvent('keydown', init));
                if (key.length === 1 || key === 'Enter') target.dispatchEvent(new KeyboardEvent('keypress', init));
                target.dispatchEvent(new KeyboardEvent('keyup', init));
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Pressed key ${rawKey} on <${target.tagName ? target.tagName.toLowerCase() : 'document'}>.` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildHoverScript(int? elementRef, string? selector, double? x, double? y)
    {
        var resolve = ResolvePointJs(elementRef, selector, x, y);
        return $$"""
            (() => {
              try {
                {{resolve}}
                const target = el || document.body || document.documentElement;
                if (!target) return JSON.stringify({ ok: false, error: 'No element found at the target coordinates.' });
                const opts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy };
                if (typeof PointerEvent === 'function') {
                  target.dispatchEvent(new PointerEvent('pointerover', opts));
                  target.dispatchEvent(new PointerEvent('pointerenter', { ...opts, bubbles: false }));
                  target.dispatchEvent(new PointerEvent('pointermove', opts));
                }
                target.dispatchEvent(new MouseEvent('mouseover', opts));
                target.dispatchEvent(new MouseEvent('mouseenter', { ...opts, bubbles: false }));
                target.dispatchEvent(new MouseEvent('mousemove', opts));
                const tag = target.tagName ? target.tagName.toLowerCase() : 'document';
                const label = (target.innerText || (target.getAttribute && target.getAttribute('aria-label')) || '').replace(/\s+/g, ' ').trim().slice(0, 80);
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: `Hovered <${tag}>${label ? ' "' + label + '"' : ''} at (${Math.round(cx)}, ${Math.round(cy)})` });
              } catch (e) {
                return JSON.stringify({ ok: false, error: e && e.message ? e.message : String(e) });
              }
            })()
            """;
    }

    private static string BuildEvalScript(string script)
    {
        var trimmed = script.Trim();
        var isBody = trimmed.Contains("return ", StringComparison.Ordinal)
                     || trimmed.Contains("return;", StringComparison.Ordinal)
                     || trimmed.Contains(';')
                     || trimmed.StartsWith("const ", StringComparison.Ordinal)
                     || trimmed.StartsWith("let ", StringComparison.Ordinal)
                     || trimmed.StartsWith("var ", StringComparison.Ordinal)
                     || trimmed.StartsWith("for ", StringComparison.Ordinal)
                     || trimmed.StartsWith("if ", StringComparison.Ordinal)
                     || trimmed.StartsWith("while ", StringComparison.Ordinal)
                     || trimmed.StartsWith("try ", StringComparison.Ordinal);
        var wrapped = isBody ? $"(() => {{ {trimmed} }})()" : $"(() => (\n{trimmed}\n))()";
        return $$"""
            (() => {
              try {
                const value = {{wrapped}};
                let text;
                if (value === undefined) text = 'undefined';
                else if (value !== null && (typeof value === 'object' || typeof value === 'function') && typeof value.then === 'function')
                  text = '[Promise returned — browser_act eval is synchronous; assign the resolved result to window and read it after action="wait"]';
                else if (typeof value === 'string') text = value;
                else {
                  try { text = JSON.stringify(value, null, 2); }
                  catch (_) { text = String(value); }
                }
                return JSON.stringify({ ok: true, url: location.href, title: document.title || '', output: text });
              } catch (e) {
                return JSON.stringify({ ok: false, url: location.href, title: document.title || '', error: e && (e.stack || e.message) ? (e.stack || e.message) : String(e) });
              }
            })()
            """;
    }

    private static string? StringProp(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool BoolProp(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
