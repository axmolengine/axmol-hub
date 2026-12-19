using System.Runtime.InteropServices;
using Avalonia.Platform;
using static AxmolHub.MacObjcInterop;

namespace AxmolHub;

/// <summary>Native WebView surface adjustments (macOS background drawing and cross-platform page zoom).</summary>
internal static class WebViewNative
{
    private const int CoreWebView2ControllerPutZoomFactorVtableIndex = 8;

    internal static void EnableBackground(IPlatformHandle? handle)
    {
        if (!OperatingSystem.IsMacOS() || MacWebViewHandle(handle) is not (not 0 and var webView)) return;
        // Avalonia's macOS adapter disables WKWebView's page background through this same KVC key.
        // Restore native drawing; changing Background alone leaves an unstyled page transparent.
        var enabled = Send(Class("NSNumber"), Sel("numberWithBool:"), (byte)1);
        var key = AutoreleasedNSString("drawsBackground");
        SendVoid(webView, Sel("setValue:forKey:"), enabled, key);
    }

    internal static bool SetZoom(IPlatformHandle? handle, double zoom)
    {
        if (handle is null || !double.IsFinite(zoom) || zoom <= 0) return false;
        try
        {
            if (OperatingSystem.IsMacOS() && MacWebViewHandle(handle) is not 0 and var wkWebView)
            {
                var setPageZoom = Sel("setPageZoom:");
                if (SendByte(wkWebView, Sel("respondsToSelector:"), setPageZoom) == 0) return false;
                SendVoid(wkWebView, setPageZoom, zoom);
                return true;
            }
            if (OperatingSystem.IsWindows() && handle is IWindowsWebView2PlatformHandle { CoreWebView2Controller: not 0 } win)
            {
                var vtable = Marshal.ReadIntPtr(win.CoreWebView2Controller);
                var putZoomPtr = Marshal.ReadIntPtr(vtable, CoreWebView2ControllerPutZoomFactorVtableIndex * nint.Size);
                var putZoom = Marshal.GetDelegateForFunctionPointer<PutZoomFactorFn>(putZoomPtr);
                return putZoom(win.CoreWebView2Controller, zoom) == 0;
            }
            if (OperatingSystem.IsLinux() && handle is IGtkWebViewPlatformHandle { WebKitWebView: not 0 } gtk)
            {
                WebKitSetZoomLevel(gtk.WebKitWebView, zoom);
                return true;
            }
        }
        catch (Exception)
        {
            // Platform zoom is best-effort; ignore unsupported runtimes or torn-down native hosts.
        }
        return false;
    }

    private static nint MacWebViewHandle(IPlatformHandle? handle)
        => handle is IAppleWKWebViewPlatformHandle { WKWebView: not 0 } apple ? apple.WKWebView : handle?.Handle ?? 0;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutZoomFactorFn(nint controller, double zoomFactor);

    [DllImport("libwebkit2gtk-4.1.so.0", EntryPoint = "webkit_web_view_set_zoom_level")]
    private static extern void WebKitSetZoomLevel(nint webView, double zoomLevel);
}
