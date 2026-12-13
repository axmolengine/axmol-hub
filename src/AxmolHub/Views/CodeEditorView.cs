using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;
using AvaloniaEdit;

namespace AxmolHub;

/// <summary>A persistent single-file buffer. Tab/layout changes never recreate its document or undo stack.
/// Authorization and atomic replacement remain with the session-aware caller.</summary>
internal sealed class CodeEditorView : Grid
{
    internal const double DefaultWorkspaceFontSize = 12.5;

    private readonly TextEditor _editor;
    private string _path;
    private TextFileSnapshot _baseline;
    private readonly Func<string, TextFileSnapshot, string, TextReplaceResult> _save;
    private readonly Func<string, bool> _canRead;
    private readonly TextBlock _status;
    private readonly Window? _owner;
    private string? _lastObservedIdentity;
    private bool _saving;
    private bool _suppressCaretNotifications;
    private int _lastReportedLine = 1;
    private int _lastReportedColumn = 1;
    private int _goToRequestId;
    internal event Action? StateChanged;
    internal event Action<double>? ZoomRequested;
    internal event Action<string, int, int>? CaretPositionChanged;
    internal Action<string>? RevealInExplorerView { get; set; }
    internal Func<string, bool>? CanRevealInExplorerView { get; set; }

    internal CodeEditorView(string path, TextFileSnapshot baseline,
        Func<string, TextFileSnapshot, string, TextReplaceResult> save, bool writable, Window? owner,
        Func<string, bool>? canRead = null, bool isWorkspaceTab = false)
    {
        _path = Path.GetFullPath(path);
        _owner = owner;
        _baseline = baseline;
        _lastObservedIdentity = baseline.Identity;
        _save = save;
        _canRead = canRead ?? (_ => true);
        RowDefinitions = new RowDefinitions("*,Auto");
        _editor = CodeSurface.ForFile(path, TextEol.ToLf(baseline.Text), regularSyntaxWeight: isWorkspaceTab,
            pathFor: () => _path);
        _editor.IsReadOnly = !writable;
        _editor.ShowLineNumbers = true;
        _editor.Options.HighlightCurrentLine = true;
        _editor.TextArea.TextView.Bind(AvaloniaEdit.Rendering.TextView.CurrentLineBackgroundProperty,
            new DynamicResourceExtension("Hub.CodeCurrentLine"));
        _editor.TextArea.TextView.CurrentLineBorder = null;
        _editor.Name = "WorkspaceTextEditor";
        _editor.ContextMenu = CreateTextMenu();
        _editor.TextChanged += (_, _) => UpdateStatus();
        _editor.GotFocus += (_, _) => ObserveDisk();
        SyncLastReportedCaret();
        _editor.TextArea.Caret.PositionChanged += (_, _) => OnCaretPositionChanged();
        _editor.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (ZoomRequested is not { } zoom || e.KeyModifiers != KeyModifiers.Control) return;
            e.Handled = true;
            if (e.Delta.Y != 0)
                zoom(Math.Clamp(EditorFontSize + Math.Sign(e.Delta.Y) * 0.5, 9, 24));
        }, RoutingStrategies.Tunnel);
        _editor.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && _editor.SearchPanel.IsOpened)
            {
                _editor.SearchPanel.Close();
                e.Handled = true;
                return;
            }
            if (ZoomRequested is { } zoom && e.KeyModifiers == KeyModifiers.Control && e.Key is Key.D0 or Key.NumPad0)
            {
                zoom(DefaultWorkspaceFontSize);
                e.Handled = true;
                return;
            }
            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.S && e.KeyModifiers == modifier)
            {
                Save();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F && e.KeyModifiers == modifier)
            {
                OpenSearch(replace: false);
                e.Handled = true;
                return;
            }
            var replaceRequested = (e.Key == Key.H && e.KeyModifiers == modifier)
                || (OperatingSystem.IsMacOS() && e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Alt));
            if (replaceRequested)
            {
                OpenSearch(replace: !_editor.IsReadOnly);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _status = new TextBlock { Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        Children.Add(_editor);
        Grid.SetRow(_status, 1);
        Children.Add(_status);
        UpdateStatus();
    }

    internal void OpenSearch(bool replace = false)
    {
        var panel = _editor.SearchPanel;
        panel.IsReplaceMode = replace && !_editor.IsReadOnly;
        panel.Open();
        // Wait for the search box template and any context-menu focus restoration.
        Dispatcher.UIThread.Post(() =>
        {
            if (panel.IsOpened && panel.IsAttachedToVisualTree() && panel.IsEffectivelyVisible)
                panel.Reactivate();
        }, DispatcherPriority.Input);
    }

    internal bool CloseSearchIfOpen()
    {
        if (!_editor.SearchPanel.IsOpened) return false;
        _editor.SearchPanel.Close();
        return true;
    }

    internal double EditorFontSize
    {
        get => _editor.FontSize;
        set
        {
            var previousSize = _editor.FontSize;
            if (previousSize == value) return;

            var view = _editor.TextArea.TextView;
            if (!_editor.IsAttachedToVisualTree() || !_editor.IsEffectivelyVisible
                || view.FindAncestorOfType<ScrollViewer>() is not { } scroll || scroll.Offset == default)
            {
                _editor.FontSize = value;
                return;
            }

            // Keep the top document line in view, rather than the same pixel offset at a different font size.
            var offset = scroll.Offset;
            var line = view.GetDocumentLineByVisualTop(offset.Y).LineNumber;
            var withinLine = offset.Y - view.GetVisualTopByDocumentLine(line);
            var scale = value / previousSize;
            _editor.FontSize = value;
            _editor.UpdateLayout(); // Refresh the scroll extent before setting the new offset.
            scroll.Offset = new Vector(offset.X * scale, view.GetVisualTopByDocumentLine(line) + withinLine * scale);
        }
    }

    internal bool IsDirty => !string.Equals(_editor.Text, TextEol.ToLf(_baseline.Text), StringComparison.Ordinal);

    internal bool CanSave => IsDirty && !_editor.IsReadOnly && !_saving;

    private ContextMenu CreateTextMenu()
    {
        var menu = new ContextMenu();
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        MenuItem Add(string tag, string caption, Action action, KeyGesture? gesture = null)
        {
            var item = new MenuItem { Tag = tag, InputGesture = gesture };
            if (gesture is not null) item.Classes.Add("has-gesture");
            item.Bind(HeaderedSelectingItemsControl.HeaderProperty, new DynamicResourceExtension(caption));
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        var undo = Add("undo", "CodeUndo", () => _editor.Undo(), new KeyGesture(Key.Z, modifier));
        var redo = Add("redo", "CodeRedo", () => _editor.Redo(), OperatingSystem.IsMacOS()
            ? new KeyGesture(Key.Z, modifier | KeyModifiers.Shift) : new KeyGesture(Key.Y, modifier));
        menu.Items.Add(new Separator());
        var cut = Add("cut", "CutText", _editor.Cut, new KeyGesture(Key.X, modifier));
        var copy = Add("copy", "CopyMessage", _editor.Copy, new KeyGesture(Key.C, modifier));
        var paste = Add("paste", "PasteText", _editor.Paste, new KeyGesture(Key.V, modifier));
        var selectAll = Add("selectAll", "CodeSelectAll", _editor.SelectAll, new KeyGesture(Key.A, modifier));
        menu.Items.Add(new Separator());
        var find = Add("find", "CodeFind", () => OpenSearch(replace: false), new KeyGesture(Key.F, modifier));
        var replace = Add("replace", "CodeReplace", () => OpenSearch(replace: true), OperatingSystem.IsMacOS()
            ? new KeyGesture(Key.F, KeyModifiers.Meta | KeyModifiers.Alt) : new KeyGesture(Key.H, modifier));
        menu.Items.Add(new Separator());
        var save = Add("save", "CodeSave", () => Save(), new KeyGesture(Key.S, modifier));
        var reload = Add("reload", "CodeReload", () => _ = ReloadAsync());
        menu.Items.Add(new Separator());
        AddFileReveal(menu);
        var revealInExplorerView = Add("revealInExplorerView", "WorkspaceRevealInExplorerView", () => RevealInExplorerView?.Invoke(_path));
        menu.Opened += (_, _) =>
        {
            undo.IsEnabled = !_editor.IsReadOnly && _editor.CanUndo;
            redo.IsEnabled = !_editor.IsReadOnly && _editor.CanRedo;
            cut.IsEnabled = !_editor.TextArea.Selection.IsEmpty && _editor.CanCut;
            copy.IsEnabled = !_editor.TextArea.Selection.IsEmpty && _editor.CanCopy;
            paste.IsEnabled = !_editor.IsReadOnly && _editor.CanPaste;
            selectAll.IsEnabled = _editor.Document.TextLength > 0;
            find.IsEnabled = true;
            replace.IsVisible = !_editor.IsReadOnly;
            save.IsEnabled = CanSave;
            reload.IsEnabled = !_saving && _canRead(_path);
            revealInExplorerView.IsVisible = RevealInExplorerView is not null;
            revealInExplorerView.IsEnabled = RevealInExplorerView is not null && _canRead(_path) && (CanRevealInExplorerView?.Invoke(_path) ?? true);
        };
        return menu;
    }

    internal void AddFileReveal(ContextMenu menu)
        => FileRevealMenu.Add(menu, _owner, () => _canRead(_path) ? _path : null);

    internal void UpdatePath(string newPath)
    {
        _path = Path.GetFullPath(newPath);
        CodeSurface.RefreshSyntax(_editor, _path);
    }

    internal bool Save()
    {
        if (!IsDirty) return true;
        if (_saving || _editor.IsReadOnly) return false;
        _saving = true;
        try
        {
            var result = _save(_path, _baseline, _editor.Text);
            if (result.Verdict is TextReplaceVerdict.Written or TextReplaceVerdict.Unchanged)
            {
                var refreshed = TextFile.Read(_path, TextFile.MaxEditorBytes);
                if (refreshed.State == TextFileState.Text && TextEol.ToLf(refreshed.Text) == _editor.Text)
                {
                    _baseline = refreshed;
                    _lastObservedIdentity = refreshed.Identity;
                    UpdateStatus();
                    return true;
                }
                SetStatus(HubStrings.Get("CodeDiskConflict"));
            }
            else SetStatus(result.Verdict switch
            {
                TextReplaceVerdict.ChangedSince => HubStrings.Get("CodeDiskConflict"),
                TextReplaceVerdict.RefusedPath => HubStrings.Get("CodeWriteRefused"),
                _ => HubStrings.Get("CodeSaveFailed") + (result.Detail ?? result.Verdict.ToString()),
            });
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(HubStrings.Get("CodeSaveFailed") + ex.Message);
            return false;
        }
        finally { _saving = false; }
    }

    internal async Task ReloadAsync()
    {
        if (IsDirty && await HubDialog.ShowAsync(_owner, HubStrings.Get("CodeReload"),
                HubStrings.Get("CodeReloadConfirm"), HubDialogButtons.OkCancel, danger: true) != HubDialogResult.Ok) return;
        if (!_canRead(_path)) { SetStatus(HubStrings.Get("CodeUnreadable")); return; }
        var current = TextFile.Read(_path, TextFile.MaxEditorBytes);
        if (current.State != TextFileState.Text)
        {
            SetStatus(current.Detail ?? HubStrings.Get("CodeUnreadable"));
            return;
        }
        _baseline = current;
        _lastObservedIdentity = current.Identity;
        ReplaceTextWithoutCaretNavigation(TextEol.ToLf(current.Text));
        UpdateStatus();
    }

    private void ObserveDisk()
    {
        if (!_canRead(_path)) { SetStatus(HubStrings.Get("CodeUnreadable")); return; }
        var current = TextFile.Read(_path, TextFile.MaxEditorBytes);
        if (current.State != TextFileState.Text || current.Identity == _baseline.Identity
            || current.Identity == _lastObservedIdentity) return;
        _lastObservedIdentity = current.Identity;
        if (IsDirty) { SetStatus(HubStrings.Get("CodeDiskConflict")); return; }
        _baseline = current;
        ReplaceTextWithoutCaretNavigation(TextEol.ToLf(current.Text));
        UpdateStatus();
        SetStatus(HubStrings.Get("CodeDiskReloaded"));
    }

    private void ReplaceTextWithoutCaretNavigation(string text)
    {
        var previousSuppress = _suppressCaretNotifications;
        _suppressCaretNotifications = true;
        try
        {
            _editor.Text = text;
            SyncLastReportedCaret();
        }
        finally
        {
            _suppressCaretNotifications = previousSuppress;
        }
    }

    private void SyncLastReportedCaret()
    {
        var location = _editor.TextArea.Caret.Location;
        _lastReportedLine = Math.Max(1, location.Line);
        _lastReportedColumn = Math.Max(1, location.Column);
    }

    private void OnCaretPositionChanged()
    {
        if (_suppressCaretNotifications) return;
        var location = _editor.TextArea.Caret.Location;
        var line = Math.Max(1, location.Line);
        var column = Math.Max(1, location.Column);
        if (line == _lastReportedLine && column == _lastReportedColumn) return;
        _goToRequestId++;
        _lastReportedLine = line;
        _lastReportedColumn = column;
        CaretPositionChanged?.Invoke(_path, line, column);
    }

    internal (int Line, int Column) CurrentPosition
    {
        get
        {
            var location = _editor.TextArea.Caret.Location;
            return (Math.Max(1, location.Line), Math.Max(1, location.Column));
        }
    }

    private void UpdateStatus()
    {
        if (_status is null) return;
        SetStatus(_editor.IsReadOnly ? HubStrings.Get("CodeReadOnly") : "");
        StateChanged?.Invoke();
    }

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.IsVisible = !string.IsNullOrEmpty(text);
    }
    internal void GoToPosition(
        int? line,
        int? column,
        bool suppressNavigationEvent = false,
        bool deferBringIntoView = false)
    {
        if (line is not > 0) return;
        var lineNumber = Math.Min(line.Value, _editor.Document.LineCount);
        var documentLine = _editor.Document.GetLineByNumber(lineNumber);
        var columnOffset = Math.Clamp((column ?? 1) - 1, 0, documentLine.Length);
        var previousSuppress = _suppressCaretNotifications;
        if (suppressNavigationEvent) _suppressCaretNotifications = true;
        try
        {
            _editor.CaretOffset = documentLine.Offset + columnOffset;
            SyncLastReportedCaret();
        }
        finally
        {
            _suppressCaretNotifications = previousSuppress;
        }

        var requestId = ++_goToRequestId;
        if (deferBringIntoView)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (requestId != _goToRequestId || !_editor.IsEffectivelyVisible) return;
                _editor.TextArea.Caret.BringCaretToView();
                _editor.Focus();
            }, DispatcherPriority.Loaded);
        }
        else
        {
            _editor.TextArea.Caret.BringCaretToView();
            _editor.Focus();
        }
    }

    internal TextEditor EditorForCheck => _editor;
}
