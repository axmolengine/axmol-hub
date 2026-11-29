using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using AxmolHub.Core;
using static AxmolHub.ShellCheckSupport;

namespace AxmolHub;

internal sealed partial class ShellDecisionsChecks
{
    /// <summary>The uncovered contract is native page lifetime across shell reparenting, not toolbar geometry.
    /// A loopback-only fixture proves it without visiting the network or touching a user's browser profile.</summary>
    private static async Task<bool> CheckWorkspaceBrowserAsync(MainWindow shell, string root)
    {
        var view = shell.WorkspaceViewForCheck!;
        view.HideFiles();
        view.OpenTool("browser");
        var browser = view.BrowserForCheck!;
        var empty = browser.WebViewForCheck is null;
        view.OpenTool("browser");
        var second = view.BrowserForCheck!;
        var multiple = !ReferenceEquals(browser, second) && browser.TabId != second.TabId && second.WebViewForCheck is null;
        view.SelectBrowserForCheck(browser.TabId);
        // Bind an ephemeral loopback port. No outbound access and no HTML loaded from the workspace.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        using var stop = new CancellationTokenSource();
        var serving = ServeAsync();
        try
        {
            browser.NavigateForCheck(url);
            await WaitUntilAsync(() => browser.WebViewForCheck?.TryGetPlatformHandle() is not null
                && browser.WebViewForCheck.Source == url && !browser.LoadingForCheck, maxTicks: 4000);
            var web = browser.WebViewForCheck;
            if (web?.TryGetPlatformHandle() is not { } handle) return false;
            await web.InvokeScript("window.hubLifetime = 'retained';");
            view.SelectBrowserForCheck(second.TabId);
            second.NavigateForCheck(new Uri(url, "/second"));
            await WaitUntilAsync(() => !second.LoadingForCheck && second.PageTitle == "Second page" && second.Favicon is not null, maxTicks: 4000);
            multiple &= !browser.IsNativeVisible && second.IsNativeVisible && browser.PageTitle == "First page"
                && browser.Favicon is not null && second.PageTitle == "Second page" && second.Favicon is not null
                && !ReferenceEquals(web, second.WebViewForCheck);
            view.SelectBrowserForCheck(browser.TabId);
            view.OpenTool("plan");
            var hidden = !browser.IsNativeVisible;
            view.SelectBrowserForCheck(browser.TabId);
            shell.UpdateLayout();
            shell.ClickInspectorExpandToggleForCheck();
            shell.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            shell.RestoreInspector();
            shell.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var retained = ReferenceEquals(web, browser.WebViewForCheck)
                && web.TryGetPlatformHandle()?.Handle == handle.Handle
                && (await web.InvokeScript("window.hubLifetime"))?.Contains("retained", StringComparison.Ordinal) == true;
            shell.OpenSettings();
            var covered = !browser.IsNativeVisible;
            shell.CloseSettings();
            view.ShowFiles();
            var drawer = !browser.IsNativeVisible;
            view.HideFiles();
            shell.ClickInspectorToggleForCheck();
            hidden &= !browser.IsNativeVisible;
            shell.ClickInspectorToggleForCheck();
            shell.NavigateTo("Projects");
            hidden &= !browser.IsNativeVisible;
            shell.NavigateTo("Assistant");
            var alternate = Path.Combine(root, "browser-other-workspace");
            Directory.CreateDirectory(alternate);
            view.SetContext(alternate, () => shell.Chat.EditorScopeFor("", alternate));
            var isolated = view.BrowserForCheck is null && !browser.IsNativeVisible && !second.IsNativeVisible;
            view.SetContext(root, () => shell.Chat.EditorScopeFor("", root));
            isolated &= ReferenceEquals(browser, view.BrowserForCheck);
            browser.NavigateForCheck(new Uri("file:///not-authorized.html"));
            var restricted = web.Source.Scheme == "http";
            // The address bar grants one local page directory, not arbitrary file navigation from a website.
            var localRoot = Path.Combine(root, "local-browser");
            Directory.CreateDirectory(localRoot);
            var localFile = new Uri(Path.Combine(localRoot, "中文 空格.html"));
            var otherFile = new Uri(Path.Combine(root, "outside-local.html"));
            File.WriteAllText(localFile.LocalPath, "<!doctype html><title>Local page</title><script src='page.js'></script><img src='image.png'>");
            File.WriteAllText(Path.Combine(localRoot, "page.js"), "window.localResource = 'loaded';");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Assets/hub-icon-256.png"), Path.Combine(localRoot, "image.png"));
            File.WriteAllText(otherFile.LocalPath, "<!doctype html><title>Outside</title>");
            restricted &= !browser.CanNavigateForCheck(localFile);
            browser.NavigateForCheck(localFile);
            await WaitUntilAsync(() => browser.PageTitle == "Local page" && !browser.LoadingForCheck, maxTicks: 4000);
            var local = browser.PageTitle == "Local page" && web.Source == localFile
                && (await web.InvokeScript("window.localResource === 'loaded' && document.querySelector('img').naturalWidth > 0 ? 'loaded' : 'missing'"))?.Contains("loaded", StringComparison.Ordinal) == true;
            restricted &= browser.CanNavigateForCheck(localFile) && !browser.CanNavigateForCheck(otherFile)
                && !browser.CanNavigateForCheck(new Uri("file://remote-server/share/page.html"));
            browser.NavigateForCheck(url);
            await WaitUntilAsync(() => browser.PageTitle == "First page" && !browser.LoadingForCheck, maxTicks: 4000);
            var bridge = shell.CreateWorkspaceBrowserBridge();
            var opened = await bridge.Open(root, new BrowserOpenRequest(url, browser.TabId, false, TimeSpan.FromSeconds(10)), CancellationToken.None);
            var snapshot = await bridge.Read(root, new BrowserReadRequest(browser.TabId, true, true, true, false, 2000), CancellationToken.None);
            var typed = await bridge.Act(root, new BrowserActRequest(browser.TabId, "type", 1, null, "assistant typed", false, 0, 0, 1000, null, TimeSpan.FromSeconds(10)), CancellationToken.None);
            var evaluated = await bridge.Act(root, new BrowserActRequest(browser.TabId, "eval", null, null, null, false, 0, 0, 1000, "console.warn('probe'); return document.querySelector('input').value;", TimeSpan.FromSeconds(10)), CancellationToken.None);
            var afterConsole = await bridge.Read(root, new BrowserReadRequest(browser.TabId, false, false, true, true, 1000), CancellationToken.None);
            var scopedRead = await bridge.Read(root, new BrowserReadRequest(browser.TabId, true, true, false, false, 1000, Selector: "#panel"), CancellationToken.None);
            var selected = await bridge.Act(root, new BrowserActRequest(browser.TabId, "select", null, "#mode", "beta", false, 0, 0, 1000, null, TimeSpan.FromSeconds(10)), CancellationToken.None);
            var hovered = await bridge.Act(root, new BrowserActRequest(browser.TabId, "hover", null, "#mode", null, false, 0, 0, 1000, null, TimeSpan.FromSeconds(10)), CancellationToken.None);
            var canvasClick = await bridge.Act(root, new BrowserActRequest(browser.TabId, "click", null, "#stage", null, false, 0, 0, 1000, null, TimeSpan.FromSeconds(10), X: 30, Y: 20), CancellationToken.None);
            var pointerCheck = await bridge.Act(root, new BrowserActRequest(browser.TabId, "eval", null, null, null, false, 0, 0, 1000, "Boolean(document.querySelector('[data-axmol-hub-overlay=\"1\"]')) && window.__canvasClicked === true", TimeSpan.FromSeconds(10)), CancellationToken.None);
            var pressed = await bridge.Act(root, new BrowserActRequest(browser.TabId, "press_key", null, "input", null, false, 0, 0, 1000, null, TimeSpan.FromSeconds(10), Key: "Enter"), CancellationToken.None);
            var promiseHint = await bridge.Act(root, new BrowserActRequest(browser.TabId, "eval", null, null, null, false, 0, 0, 1000, "Promise.resolve(42)", TimeSpan.FromSeconds(10)), CancellationToken.None);
            var captureRequest = new BrowserScreenshotRequest(browser.TabId, TimeSpan.FromSeconds(10));
            view.SelectBrowserForCheck(second.TabId);
            shell.OpenSettings();
            var coveredShot = await bridge.Capture!(root, captureRequest, CancellationToken.None);
            var captureRespectedOverlay = !coveredShot.Ok && coveredShot.Frame is null
                && ReferenceEquals(second, view.BrowserForCheck) && !browser.IsNativeVisible;
            shell.CloseSettings();
            var shot = await bridge.Capture!(root, captureRequest, CancellationToken.None);
            var pointerRestored = await bridge.Act(root, new BrowserActRequest(browser.TabId, "eval", null, null, null, false, 0, 0, 1000, "document.querySelector('div[data-axmol-hub-overlay=\"1\"]').style.visibility === ''", TimeSpan.FromSeconds(10)), CancellationToken.None);
            var screenshot = captureRespectedOverlay && shot.Ok && shot.Frame is { Width: > 2, Height: > 2 } capturedFrame
                && !capturedFrame.Stats.IsBlank() && ChatImageFormat.Identify(capturedFrame.Png) == ChatImageFormat.Png;
            var assistant = opened.Ok && opened.Title == "First page"
                && snapshot.Ok && snapshot.Elements?.Contains("fixture", StringComparison.Ordinal) == true
                && typed.Ok && evaluated.Ok && evaluated.Output == "assistant typed"
                && afterConsole.Ok && afterConsole.ConsoleOutput?.Contains("[WARN] probe", StringComparison.Ordinal) == true
                && scopedRead.Ok && scopedRead.Elements?.Contains("id=\"mode\"", StringComparison.Ordinal) == true
                && selected.Ok && hovered.Ok && canvasClick.Ok && pressed.Ok
                && pointerCheck.Ok && pointerCheck.Output == "true"
                && pointerRestored.Ok && pointerRestored.Output == "true"
                && promiseHint.Ok && promiseHint.Output?.Contains("Promise returned", StringComparison.Ordinal) == true
                && bridge.PeekTabUrl(root, browser.TabId) == url
                && screenshot;
            var closedByAssistant = await bridge.Act(root, new BrowserActRequest(browser.TabId, "close", null, null, null, false, 0, 0, 1000, null, TimeSpan.FromSeconds(10)), CancellationToken.None);
            assistant &= closedByAssistant.Ok;
            Dispatcher.UIThread.RunJobs();
            var released = browser.DisposedForCheck && browser.WebViewForCheck is null && ReferenceEquals(second, view.BrowserForCheck)
                && !second.DisposedForCheck && second.IsNativeVisible;
            view.CloseToolForCheck(second.TabId);
            // Closing during native controller initialization must not destroy its parent HWND early.
            view.OpenTool("browser");
            var quick = view.BrowserForCheck!;
            quick.NavigateForCheck(url);
            view.CloseToolForCheck(quick.TabId);
            await WaitUntilAsync(() => quick.WebViewForCheck is null, maxTicks: 4000);
            released &= quick.DisposedForCheck && quick.WebViewForCheck is null;
            shell.SelectWorkspaceDocument(Path.Combine(root, "src/main.cpp"));
            Console.WriteLine($"workspace browser: empty={empty}, multiple={multiple}, hidden={hidden}, retained={retained}, covered={covered}, drawer={drawer}, isolated={isolated}, local={local}, restricted={restricted}, assistant={assistant}, released={released}");
            return empty && multiple && hidden && retained && covered && drawer && isolated && local && restricted && assistant && released;
        }
        finally
        {
            stop.Cancel();
            server.Stop();
            try { await serving; } catch (OperationCanceledException) { } catch (SocketException) { }
            while (view.BrowserForCheck is { } remaining) view.CloseToolForCheck(remaining.TabId);
        }

        async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await server.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                try
                {
                    var buffer = new byte[4096];
                    var read = await stream.ReadAsync(buffer, stop.Token);
                    var request = Encoding.ASCII.GetString(buffer, 0, read);
                    var svg = request.StartsWith("GET /icon.svg ", StringComparison.Ordinal);
                    var png = request.StartsWith("GET /favicon.ico ", StringComparison.Ordinal);
                    var other = request.StartsWith("GET /second ", StringComparison.Ordinal);
                    var title = other ? "Second page" : "First page";
                    var body = png ? File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets/hub-icon-256.png"))
                        : Encoding.UTF8.GetBytes(svg ? "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'><rect width='16' height='16' fill='#36a'/></svg>"
                            : $"<!doctype html><html><head><title>{title}</title>{(other ? "<link rel='icon' href='/icon.svg'>" : "")}</head><body><input aria-label='fixture' value='native browser fixture'><div id='panel'><select id='mode'><option value='alpha'>Alpha</option><option value='beta'>Beta</option></select><canvas id='stage' width='120' height='60' onmousedown='window.__canvasClicked=true'></canvas></div></body></html>");
                    var type = png ? "image/png" : svg ? "image/svg+xml" : "text/html; charset=utf-8";
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, stop.Token);
                    await stream.WriteAsync(body, stop.Token);
                }
                catch (IOException) { /* A stopped page may close its connection before the response is written. */ }
            }
        }
    }
}
