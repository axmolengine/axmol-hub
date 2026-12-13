using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>Shared file-manager reveal and path-copy menu items with live target resolution so menus never act on
/// a stale or no longer authorized path.</summary>
internal static class FileRevealMenu
{
    internal static void Add(ContextMenu menu, Window? owner, Func<string?> pathFor, bool directory = false)
    {
        var item = Create(() => owner, pathFor, directory);
        menu.Opened += (_, _) => Refresh(item, pathFor(), directory);
        menu.Items.Add(item);
    }

    internal static MenuItem Create(Func<Window?> ownerFor, Func<string?> pathFor, bool directory = false, Action? beforeReveal = null)
    {
        var item = new MenuItem { Tag = "reveal" };
        item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(FileManagerReveal.LabelKey));
        Refresh(item, pathFor(), directory);
        item.Click += async (_, _) =>
        {
            beforeReveal?.Invoke();
            if (pathFor() is not { } path
                || !(directory ? Directory.Exists(path) : File.Exists(path))
                || !await FileManagerReveal.TryRevealAsync(path))
                await HubDialog.ShowAsync(ownerFor(), HubStrings.Get(FileManagerReveal.LabelKey),
                    HubStrings.Get(directory ? "RevealDirectoryFailed" : "RevealFileFailed"));
        };
        return item;
    }

    internal static void Refresh(MenuItem item, string? path, bool directory = false)
    {
        item.IsEnabled = path is not null && (directory ? Directory.Exists(path) : File.Exists(path));
        ToolTip.SetTip(item, path);
    }

    internal static string? RelativePathFor(string? root, string path)
    {
        if (root is not { Length: > 0 }) return null;
        var relative = Path.GetRelativePath(root, path);
        return Path.IsPathRooted(relative) ? null : relative;
    }

    internal static void AddCopyPath(ContextMenu menu, Window? owner, Func<string?> pathFor, bool relative,
        Action<UserFeedback>? report = null)
    {
        var item = CreateCopyPath(() => owner, pathFor, relative, report);
        menu.Opened += (_, _) => RefreshCopyPath(item, owner, pathFor());
        menu.Items.Add(item);
    }

    internal static MenuItem CreateCopyPath(Func<Window?> ownerFor, Func<string?> pathFor, bool relative,
        Action<UserFeedback>? report = null)
    {
        var item = new MenuItem { Tag = relative ? "copyRelativePath" : "copyPath" };
        item.Bind(HeaderedSelectingItemsControl.HeaderProperty,
            new DynamicResourceExtension(relative ? "WorkspaceCopyRelativePath" : "WorkspaceCopyPath"));
        RefreshCopyPath(item, ownerFor(), pathFor());
        item.Click += async (_, _) =>
        {
            if (pathFor() is not { } path || ownerFor()?.Clipboard is not { } clipboard) return;
            try
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(DataFormat.Text, path));
                await clipboard.SetDataAsync(data);
                var key = relative ? "WorkspaceRelativePathCopied" : "WorkspaceEntryPathCopied";
                report?.Invoke(UserFeedback.Success(HubStrings.Get(key), key));
            }
            catch (Exception)
            {
                // Ignore transient clipboard lock or headless-session failures without interrupting the user.
            }
        };
        return item;
    }

    internal static void RefreshCopyPath(MenuItem item, Window? owner, string? path)
    {
        item.IsEnabled = path is not null && owner?.Clipboard is not null;
        ToolTip.SetTip(item, path);
    }
}
