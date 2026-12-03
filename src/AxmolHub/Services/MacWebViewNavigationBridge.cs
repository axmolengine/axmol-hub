using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Platform;

namespace AxmolHub;

internal sealed record MacWebViewNavigationError(
    string Domain,
    long Code,
    string Description,
    bool IsProvisional,
    bool IsCancelled);

/// <summary>
/// Bridges macOS <c>WKWebView</c> navigation failure callbacks that Avalonia's 12.1.x adapter omits
/// (<c>didFailProvisionalNavigation:withError:</c>, <c>didFailNavigation:withError:</c>, and
/// <c>webViewWebContentProcessDidTerminate:</c>) while transparently forwarding Avalonia's own
/// <c>WKNavigationDelegate</c> callbacks. Also injects Hub's console capture script at document start
/// so early WASM/module boot logs and errors are recorded before page scripts run.
/// </summary>
internal sealed class MacWebViewNavigationBridge : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ProxyClassName = "AxmolHubWKNavigationDelegateProxy";

    private static readonly DecidePolicyHandler DecidePolicyCallback = OnDecidePolicy;
    private static readonly DidFinishHandler DidFinishCallback = OnDidFinish;
    private static readonly DidFailHandler DidFailProvisionalCallback = OnDidFailProvisional;
    private static readonly DidFailHandler DidFailNavigationCallback = OnDidFailNavigation;
    private static readonly DidTerminateHandler DidTerminateCallback = OnDidTerminate;

    private static readonly object Gate = new();
    private static readonly Dictionary<nint, MacWebViewNavigationBridge> Owners = [];

    private readonly nint _webView;
    private readonly Action<MacWebViewNavigationError> _onFailed;
    private readonly Action<string> _log;
    private nint _originalDelegate;
    private nint _proxy;

    private MacWebViewNavigationBridge(
        nint webView,
        nint originalDelegate,
        Action<MacWebViewNavigationError> onFailed,
        Action<string> log)
    {
        _webView = webView;
        _originalDelegate = originalDelegate;
        _onFailed = onFailed;
        _log = log;

        var type = EnsureProxyClass();
        _proxy = Send(Send(type, Sel("alloc")), Sel("init"));
        if (_proxy == 0)
            throw new InvalidOperationException("Could not initialize the WKNavigationDelegate proxy.");

        if (_originalDelegate != 0)
            Send(_originalDelegate, Sel("retain"));

        lock (Gate) Owners[_proxy] = this;
        SetObject(_webView, Sel("setNavigationDelegate:"), _proxy);
    }

    internal static MacWebViewNavigationBridge? Install(
        IPlatformHandle? handle,
        string? documentStartScript,
        Action<MacWebViewNavigationError> onFailed,
        Action<string> log)
    {
        if (!OperatingSystem.IsMacOS()
            || handle is not IAppleWKWebViewPlatformHandle { WKWebView: not 0 } apple)
            return null;

        try
        {
            if (!string.IsNullOrWhiteSpace(documentStartScript))
                InjectDocumentStartScript(apple.WKWebView, documentStartScript, log);

            var currentDelegate = Send(apple.WKWebView, Sel("navigationDelegate"));
            var bridge = new MacWebViewNavigationBridge(apple.WKWebView, currentDelegate, onFailed, log);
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
        var config = Send(webView, Sel("configuration"));
        if (config == 0) return;
        var controller = Send(config, Sel("userContentController"));
        if (controller == 0) return;
        var userScriptClass = Class("WKUserScript");
        var nsStringClass = Class("NSString");
        if (userScriptClass == 0 || nsStringClass == 0) return;

        var source = SendString(nsStringClass, Sel("stringWithUTF8String:"), script);
        if (source == 0) return;

        // WKUserScriptInjectionTimeAtDocumentStart = 0, forMainFrameOnly = YES (1).
        var allocated = Send(userScriptClass, Sel("alloc"));
        var userScript = InitUserScript(allocated, Sel("initWithSource:injectionTime:forMainFrameOnly:"), source, 0, 1);
        if (userScript == 0) return;
        try
        {
            SetObject(controller, Sel("addUserScript:"), userScript);
            log("native document-start console user script installed");
        }
        finally
        {
            Send(userScript, Sel("release"));
        }
    }

    private static nint EnsureProxyClass()
    {
        lock (Gate)
        {
            var type = Class(ProxyClassName);
            if (type != 0) return type;

            type = AllocateClass(Class("NSObject"), ProxyClassName, 0);
            if (type == 0)
                throw new InvalidOperationException("Could not allocate WKNavigationDelegate proxy class.");

            RegisterMethod(type, "webView:decidePolicyForNavigationAction:decisionHandler:",
                Marshal.GetFunctionPointerForDelegate(DecidePolicyCallback), "v@:@@?\0");
            RegisterMethod(type, "webView:didFinishNavigation:",
                Marshal.GetFunctionPointerForDelegate(DidFinishCallback), "v@:@@\0");
            RegisterMethod(type, "webView:didFailProvisionalNavigation:withError:",
                Marshal.GetFunctionPointerForDelegate(DidFailProvisionalCallback), "v@:@@@\0");
            RegisterMethod(type, "webView:didFailNavigation:withError:",
                Marshal.GetFunctionPointerForDelegate(DidFailNavigationCallback), "v@:@@@\0");
            RegisterMethod(type, "webViewWebContentProcessDidTerminate:",
                Marshal.GetFunctionPointerForDelegate(DidTerminateCallback), "v@:@\0");

            RegisterClass(type);
            return type;
        }
    }

    private static void RegisterMethod(nint type, string selectorName, nint imp, string signature)
    {
        if (AddMethod(type, Sel(selectorName), imp, Encoding.ASCII.GetBytes(signature)) == 0)
            throw new InvalidOperationException($"Could not register selector '{selectorName}'.");
    }

    private static MacWebViewNavigationBridge? OwnerOf(nint self)
    {
        lock (Gate) return Owners.TryGetValue(self, out var owner) ? owner : null;
    }

    private static void OnDecidePolicy(nint self, nint selector, nint webView, nint navigationAction, nint decisionHandler)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is { _originalDelegate: not 0 }
                && RespondsTo(owner._originalDelegate, Sel("respondsToSelector:"), selector) != 0)
            {
                SendVoid3(owner._originalDelegate, selector, webView, navigationAction, decisionHandler);
                return;
            }
        }
        catch (Exception)
        {
            // Never let a managed exception escape into Objective-C.
        }

        if (decisionHandler != 0)
        {
            try
            {
                // Apple's 64-bit Block_layout places the invoke pointer at byte offset 16.
                // WKNavigationActionPolicyAllow = 1.
                var invoke = Marshal.ReadIntPtr(decisionHandler, 16);
                Marshal.GetDelegateForFunctionPointer<PolicyDecisionBlock>(invoke)(decisionHandler, 1);
            }
            catch (Exception) { }
        }
    }

    private static void OnDidFinish(nint self, nint selector, nint webView, nint navigation)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is { _originalDelegate: not 0 }
                && RespondsTo(owner._originalDelegate, Sel("respondsToSelector:"), selector) != 0)
            {
                SendVoid2(owner._originalDelegate, selector, webView, navigation);
            }
        }
        catch (Exception) { }
    }

    private static void OnDidFailProvisional(nint self, nint selector, nint webView, nint navigation, nint error)
        => HandleFailure(self, selector, webView, navigation, error, isProvisional: true);

    private static void OnDidFailNavigation(nint self, nint selector, nint webView, nint navigation, nint error)
        => HandleFailure(self, selector, webView, navigation, error, isProvisional: false);

    private static void HandleFailure(nint self, nint selector, nint webView, nint navigation, nint error, bool isProvisional)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is null) return;

            if (owner._originalDelegate != 0
                && RespondsTo(owner._originalDelegate, Sel("respondsToSelector:"), selector) != 0)
            {
                SendVoid3(owner._originalDelegate, selector, webView, navigation, error);
            }

            var domain = ReadNsString(error != 0 ? Send(error, Sel("domain")) : 0) ?? "NSURLErrorDomain";
            var code = error != 0 ? (long)Send(error, Sel("code")) : -1;
            var description = ReadNsString(error != 0 ? Send(error, Sel("localizedDescription")) : 0)
                ?? "The page failed to load.";
            var isCancelled = (string.Equals(domain, "NSURLErrorDomain", StringComparison.Ordinal) && code == -999)
                || (string.Equals(domain, "WebKitErrorDomain", StringComparison.Ordinal) && code == 102);

            owner._onFailed(new MacWebViewNavigationError(domain, code, description, isProvisional, isCancelled));
        }
        catch (Exception)
        {
            // Never let a managed exception escape into Objective-C.
        }
    }

    private static void OnDidTerminate(nint self, nint selector, nint webView)
    {
        try
        {
            var owner = OwnerOf(self);
            if (owner is null) return;

            if (owner._originalDelegate != 0
                && RespondsTo(owner._originalDelegate, Sel("respondsToSelector:"), selector) != 0)
            {
                SendVoid1(owner._originalDelegate, selector, webView);
            }

            owner._onFailed(new MacWebViewNavigationError(
                "WKErrorDomain", -1, "Web content process terminated.", IsProvisional: false, IsCancelled: false));
        }
        catch (Exception) { }
    }

    private static string? ReadNsString(nint nsString)
    {
        if (nsString == 0) return null;
        var utf8 = Send(nsString, Sel("UTF8String"));
        return utf8 != 0 ? Marshal.PtrToStringUTF8(utf8) : null;
    }

    public void Dispose()
    {
        if (_proxy == 0) return;
        try
        {
            if (Send(_webView, Sel("navigationDelegate")) == _proxy)
                SetObject(_webView, Sel("setNavigationDelegate:"), _originalDelegate);
        }
        catch (Exception) { }

        lock (Gate) Owners.Remove(_proxy);
        if (_originalDelegate != 0)
        {
            try { Send(_originalDelegate, Sel("release")); }
            catch (Exception) { }
            _originalDelegate = 0;
        }
        try { Send(_proxy, Sel("release")); }
        catch (Exception) { }
        _proxy = 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecidePolicyHandler(nint self, nint selector, nint webView, nint navigationAction, nint decisionHandler);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DidFinishHandler(nint self, nint selector, nint webView, nint navigation);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DidFailHandler(nint self, nint selector, nint webView, nint navigation, nint error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DidTerminateHandler(nint self, nint selector, nint webView);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PolicyDecisionBlock(nint block, nint policy);

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint Class(string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint Sel(string name);

    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")]
    private static extern nint AllocateClass(nint parent, string name, nuint extra);

    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static extern void RegisterClass(nint type);

    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern byte AddMethod(nint type, nint selector, nint implementation, byte[] signature);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte RespondsTo(nint receiver, nint selector, nint targetSelector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SetObject(nint receiver, nint selector, nint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid1(nint receiver, nint selector, nint arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid2(nint receiver, nint selector, nint arg1, nint arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid3(nint receiver, nint selector, nint arg1, nint arg2, nint arg3);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint InitUserScript(nint receiver, nint selector, nint source, nint injectionTime, byte forMainFrameOnly);
}
