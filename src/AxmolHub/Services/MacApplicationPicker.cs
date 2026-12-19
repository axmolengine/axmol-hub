using static AxmolHub.MacObjcInterop;

namespace AxmolHub;

/// <summary>
/// The one thing Avalonia's storage provider cannot do on macOS: show a **file** panel and hand back an
/// application bundle.
///
/// <para><c>OpenFilePickerAsync</c> lets the user click an <c>.app</c> and then returns nothing — the macOS backend
/// drops directories from the result by design (AvaloniaUI/Avalonia#18303). The folder panel is the only panel it
/// will return a bundle from, and it renders the bundle as a folder with a <c>Contents</c> child, which reads as
/// "browse a directory" rather than "choose an application"; narrowing it is not possible either, since
/// <c>FolderPickerOpenOptions</c> carries no type filter.</para>
///
/// <para>So this drives <c>NSOpenPanel</c> directly through the Objective-C runtime: same panel macOS shows in
/// its own dialogs, told to treat file packages as files and to accept only application bundles. It is
/// deliberately self-contained — no Avalonia internals, no IL patching — so an Avalonia upgrade cannot break it.
/// Anything that goes wrong returns <see cref="Outcome.Unavailable"/>, and the caller falls back to the folder
/// panel that already worked.</para>
/// </summary>
internal static class MacApplicationPicker
{
    internal enum Outcome
    {
        /// <summary>No panel was shown (not macOS, or the Objective-C calls failed); the caller should fall back.</summary>
        Unavailable,

        /// <summary>The panel was shown and dismissed without a choice.</summary>
        Cancelled,

        /// <summary>An application was chosen.</summary>
        Picked,
    }

    /// <summary>Shows the panel and waits for it. Must run on the UI thread — the same thread AppKit's run loop is on.</summary>
    internal static (Outcome Outcome, string? Path) Pick(string title)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return (Outcome.Unavailable, null);
        }

        try
        {
            // Everything allocated below (strings, the extension array, the URL) is autoreleased into this pool,
            // so one call leaks nothing. Objects AppKit owns are not touched.
            var pool = Send(Class("NSAutoreleasePool"), Sel("new"));
            try
            {
                var panel = Send(Class("NSOpenPanel"), Sel("openPanel"));
                if (panel == 0)
                {
                    return (Outcome.Unavailable, null);
                }

                SetString(panel, "setTitle:", title);
                Send(panel, Sel("setCanChooseFiles:"), (byte)1);
                Send(panel, Sel("setCanChooseDirectories:"), (byte)0);
                Send(panel, Sel("setAllowsMultipleSelection:"), (byte)0);
                // The whole point: with packages treated as directories the panel shows the bundle's contents and
                // selecting it yields the folder; treated as files, the bundle is the selectable item.
                Send(panel, Sel("setTreatsFilePackagesAsDirectories:"), (byte)0);
                RestrictToApplications(panel);
                SetObject(panel, "setDirectoryURL:",
                    Send(Class("NSURL"), Sel("fileURLWithPath:"), AutoreleasedNSString("/Applications")));

                // 1 is NSModalResponseOK; anything else is cancel.
                if (Send(panel, Sel("runModal")) != 1)
                {
                    return (Outcome.Cancelled, null);
                }

                var url = Send(panel, Sel("URL"));
                var path = url == 0 ? 0 : Send(url, Sel("path"));
                var chosen = ReadNSStringOrNull(path);
                return chosen is { Length: > 0 } ? (Outcome.Picked, chosen) : (Outcome.Cancelled, null);
            }
            finally
            {
                Send(pool, Sel("drain"));
            }
        }
        catch (Exception)
        {
            // A missing libobjc, a changed AppKit selector, a platform that is not really macOS: all of it means
            // "this route is not available", never "the settings page breaks".
            return (Outcome.Unavailable, null);
        }
    }

    /// <summary>
    /// Narrows the panel to application bundles: <c>allowedContentTypes</c> with the bundle UTI where
    /// <c>UTType</c> exists (macOS 11+), otherwise the deprecated extension list, which filters the same set.
    /// </summary>
    private static void RestrictToApplications(nint panel)
    {
        var uniformTypes = Class("UTType");
        if (uniformTypes != 0)
        {
            var appBundle = Send(uniformTypes, Sel("typeWithIdentifier:"), AutoreleasedNSString("com.apple.application-bundle"));
            if (appBundle != 0)
            {
                SetObject(panel, "setAllowedContentTypes:",
                    Send(Class("NSArray"), Sel("arrayWithObject:"), appBundle));
                return;
            }
        }

        SetObject(panel, "setAllowedFileTypes:", Send(Class("NSArray"), Sel("arrayWithObject:"), AutoreleasedNSString("app")));
    }

    private static void SetObject(nint target, string selector, nint value) => Send(target, Sel(selector), value);

    private static void SetString(nint target, string selector, string value)
        => SetObject(target, selector, AutoreleasedNSString(value));
}
