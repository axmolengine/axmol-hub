using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using static AxmolHub.ShellCheckSupport;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed partial class ShellDecisionsChecks
{
    /// <summary>Exercise the two contracts replacing the old single-file overlay checks, using real control
    /// events and persistent buffers. Rendered fixtures accompany the geometry assertions without a screen grab.</summary>
    private static async Task<(bool Documents, bool Layout, bool Commands)> CheckWorkspaceDocumentsAsync(MainWindow shell, string root)
    {
        var view = shell.WorkspaceViewForCheck!;
        // The host repository ignores tmp/. Give this isolated workspace its own Git view so browser fixtures
        // are visible under the same ignore policy as a real project, without changing the host's rules.
        if (CommandShells.Resolve("git") is { } git)
            await new ProcessRunner(_ => { }).RunAsync(git, ["init", "--quiet"], root);
        var folder = Path.Combine(root, "browser-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "buffer.cs");
        File.WriteAllText(path, "namespace Fixture;\n");
        var scope = new WorkspaceToolScope(root, new WorkspaceGuards(null, []), null, "workspace-check", [], null, null);
        var scopeFor = () => scope;
        var originalContent = shell.WorkspaceDocumentContentForCheck!;
        var original = Path.Combine(root, "src/main.cpp");
        var error = CodeFileWindow.ShowEditor(shell, path, scopeFor);
        var editor = shell.WorkspaceDocumentContentForCheck as CodeEditorView;
        if (error is not null || editor is null) return (false, false, false);
        editor.EditorForCheck.Text += "// Saved through text menu\n";
        var menu = editor.EditorForCheck.ContextMenu!;
        var saveItem = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "save"));
        saveItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var commands = !editor.IsDirty && File.ReadAllText(path) == editor.EditorForCheck.Text
            && ReferenceEquals(view.SelectedContentForCheck, editor);
        File.WriteAllText(path, "// Reloaded through text menu\n");
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "reload"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        commands &= !editor.IsDirty && editor.EditorForCheck.Text == File.ReadAllText(path)
            && ReferenceEquals(view.SelectedContentForCheck, editor);
        var tabMenu = view.TabMenuForCheck(path)!;
        commands &= menu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "reveal"))
            && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "revealInExplorerView"))
            && tabMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "reveal"))
            && tabMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "revealInExplorerView"))
            && !tabMenu.Items.OfType<MenuItem>().Any(item => item.Tag is "save" or "reload");
        editor.EditorForCheck.Document.Insert(editor.EditorForCheck.Document.TextLength, "// Unsaved fixture\n");
        var buffer = editor.EditorForCheck.Text;
        var tabs = true;
        var initialWidth = shell.InspectorWidthForCheck;
        foreach (var width in new[] { 360.0, 300.0, 480.0, 700.0, 360.0 })
        {
            shell.DragInspectorForCheck(shell.InspectorWidthForCheck - width);
            shell.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            tabs &= view.TabLayoutForCheck(shell);
        }
        view.SelectOverflowForCheck("repo");
        shell.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        tabs &= view.SelectedContentForCheck is InspectorPanel panel && panel.ExplorerToggleAlignedForCheck
            && view.TabLayoutForCheck(shell);
        view.OpenTool("plan");
        tabs &= !shell.InspectorPaneForCheck!.ExplorerToggleVisibleForCheck;
        view.SelectExisting(path);
        shell.SetInspectorWidthForCheck(initialWidth);
        view.ShowFiles();
        await view.TreeForCheck.RefreshAsync();
        shell.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var tree = view.TreeForCheck;
        var folderMenuTags = tree.OpenContextMenuForCheck(folder).Items.OfType<MenuItem>().Select(item => item.Tag as string).ToHashSet();
        var fileMenuTags = tree.OpenContextMenuForCheck(path).Items.OfType<MenuItem>().Select(item => item.Tag as string).ToHashSet();
        var rootMenuTags = tree.OpenContextMenuForCheck(null).Items.OfType<MenuItem>().Select(item => item.Tag as string).ToHashSet();
        commands &= folderMenuTags.IsSupersetOf(["newFile", "newFolder", "reveal", "openInTerminal", "copyPath", "copyRelativePath", "rename", "delete", "refresh"])
            && fileMenuTags.IsSupersetOf(["addToChat", "reveal", "copyPath", "copyRelativePath", "rename", "delete"])
            && rootMenuTags.IsSupersetOf(["newFile", "newFolder", "reveal", "openInTerminal", "copyPath", "refresh", "collapseAll"]);

        // Exercise inline New File (validation error + commit), New Folder (Escape cancel), and Rename (stem selection + dirty buffer retention).
        var createdInlinePath = Path.Combine(folder, "inline-created.txt");
        tree.OpenContextMenuForCheck(folder).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "newFile"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var newFileInput = tree.InlineEditInputForCheck;
        commands &= newFileInput is not null;
        if (newFileInput is not null)
        {
            newFileInput.Text = "../escape.txt";
            newFileInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.None });
            commands &= tree.HasActiveInlineEdit && tree.InlineEditErrorForCheck?.IsVisible == true;
            newFileInput.Text = "inline-created.txt";
            newFileInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.None });
            await WaitUntilAsync(() => !tree.HasActiveInlineEdit && File.Exists(createdInlinePath)
                && tree.HasRowForCheck(createdInlinePath) && view.SelectedTitleForCheck == "inline-created.txt");
            commands &= File.Exists(createdInlinePath) && view.SelectedTitleForCheck == "inline-created.txt";
            view.CloseSelected(discard: true);
            view.SelectExisting(path);
            // Creating a file in narrow drawer mode opens the file and dismisses the drawer; reopen it for subsequent explorer checks.
            view.ShowFiles();
            await tree.RefreshAsync();
            shell.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        tree.OpenContextMenuForCheck(folder).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "newFolder"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var newFolderInput = tree.InlineEditInputForCheck;
        commands &= newFolderInput is not null && tree.HasActiveInlineEdit;
        newFolderInput?.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, KeyModifiers = KeyModifiers.None });
        commands &= !tree.HasActiveInlineEdit;

        var renamedPath = Path.Combine(folder, "buffer-renamed.cs");
        tree.OpenContextMenuForCheck(path).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "rename"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var renameInput = tree.InlineEditInputForCheck;
        commands &= renameInput is not null && renameInput.SelectionStart == 0 && renameInput.SelectionEnd == "buffer".Length;
        if (renameInput is not null)
        {
            renameInput.Text = "buffer-renamed.cs";
            renameInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.None });
            await WaitUntilAsync(() => !tree.HasActiveInlineEdit && File.Exists(renamedPath)
                && tree.HasRowForCheck(renamedPath) && view.SelectedTitleForCheck == "buffer-renamed.cs");
        }
        commands &= File.Exists(renamedPath) && view.SelectedTitleForCheck == "buffer-renamed.cs"
            && ReferenceEquals(view.SelectedContentForCheck, editor)
            && editor.IsDirty && editor.EditorForCheck.Text == buffer && editor.EditorForCheck.CanUndo;

        tree.OpenContextMenuForCheck(renamedPath).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "rename"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var restoreInput = tree.InlineEditInputForCheck;
        commands &= restoreInput is not null;
        if (restoreInput is not null)
        {
            restoreInput.Text = "buffer.cs";
            restoreInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.None });
            await WaitUntilAsync(() => !tree.HasActiveInlineEdit && File.Exists(path)
                && tree.HasRowForCheck(path) && view.SelectedTitleForCheck == "buffer.cs");
        }
        commands &= view.SelectedTitleForCheck == "buffer.cs" && File.Exists(path);
        tree.FilterForCheck.Text = "buffer";
        var expanded = tree.ExpandedForCheck.ToArray();
        tree.CloseButtonForCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var closed = !view.TreeVisibleForCheck && editor.IsDirty && ReferenceEquals(view.SelectedContentForCheck, editor);
        view.SelectExisting(original);
        CodeFileWindow.ShowEditor(shell, path, scopeFor);
        var respectedClose = !view.TreeVisibleForCheck && ReferenceEquals(view.SelectedContentForCheck, editor);
        view.FolderForCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await tree.RefreshAsync();
        var restoredState = view.TreeVisibleForCheck && tree.FilterForCheck.Text == "buffer"
            && tree.SelectedForCheck == path && expanded.All(tree.ExpandedForCheck.Contains);
        view.ShowFiles();
        var idempotentEntry = view.TreeVisibleForCheck;
        var before = tree.EntryCountForCheck;
        File.WriteAllText(Path.Combine(folder, "added.cs"), "// Added fixture\n");
        await WaitUntilAsync(() => tree.EntryCountForCheck != before);
        var dynamic = tree.EntryCountForCheck > before;
        var drawer = view.DrawerForCheck;
        SaveWorkspaceRender(shell, root, "workspace-drawer.png");
        tree.CloseButtonForCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.ClickInspectorExpandToggleForCheck();
        shell.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        view.ShowFiles();
        shell.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var wide = !view.DrawerForCheck && shell.InspectorExpandedForCheck && view.TreeVisibleForCheck;
        // Escape in an expanded inspector cancels the active inline edit first instead of collapsing the pane.
        tree.OpenContextMenuForCheck(null).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "newFile"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var expandedEditStarted = tree.HasActiveInlineEdit;
        shell.PressInspectorKeyForCheck(Key.Escape);
        commands &= expandedEditStarted && !tree.HasActiveInlineEdit && shell.InspectorExpandedForCheck;
        tabs &= view.TabLayoutForCheck(shell);
        SaveWorkspaceRender(shell, root, "workspace-expanded.png");
        tree.CloseButtonForCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.UpdateLayout();
        var fills = view.SelectedContentForCheck!.Bounds.Width >= view.Bounds.Width - 2;
        shell.ClickInspectorExpandToggleForCheck();
        shell.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var restoredLayout = !shell.InspectorExpandedForCheck && ReferenceEquals(view.SelectedContentForCheck, editor)
            && editor.EditorForCheck.Text == buffer && editor.IsDirty;
        // A context switch cannot bind a document to another root or throw away its document and undo stack.
        var alternateRoot = Path.Combine(root, "other-workspace");
        Directory.CreateDirectory(alternateRoot);
        var originalConversation = shell.Chat.ActiveConversation!;
        // Exercise the same activation entry point used by macOS open -a and executable editor launches.
        await shell.HandleActivationAsync(new Uri(alternateRoot + Path.DirectorySeparatorChar).AbsoluteUri);
        var switched = shell.Chat.ActiveWorkspaceRoot == alternateRoot;
        var alternateConversation = shell.Chat.ActiveConversation!;
        Directory.CreateDirectory(Path.Combine(root, "proj.android"));
        var project = new ProjectEntry { Path = root, Platform = "android-arm64" };
        var previousEditor = shell.Workspace.State.CodeEditor;
        shell.Workspace.State.CodeEditor = new CodeEditor(CodeEditors.BuiltInId, "");
        try
        {
            await shell.Workspace.OpenEditorAsync(requested: project);
        }
        finally
        {
            shell.Workspace.State.CodeEditor = previousEditor;
        }
        var reopened = shell.Chat.ActiveWorkspaceRoot == root && project.LastOpened is not null;
        var conversationCount = shell.Chat.Conversations.Count;
        await shell.HandleActivationAsync(HubHostOptions.ActivationArgument([root])!);
        reopened &= shell.Chat.Conversations.Count == conversationCount
            && HubHostOptions.ActivationArgument(["--data-root", alternateRoot]) is null;
        var retained = switched && reopened && ReferenceEquals(view.SelectedContentForCheck, editor)
            && editor.EditorForCheck.Text == buffer && editor.IsDirty && editor.EditorForCheck.CanUndo
            && view.TreeVisibleForCheck && shell.Chat.ActiveConversation?.Id == originalConversation.Id
            && shell.Chat.WorkspaceRootFor(alternateConversation.Id) == alternateRoot
            && alternateConversation.Messages.Count == 0;
        Console.WriteLine($"workspace switch: opened={switched}/{reopened}, same={ReferenceEquals(view.SelectedContentForCheck, editor)}, text={editor.EditorForCheck.Text == buffer}, dirty={editor.IsDirty}, undo={editor.EditorForCheck.CanUndo}, tree={view.TreeVisibleForCheck}, session={shell.Chat.ActiveConversation?.Id == originalConversation.Id}, root={shell.Chat.WorkspaceRootFor(alternateConversation.Id) == alternateRoot}, messages={alternateConversation.Messages.Count}");
        File.WriteAllText(path, "// External conflicting change\n");
        var conflict = !editor.Save() && editor.IsDirty && editor.EditorForCheck.Text == buffer;
        view.CloseSelected(discard: true);
        view.ShowFiles();
        view.CloseToolForCheck("plan");
        view.CloseToolForCheck("repo");
        view.SelectExisting(original);
        view.CloseSelected(discard: true);
        shell.UpdateLayout();
        var independent = view.TreeVisibleForCheck && !view.DocumentSelectedForCheck;
        SaveWorkspaceRender(shell, root, "workspace-empty-tree.png");
        tree.CloseButtonForCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SaveWorkspaceRender(shell, root, "workspace-empty.png");
        var empty = !view.TreeVisibleForCheck && view.SelectedContentForCheck is StackPanel;
        // Restore the caller's original fixture, so subsequent shell geometry checks retain their preconditions.
        shell.ShowWorkspaceDocument(original, "src/main.cpp", originalContent);
        view.OpenTool("plan");
        view.OpenTool("repo");
        view.SelectExisting(original);
        Console.WriteLine($"workspace documents: close={closed}, respected={respectedClose}, state={restoredState}, entry={idempotentEntry}, dynamic={dynamic}, retained={retained}, conflict={conflict}");
        Console.WriteLine($"workspace layout: tabs={tabs}, drawer={drawer}, wide={wide}, fills={fills}, restored={restoredLayout}, independent={independent}, empty={empty}");
        return (closed && respectedClose && restoredState && idempotentEntry && dynamic && retained && conflict,
            tabs && drawer && wide && fills && restoredLayout && independent && empty, commands);
    }

    private static void SaveWorkspaceRender(MainWindow shell, string root, string name)
    {
        shell.UpdateLayout();
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)shell.Bounds.Width, (int)shell.Bounds.Height));
        bitmap.Render(shell);
        using var stream = File.Create(Path.Combine(root, name));
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
    }
}
