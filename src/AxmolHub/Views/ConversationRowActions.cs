using Avalonia;
using Avalonia.Controls;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>Shared conversation row menu actions (copy metadata, clipboard write, and delete confirmation)
/// used by both the active sidebar and the archived-sessions settings view.</summary>
internal static class ConversationRowActions
{
    internal static void AddCopyAndDeleteItems(
        MenuFlyout menu,
        ConversationSummary summary,
        ChatWorkspace chat,
        Func<string, string, Task> copyAsync,
        Func<ConversationSummary, Task> deleteAsync)
    {
        var copyId = new MenuItem { Header = HubStrings.Get("CopyConversationId") };
        copyId.Click += (_, _) => _ = copyAsync(summary.Id, "ConversationIdCopied");
        menu.Items.Add(copyId);

        var copyDeepLink = new MenuItem { Header = HubStrings.Get("CopyConversationDeepLink") };
        copyDeepLink.Click += (_, _) => _ = copyAsync(
            $"axmolhub://sessions/{Uri.EscapeDataString(summary.Id)}", "ConversationDeepLinkCopied");
        menu.Items.Add(copyDeepLink);

        var copyPath = new MenuItem { Header = HubStrings.Get("CopyConversationFilePath") };
        copyPath.Click += (_, _) => _ = copyAsync(chat.SessionFilePath(summary.Id), "ConversationFilePathCopied");
        menu.Items.Add(copyPath);

        var delete = new MenuItem { Header = HubStrings.Get("DeleteConversation") };
        delete.Click += async (_, _) => await deleteAsync(summary);
        menu.Items.Add(delete);
    }

    internal static async Task CopyTextAsync(
        Visual host,
        Func<string, Task>? testWriter,
        string text,
        string copiedMessageKey,
        Action<UserFeedback>? report)
    {
        try
        {
            if (testWriter is { } writer)
                await writer(text);
            else if (TopLevel.GetTopLevel(host)?.Clipboard is { } clipboard)
                await ChatMessageClipboard.SetTextAsync(clipboard, text);
            else
                return;

            report?.Invoke(UserFeedback.Success(HubStrings.Get(copiedMessageKey), copiedMessageKey));
        }
        catch (Exception)
        {
            // Clipboard failures in locked or headless sessions should not interrupt the user.
        }
    }

    internal static async Task ConfirmDeleteAsync(
        Visual host,
        ChatWorkspace? chat,
        ConversationSummary summary,
        bool fallbackTitle = false)
    {
        if (chat is null) return;
        var owner = TopLevel.GetTopLevel(host) as Window;
        var title = fallbackTitle && summary.Title.Length == 0
            ? HubStrings.Get("NewConversation")
            : summary.Title;
        var useRecycleBin = await DeleteConfirmation.ShowAsync(
            owner, HubStrings.Get("DeleteConversation"), title, null, HubStrings.Get("DeleteConversationPrompt"));
        if (useRecycleBin is null) return;
        try { await chat.DeleteConversationAsync(summary.Id, useRecycleBin.Value); }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(owner, HubStrings.Get("DeleteConversation"),
                string.Format(HubStrings.Get("DeleteFailed"), ex.Message));
        }
    }
}
