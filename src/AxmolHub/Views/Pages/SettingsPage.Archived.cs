using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

public partial class SettingsPage
{
    private enum ArchivedRowAction { Open, Restore }

    private sealed record ArchivedSessionRow(ConversationSummary Summary);

    /// <summary>Selected scope filter: null = all, <see cref="SessionGroupKey.Recent"/> = plain chats,
    /// or a <c>ws:...</c> canonical workspace key.</summary>
    private string? _archivedScopeKey;

    private MenuFlyout? _archivedScopeMenu;
    private List<ArchivedSessionRow> _archivedRows = [];
    private bool _archivedLayoutPendingForCheck;

    /// <summary>Captures clipboard writes during shell checks without altering the host clipboard.</summary>
    internal Func<string, Task>? TestArchivedClipboardWriter { get; set; }

    private void WireArchivedSessions()
    {
        ArchivedSessionList.ItemTemplate = new FuncDataTemplate<ArchivedSessionRow>(
            (row, _) => row is null ? new Border() : BuildArchivedSessionRow(row.Summary),
            supportsRecycling: false);
        ArchivedSessionList.LayoutUpdated += (_, _) => _archivedLayoutPendingForCheck = false;

        RestoreAllArchivedButton.Click += (_, _) =>
        {
            if (_archivedScopeKey is not null || !string.IsNullOrWhiteSpace(ArchivedSearchBox.Text)) return;
            _chat.RestoreArchivedSessions();
        };
        ArchivedScopeButton.Click += (_, _) => OpenArchivedScopeMenu();

        // Listen on TextProperty rather than TextChanged: Avalonia 12 does not raise TextChanged on
        // programmatic Text assignments used by automated checks.
        ArchivedSearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) RebuildArchivedSessionsIfVisible();
        };
    }

    private void RebuildArchivedSessionsIfVisible()
    {
        if (_selectedCategory == "archived") RebuildArchivedSessions();
    }

    private List<(string Key, string Label, string Root)> ArchivedWorkspaceScopes(ConversationSummary[] archived)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scopes = new List<(string Key, string Label, string Root)>();

        void AddRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var key = SessionGroupKey.Workspace(root);
            if (key is null || !seen.Add(key)) return;
            scopes.Add((key, SessionGroupKey.LabelFor(root), root));
        }

        foreach (var summary in archived) AddRoot(summary.WorkspaceRoot);
        foreach (var root in Enumerable.Reverse(_chat.Workspaces)) AddRoot(root);
        return scopes;
    }

    private void OpenArchivedScopeMenu()
    {
        if (_chat is null) return;
        if (_archivedScopeMenu is { IsOpen: true } open)
        {
            open.Hide();
            return;
        }

        var archived = _chat.ArchivedConversations
            .Where(summary => summary.SpawnedBy is null)
            .ToArray();
        var scopes = ArchivedWorkspaceScopes(archived);

        var menu = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            VerticalOffset = 4,
        };

        var allItem = new MenuItem
        {
            Header = MenuRow.Build(null, HubStrings.Get("ArchivedScopeAll"), _archivedScopeKey is null, minWidth: 164),
        };
        allItem.Click += (_, _) => SelectArchivedScope(null);
        menu.Items.Add(allItem);

        if (scopes.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var (key, label, root) in scopes)
            {
                var item = new MenuItem
                {
                    Header = MenuRow.Build("Hub.Icon.Folder", label,
                        string.Equals(_archivedScopeKey, key, StringComparison.Ordinal), minWidth: 164, iconSize: 13),
                };
                ToolTip.SetTip(item, root);
                item.Click += (_, _) => SelectArchivedScope(key);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        var chatsItem = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Assistant", HubStrings.Get("GroupChats"),
                string.Equals(_archivedScopeKey, SessionGroupKey.Recent, StringComparison.Ordinal),
                minWidth: 164, iconSize: 13),
        };
        chatsItem.Click += (_, _) => SelectArchivedScope(SessionGroupKey.Recent);
        menu.Items.Add(chatsItem);

        _archivedScopeMenu = menu;
        menu.ShowAt(ArchivedScopeButton);
    }

    private void SelectArchivedScope(string? scopeKey)
    {
        _archivedScopeKey = scopeKey;
        RebuildArchivedSessions();
    }

    private void SyncArchivedScopeButton(List<(string Key, string Label, string Root)> scopes)
    {
        if (_archivedScopeKey is not null
            && _archivedScopeKey != SessionGroupKey.Recent
            && scopes.All(scope => !string.Equals(scope.Key, _archivedScopeKey, StringComparison.Ordinal)))
        {
            _archivedScopeKey = null;
        }

        if (_archivedScopeKey is null)
        {
            ArchivedScopeIcon.IsVisible = false;
            ArchivedScopeLabel.Text = HubStrings.Get("ArchivedScopeAll");
            ToolTip.SetTip(ArchivedScopeButton, null);
            return;
        }

        if (_archivedScopeKey == SessionGroupKey.Recent)
        {
            ArchivedScopeIcon.Data = ResourceGeometry("Hub.Icon.Assistant");
            ArchivedScopeIcon.IsVisible = true;
            ArchivedScopeLabel.Text = HubStrings.Get("GroupChats");
            ToolTip.SetTip(ArchivedScopeButton, null);
            return;
        }

        var selected = scopes.First(scope => string.Equals(scope.Key, _archivedScopeKey, StringComparison.Ordinal));
        ArchivedScopeIcon.Data = ResourceGeometry("Hub.Icon.Folder");
        ArchivedScopeIcon.IsVisible = true;
        ArchivedScopeLabel.Text = selected.Label;
        ToolTip.SetTip(ArchivedScopeButton, selected.Root);
    }

    private static Geometry? ResourceGeometry(string key)
        => Application.Current?.TryGetResource(key, null, out var value) == true ? value as Geometry : null;

    private void RebuildArchivedSessions()
    {
        if (_chat is null) return;

        ArchivedSearchBox.PlaceholderText = HubStrings.Get("SearchArchivedSessions");

        var all = _chat.ArchivedConversations
            .Where(summary => summary.SpawnedBy is null)
            .ToArray();
        var scopes = ArchivedWorkspaceScopes(all);
        SyncArchivedScopeButton(scopes);

        var query = (ArchivedSearchBox.Text ?? "").Trim();
        var filtered = query.Length > 0 || _archivedScopeKey is not null;
        // Show global "Restore all" only when unfiltered so it can never restore sessions hidden by search or scope.
        RestoreAllArchivedButton.IsVisible = all.Length > 0 && !filtered;

        var visible = all.Where(summary => MatchesArchivedScope(summary) && MatchesArchivedQuery(summary, query)).ToArray();

        if (visible.Length == 0)
        {
            _archivedRows = [];
            _archivedLayoutPendingForCheck = true;
            ArchivedSessionList.ItemsSource = _archivedRows;
            ArchivedEmptyLine.Text = HubStrings.Get(filtered
                ? "NoMatchingArchivedSessions"
                : "NoArchivedSessions");
            ArchivedEmptyHost.IsVisible = true;
            ArchivedEmptyCard.IsVisible = true;
            ArchivedScroll.IsVisible = false;
            return;
        }

        ArchivedEmptyHost.IsVisible = false;
        ArchivedEmptyCard.IsVisible = false;
        ArchivedScroll.IsVisible = true;
        var rows = visible.Select(summary => new ArchivedSessionRow(summary)).ToList();
        _archivedRows = rows;
        _archivedLayoutPendingForCheck = true;
        ArchivedSessionList.ItemsSource = rows;
    }

    private bool MatchesArchivedScope(ConversationSummary summary)
    {
        if (_archivedScopeKey is null) return true;
        if (_archivedScopeKey == SessionGroupKey.Recent) return string.IsNullOrWhiteSpace(summary.WorkspaceRoot);
        return string.Equals(SessionGroupKey.Workspace(summary.WorkspaceRoot), _archivedScopeKey, StringComparison.Ordinal);
    }

    private static bool MatchesArchivedQuery(ConversationSummary summary, string query)
    {
        if (query.Length == 0) return true;
        if (summary.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return true;
        if (summary.WorkspaceRoot is { Length: > 0 } root
            && SessionGroupKey.LabelFor(root).Contains(query, StringComparison.CurrentCultureIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private Border BuildArchivedSessionRow(ConversationSummary summary)
    {
        var title = summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation");
        var row = new Border
        {
            Tag = summary.Id,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.Surface"));
        row.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
        };

        var textStack = new StackPanel { Spacing = 2 };
        var titleBlock = new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleBlock.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
        textStack.Children.Add(titleBlock);

        if (summary.WorkspaceRoot is { Length: > 0 } root)
        {
            var workspaceLine = new TextBlock
            {
                Text = SessionGroupKey.LabelFor(root),
                FontSize = 11,
                Classes = { "muted" },
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTip.SetTip(workspaceLine, root);
            textStack.Children.Add(workspaceLine);
        }

        var openButton = new Button
        {
            Tag = ArchivedRowAction.Open,
            Content = textStack,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 0),
            Margin = new Thickness(0),
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(openButton, HubStrings.Get("OpenArchivedSessionTip"));
        openButton.Click += (_, _) =>
        {
            if (_openConversation is not null) _openConversation(summary.Id);
            else _chat.TryOpenConversation(summary.Id);
        };
        grid.Children.Add(openButton);

        var restoreButton = new Button
        {
            Tag = ArchivedRowAction.Restore,
            Classes = { "compact", "quiet" },
            Content = HubStrings.Get("RestoreSessionShort"),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(restoreButton, HubStrings.Get("RestoreConversation"));
        restoreButton.Click += (_, _) => _chat.SetArchived(summary.Id, false);
        Grid.SetColumn(restoreButton, 1);
        grid.Children.Add(restoreButton);

        Func<MenuFlyout> buildMenu = () => BuildArchivedSessionMenu(summary);
        var moreButton = new Button
        {
            Tag = buildMenu,
            Classes = { "compact", "quiet" },
            Content = HubActionIcon.More(),
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(moreButton, HubStrings.Get("ConversationActions"));
        moreButton.Click += (_, _) => buildMenu().ShowAt(moreButton);
        Grid.SetColumn(moreButton, 2);
        grid.Children.Add(moreButton);

        row.Child = grid;
        return row;
    }

    private MenuFlyout BuildArchivedSessionMenu(ConversationSummary summary)
    {
        var menu = new MenuFlyout();

        var copyId = new MenuItem { Header = HubStrings.Get("CopyConversationId") };
        copyId.Click += (_, _) => _ = CopyArchivedTextAsync(summary.Id, "ConversationIdCopied");
        menu.Items.Add(copyId);

        var copyDeepLink = new MenuItem { Header = HubStrings.Get("CopyConversationDeepLink") };
        copyDeepLink.Click += (_, _) => _ = CopyArchivedTextAsync(
            $"axmolhub://sessions/{Uri.EscapeDataString(summary.Id)}", "ConversationDeepLinkCopied");
        menu.Items.Add(copyDeepLink);

        var copyPath = new MenuItem { Header = HubStrings.Get("CopyConversationFilePath") };
        copyPath.Click += (_, _) => _ = CopyArchivedTextAsync(
            _chat.SessionFilePath(summary.Id), "ConversationFilePathCopied");
        menu.Items.Add(copyPath);

        var delete = new MenuItem { Header = HubStrings.Get("DeleteConversation") };
        delete.Click += async (_, _) => await ConfirmDeleteArchivedAsync(summary);
        menu.Items.Add(delete);

        return menu;
    }

    private async Task CopyArchivedTextAsync(string text, string copiedMessageKey)
    {
        try
        {
            if (TestArchivedClipboardWriter is { } writer)
            {
                await writer(text);
            }
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var item = new DataTransferItem();
                item.Set(DataFormat.Text, text);
                var data = new DataTransfer();
                data.Add(item);
                await clipboard.SetDataAsync(data);
            }
            else return;

            if (TopLevel.GetTopLevel(this) is MainWindow window)
            {
                window.ShowFeedback(UserFeedback.Success(HubStrings.Get(copiedMessageKey), copiedMessageKey));
            }
        }
        catch (Exception)
        {
            // Clipboard failures in locked or headless environments should not interrupt the settings surface.
        }
    }

    private async Task ConfirmDeleteArchivedAsync(ConversationSummary summary)
    {
        if (_chat is null) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        var title = summary.Title.Length > 0 ? summary.Title : HubStrings.Get("NewConversation");
        var useRecycleBin = await DeleteConfirmation.ShowAsync(owner, HubStrings.Get("DeleteConversation"),
            title, null, HubStrings.Get("DeleteConversationPrompt"));
        if (useRecycleBin is null) return;
        try { await _chat.DeleteConversationAsync(summary.Id, useRecycleBin.Value); }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(owner, HubStrings.Get("DeleteConversation"),
                string.Format(HubStrings.Get("DeleteFailed"), ex.Message));
        }
    }
}
