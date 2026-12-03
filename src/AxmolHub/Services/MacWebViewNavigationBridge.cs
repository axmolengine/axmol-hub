using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Platform;

namespace AxmolHub;

internal sealed record MacWebViewNavigationError(string Domain, long Code, string Description, bool IsProvisional, bool IsCancelled);

/// <summary>
/// Wraps Avalonia's macOS <c>WKNavigationDelegate</c> to surface load failures (<c>didFailProvisionalNavigation</c>,
/// <c>didFailNavigation</c>, and content-process termination) that Avalonia 12.1.x omits, and injects Hub's console
/// capture script at document start so early WASM/module boot logs are recorded before page scripts run.
/// </summary>
internal sealed class MacWebViewNavigationBridge : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ProxyClassName = "AxmolHubWKNavigationDelegateProxy";
    private static readonly Fn3 DecidePolicyCb = OnDecidePolicy, FailProvisionalCb = OnFailProvisional, FailNavCb = OnFailNav;
    private static readonly Fn2 DidFinishCb = OnDidFinish;
    private static readonly Fn1 DidTerminateCb = OnDidTerminate;
    private static readonly object Gate = new();
    private static readonly Dictionary<nint, MacWebViewNavigationBridge> Owners = [];

    private readonly nint _webView;
    private readonly Action<MacWebViewNavigationError> _onFailed;
    private nint _originalDelegate, _proxy;

    private MacWebViewNavigationBridge(nint webView, nint originalDelegate, Action<MacWebViewNavigationError> onFailed)
    {
        _webView = webView;
        _originalDelegate = originalDelegate;
        _onFailed = onFailed;
        _proxy = Send(Send(EnsureProxyClass(), Sel("alloc")), Sel("init"));
        if (_proxy == 0) throw new InvalidOperationException("Could not initialize WKNavigationDelegate proxy.");
        if (_originalDelegate != 0) Send(_originalDelegate, Sel("retain"));
        lock (Gate) Owners[_proxy] = this;
        SetObject(_webView, Sel("setNavigationDelegate:"), _proxy);
    }

    internal static MacWebViewNavigationBridge? Install(
        IPlatformHandle? handle, string? documentStartScript, Action<MacWebViewNavigationError> onFailed, Action<string> log)
    {
        if (!OperatingSystem.IsMacOS() || handle is not IAppleWKWebViewPlatformHandle { WKWebView: not 0 } apple)
            return null;
        try
        {
            if (!string.IsNullOrWhiteSpace(documentStartScript))
                InjectDocumentStartScript(apple.WKWebView, documentStartScript, log);
            var bridge = new MacWebViewNavigationBridge(apple.WKWebView, Send(apple.WKWebView, Sel("navigationDelegate")), onFailed);
            log("native WKNavigationDelegate failure bridge installed");
            return bridge;
        }
        catch (Exception ex)
        {
            log("native WKNavigationDelegate bridge failed: " + ex.Message);
            return null;
        }
    }

    private static void InjectDocumentStartScript(nint webView, string script, Action<string> log)
    {
        var controller = Send(Send(webView, Sel("configuration")), Sel("userContentController"));
        var source = controller != 0 ? SendString(Class("NSString"), Sel("stringWithUTF8String:"), script) : 0;
        if (source == 0) return;
        // WKUserScriptInjectionTimeAtDocumentStart = 0, forMainFrameOnly = YES (1).
        var userScript = InitUserScript(Send(Class("WKUserScript"), Sel("alloc")),
            Sel("initWithSource:injectionTime:forMainFrameOnly:"), source, 0, 1);
        if (userScript == 0) return;
        try { SetObject(controller, Sel("addUserScript:"), userScript); log("native document-start console user script installed"); }
        finally { Send(userScript, Sel("release")); }
    }

    private static nint EnsureProxyClass()
    {
        lock (Gate)
        {
            if (Class(ProxyClassName) is not 0 and var existing) return existing;
            var type = AllocateClass(Class("NSObject"), ProxyClassName, 0);
            if (type == 0) throw new InvalidOperationException("Could not allocate WKNavigationDelegate proxy class.");
            (string Sel, nint Imp, string Sig)[] methods =
            [
                ("webView:decidePolicyForNavigationAction:decisionHandler:", Marshal.GetFunctionPointerForDelegate(DecidePolicyCb), "v@:@@?\0"),
                ("webView:didFinishNavigation:", Marshal.GetFunctionPointerForDelegate(DidFinishCb), "v@:@@\0"),
                ("webView:didFailProvisionalNavigation:withError:", Marshal.GetFunctionPointerForDelegate(FailProvisionalCb), "v@:@@@\0"),
                ("webView:didFailNavigation:withError:", Marshal.GetFunctionPointerForDelegate(FailNavCb), "v@:@@@\0"),
                ("webViewWebContentProcessDidTerminate:", Marshal.GetFunctionPointerForDelegate(DidTerminateCb), "v@:@\0"),
            ];
            foreach (var (sel, imp, sig) in methods)
                if (AddMethod(type, Sel(sel), imp, Encoding.ASCII.GetBytes(sig)) == 0)
                    throw new InvalidOperationException($"Could not register selector '{sel}'.");
            RegisterClass(type);
            return type;
        }
    }

    private static MacWebViewNavigationBridge? OwnerOf(nint self) { lock (Gate) return Owners.GetValueOrDefault(self); }
    private static bool CanForward(MacWebViewNavigationBridge? owner, nint sel)
        => owner is { _originalDelegate: not 0 } && RespondsTo(owner._originalDelegate, Sel("respondsToSelector:"), sel) != 0;

    private static void OnDecidePolicy(nint self, nint sel, nint webView, nint action, nint handler)
    {
        try
        {
            var owner = OwnerOf(self);
            if (CanForward(owner, sel)) { SendVoid3(owner!._originalDelegate, sel, webView, action, handler); return; }
        }
        catch (Exception) { }
        // Fallback: Apple 64-bit Block_layout invoke pointer sits at offset 16; WKNavigationActionPolicyAllow = 1.
        if (handler != 0)
            try { Marshal.GetDelegateForFunctionPointer<PolicyBlock>(Marshal.ReadIntPtr(handler, 16))(handler, 1); }
            catch (Exception) { }
    }

    private static void OnDidFinish(nint self, nint sel, nint webView, nint nav)
    {
        try { var owner = OwnerOf(self); if (CanForward(owner, sel)) SendVoid2(owner!._originalDelegate, sel, webView, nav); }
        catch (Exception) { }
    }

    private static void OnFailProvisional(nint self, nint sel, nint webView, nint nav, nint error) => HandleFailure(self, sel, webView, nav, error, true);
    private static void OnFailNav(nint self, nint sel, nint webView, nint nav, nint error) => HandleFailure(self, sel, webView, nav, error, false);

    private static void HandleFailure(nint self, nint sel, nint webView, nint nav, nint error, bool isProvisional)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is null) return;
            if (CanForward(owner, sel)) SendVoid3(owner._originalDelegate, sel, webView, nav, error);
            var domain = ReadNsString(error != 0 ? Send(error, Sel("domain")) : 0) ?? "NSURLErrorDomain";
            var code = error != 0 ? (long)Send(error, Sel("code")) : -1;
            var desc = ReadNsString(error != 0 ? Send(error, Sel("localizedDescription")) : 0) ?? "The page failed to load.";
            var cancelled = (domain == "NSURLErrorDomain" && code == -999) || (domain == "WebKitErrorDomain" && code == 102);
            owner._onFailed(new MacWebViewNavigationError(domain, code, desc, isProvisional, cancelled));
        }
        catch (Exception) { }
    }

    private static void OnDidTerminate(nint self, nint sel, nint webView)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is null) return;
            if (CanForward(owner, sel)) SendVoid1(owner._originalDelegate, sel, webView);
            owner._onFailed(new MacWebViewNavigationError("WKErrorDomain", -1, "Web content process terminated.", false, false));
        }
        catch (Exception) { }
    }

    private static string? ReadNsString(nint ns) => ns != 0 && Send(ns, Sel("UTF8String")) is not 0 and var utf8 ? Marshal.PtrToStringUTF8(utf8) : null;

    public void Dispose()
    {
        if (_proxy == 0) return;
        try { if (Send(_webView, Sel("navigationDelegate")) == _proxy) SetObject(_webView, Sel("setNavigationDelegate:"), _originalDelegate); }
        catch (Exception) { }
        lock (Gate) Owners.Remove(_proxy);
        if (_originalDelegate != 0) { try { Send(_originalDelegate, Sel("release")); } catch (Exception) { } _originalDelegate = 0; }
        try { Send(_proxy, Sel("release")); } catch (Exception) { }
        _proxy = 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Fn1(nint self, nint sel, nint a1);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Fn2(nint self, nint sel, nint a1, nint a2);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Fn3(nint self, nint sel, nint a1, nint a2, nint a3);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PolicyBlock(nint block, nint policy);

    [DllImport(ObjC, EntryPoint = "objc_getClass")] private static extern nint Class(string name);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")] private static extern nint AllocateClass(nint parent, string name, nuint extra);
    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")] private static extern void RegisterClass(nint type);
    [DllImport(ObjC, EntryPoint = "class_addMethod")] private static extern byte AddMethod(nint type, nint selector, nint imp, byte[] sig);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte RespondsTo(nint receiver, nint selector, nint targetSel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SetObject(nint receiver, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendVoid1(nint receiver, nint selector, nint a1);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendVoid2(nint receiver, nint selector, nint a1, nint a2);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendVoid3(nint receiver, nint selector, nint a1, nint a2, nint a3);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint InitUserScript(nint receiver, nint selector, nint source, nint injectionTime, byte mainFrameOnly);
}
