using static AxmolHub.MacObjcInterop;

namespace AxmolHub;

/// <summary>
/// Drives AppKit's <c>NSOpenPanel</c> directly on macOS for two cases Avalonia's storage provider cannot express:
/// picking an <c>.app</c> bundle as a file (AvaloniaUI/Avalonia#18303) and showing hidden (<c>.</c>-prefixed) folders
/// by default in the folder picker. Anything that fails returns <see cref="Outcome.Unavailable"/> so the caller can
/// fall back to Avalonia's <c>IStorageProvider</c>.
/// </summary>
internal static class MacOpenPanel
{
    internal enum Outcome
    {
        /// <summary>No panel was shown (not macOS, or the Objective-C calls failed); the caller should fall back.</summary>
        Unavailable,

        /// <summary>The panel was shown and dismissed without a choice.</summary>
        Cancelled,

        /// <summary>An item was chosen.</summary>
        Picked,
    }

    /// <summary>Shows a folder panel with hidden directories visible. Must run on the UI thread.</summary>
    internal static (Outcome Outcome, string? Path) PickFolder(string title) => Run(title, panel =>
    {
        SendVoid(panel, Sel("setCanChooseFiles:"), (byte)0);
        SendVoid(panel, Sel("setCanChooseDirectories:"), (byte)1);
        SendVoid(panel, Sel("setCanCreateDirectories:"), (byte)1);
        SendVoid(panel, Sel("setShowsHiddenFiles:"), (byte)1);
    });

    /// <summary>Shows an application-bundle file panel rooted at <c>/Applications</c>. Must run on the UI thread.</summary>
    internal static (Outcome Outcome, string? Path) PickApplication(string title) => Run(title, panel =>
    {
        SendVoid(panel, Sel("setCanChooseFiles:"), (byte)1);
        SendVoid(panel, Sel("setCanChooseDirectories:"), (byte)0);
        // Treated as files, the .app bundle itself is selectable instead of opening its Contents directory.
        SendVoid(panel, Sel("setTreatsFilePackagesAsDirectories:"), (byte)0);
        RestrictToApplications(panel);
        SetObject(panel, "setDirectoryURL:",
            Send(Class("NSURL"), Sel("fileURLWithPath:"), AutoreleasedNSString("/Applications")));
    });

    private static (Outcome Outcome, string? Path) Run(string title, Action<nint> configure)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return (Outcome.Unavailable, null);
        }

        try
        {
            var pool = Send(Class("NSAutoreleasePool"), Sel("new"));
            try
            {
                var panel = Send(Class("NSOpenPanel"), Sel("openPanel"));
                if (panel == 0)
                {
                    return (Outcome.Unavailable, null);
                }

                SetString(panel, "setTitle:", title);
                SendVoid(panel, Sel("setAllowsMultipleSelection:"), (byte)0);
                configure(panel);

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
                SendVoid(pool, Sel("drain"));
            }
        }
        catch (Exception)
        {
            return (Outcome.Unavailable, null);
        }
    }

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

    private static void SetObject(nint target, string selector, nint value) => SendVoid(target, Sel(selector), value);

    private static void SetString(nint target, string selector, string value)
        => SetObject(target, selector, AutoreleasedNSString(value));
}
