using Avalonia.Platform;
using static AxmolHub.MacObjcInterop;

namespace AxmolHub;

/// <summary>WKWebView's file loader grants relative resources access to the document's directory, not the disk.</summary>
internal static class MacWebViewFiles
{
    internal static void Navigate(IPlatformHandle? handle, Uri file)
    {
        if (handle is not IAppleWKWebViewPlatformHandle { WKWebView: not 0 } apple)
            throw new InvalidOperationException("WKWebView is not ready to load a local file.");
        var urlClass = Class("NSURL");
        var url = Send(urlClass, Sel("URLWithString:"), AutoreleasedNSString(file.AbsoluteUri));
        var folder = Send(urlClass, Sel("fileURLWithPath:"), AutoreleasedNSString(Path.GetDirectoryName(file.LocalPath)!));
        if (url == 0 || folder == 0 || Send(apple.WKWebView, Sel("loadFileURL:allowingReadAccessToURL:"), url, folder) == 0)
            throw new InvalidOperationException("WKWebView could not load the local file.");
    }
}
