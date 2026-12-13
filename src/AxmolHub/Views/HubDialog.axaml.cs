using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AxmolHub.Core;

namespace AxmolHub;

public enum HubDialogButtons
{
    Ok,
    OkCancel,
    YesNo,
    SaveDiscardCancel,
    None,
}

/// <summary>
/// Counterpart of WPF's MessageBoxResult. **Cancel must come first**: Avalonia's
/// <c>ShowDialog&lt;TResult&gt;</c> returns <c>default(T)</c> when the window is closed "without a
/// result" (clicking the title bar X), so if Ok were 0, closing the window would be read as
/// "clicked OK" — a real bug on the uninstall confirmation box.
/// </summary>
public enum HubDialogResult
{
    Cancel,
    Ok,
    Yes,
    No,
    Save,
    Discard,
}

public sealed record HubDialogLink(
    string Caption,
    string? Url = null,
    string? Label = null,
    Action<Window>? OnClick = null);

/// <summary>
/// The Avalonia replacement for WPF's <c>MessageBox.Show</c>. See Views/HubDialog.axaml for details.
/// </summary>
public partial class HubDialog : Window
{
    private TaskCompletionSource<HubDialogResult>? _standalone;
    private Button? _primaryButton;
    private bool _finished;

    public HubDialogResult Result { get; private set; } = HubDialogResult.Cancel;

    /// <summary>
    /// Where a link in this box is handed to. Replacing it is how <c>--verify-shell</c> proves the About box's
    /// repository link is wired without opening a browser on the machine running the check — the same shape as
    /// <see cref="ChatWorkspace.BrowserOpener"/>, and <see cref="UrlLauncher"/> itself is covered on its own (the
    /// Checks project, <c>--check-secrets</c>).
    /// </summary>
    internal static Func<string, bool> LinkOpener { get; set; } = UrlLauncher.TryOpen;

    public HubDialog()
    {
        InitializeComponent();

        // The bar this app draws, with one plate: closing a confirmation with the × is its Cancel answer, the
        // same answer Esc gives through the IsCancel button. That is the invariant the enum above is ordered for,
        // so the plate goes through Finish rather than Window.Close — a bare Close would still *read* as Cancel
        // today, and would stop reading as Cancel the moment a caller's default result changed.
        new HubDialogChrome(this, "CloseWindow", () => Finish(HubDialogResult.Cancel)).InstallXamlChrome(ChromeHost);
    }

    /// <summary>Replaces MessageBox.Show. Shows with no owner at all when there is none to be modal to — no main
    /// window yet (startup failure) or a main window nobody can see (close-to-background on macOS).</summary>
    public static Task<HubDialogResult> ShowAsync(
        Window? owner,
        string title,
        string message,
        HubDialogButtons buttons = HubDialogButtons.Ok,
        bool danger = false,
        Bitmap? picture = null,
        IReadOnlyList<HubDialogLink>? links = null,
        IReadOnlyList<HubDialogLink>? footerLinks = null,
        bool centerBody = false,
        Control? options = null,
        string? heading = null,
        string? subheading = null,
        string? primaryCaption = null)
    {
        var dialog = new HubDialog();

        // One write, two readers: Window.Title is what the OS's window list reads, and the drawn header's caption
        // is bound to it (see HubDialogChrome), so the title cannot be said twice and cannot go out of step.
        dialog.Title = title;
        if (!string.IsNullOrEmpty(heading))
        {
            dialog.DialogHeading.Text = heading;
            dialog.DialogHeading.IsVisible = true;
        }

        if (!string.IsNullOrEmpty(subheading))
        {
            dialog.DialogSubheading.Text = subheading;
            dialog.DialogSubheading.IsVisible = true;
        }

        dialog.DialogHeader.IsVisible = dialog.DialogHeading.IsVisible || dialog.DialogSubheading.IsVisible;
        dialog.DialogMessage.Text = message;
        dialog.DialogMessageScroll.IsVisible = !string.IsNullOrEmpty(message);
        dialog.DialogOptions.Content = options;
        dialog.DialogOptions.IsVisible = options is not null;
        dialog.SetPicture(picture);
        dialog.AddLinks(links);
        if (centerBody)
        {
            dialog.DialogPicture.HorizontalAlignment = HorizontalAlignment.Center;
            dialog.DialogHeading.TextAlignment = TextAlignment.Center;
            dialog.DialogSubheading.TextAlignment = TextAlignment.Center;
            dialog.DialogMessage.TextAlignment = TextAlignment.Center;
            dialog.DialogLinks.HorizontalAlignment = HorizontalAlignment.Stretch;
            foreach (var row in dialog.DialogLinks.Children)
                row.HorizontalAlignment = HorizontalAlignment.Center;
        }

        dialog.Build(buttons, danger, primaryCaption);
        if (footerLinks is { Count: > 0 })
        {
            dialog.DialogFooter.Content = dialog.CreateFooterLinks(footerLinks);
            dialog.DialogFooter.IsVisible = true;
        }

        // Modal needs an owner somebody can see. Two real paths reach this with none: the main window does not exist
        // yet (startup failure), and on macOS the close button hides it instead of ending the run
        // (MainWindow.ShouldHideOnCloseForCheck), which leaves the application menu's "About Axmol Hub…" clickable
        // with nothing on screen. Avalonia 12.1.3 answers the second with
        // InvalidOperationException("Cannot show window with non-visible owner") — raised inside a native menu
        // callback, so the click used to end the process rather than open a box. An owner nobody can see is treated
        // as no owner: nothing is modal to a window that is not there, and a box appearing on its own is also what a
        // Mac user expects from an application-menu About panel.
        if (owner is { IsVisible: true })
        {
            return dialog.ShowDialog<HubDialogResult>(owner);
        }

        // No owner on screen: a non-modal Show() and the result collected here. Closed without a result is Cancel.
        var completion = new TaskCompletionSource<HubDialogResult>();
        dialog._standalone = completion;
        dialog.Closed += (_, _) => completion.TrySetResult(dialog.Result);
        dialog.Show();
        return completion.Task;
    }

    /// <summary>
    /// Button copy goes through <see cref="HubStrings"/>. **These four words used to be hard-coded Chinese** —
    /// back then the UI was Chinese-first so the problem was invisible; on an English UI any dialog's buttons were still "取消/确定".
    /// The worse spot is `CjkFontNotice`'s "missing Chinese font" prompt: its only button, hard-coded in Chinese,
    /// would itself be a box on such a system, so the prompt can't close the loop.
    /// Order and semantics (which is primary / cancel) are **unchanged**: those are guarded by self-check assertions.
    /// </summary>
    /// <summary>
    /// Shows <paramref name="picture"/> above the text. A null picture leaves the row collapsed rather than
    /// blank: this box is also every confirmation and notice in the shell, and none of those has a logo.
    /// </summary>
    private void SetPicture(Bitmap? picture)
    {
        DialogPicture.Source = picture;
        DialogPicture.IsVisible = picture is not null;
    }

    /// <summary>
    /// Adds optional labeled links above the answers. Buttons provide focus, Enter/Space and the hand cursor.
    /// </summary>
    private void AddLinks(IReadOnlyList<HubDialogLink>? links)
    {
        if (links is null) return;

        foreach (var destination in links)
        {
            var name = DialogLinks.Children.Count == 0 ? "DialogLink" : "DialogLink" + (DialogLinks.Children.Count + 1);
            DialogLinks.Children.Add(CreateLinkRow(destination, name));
        }

        DialogLinks.IsVisible = DialogLinks.Children.Count > 0;
    }

    private Control CreateFooterLinks(IReadOnlyList<HubDialogLink> footerLinks)
    {
        if (footerLinks.Count == 1)
            return CreateLinkRow(footerLinks[0], "DialogFooterLink");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        for (var i = 0; i < footerLinks.Count; i++)
        {
            if (i > 0)
            {
                row.Children.Add(new TextBlock
                {
                    Text = "·",
                    Classes = { "muted" },
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            var name = i == 0 ? "DialogFooterLink" : "DialogFooterLink" + (i + 1);
            var linkRow = CreateLinkRow(footerLinks[i], name);
            // Keep multi-link footers compact so two legal links sit cleanly on one centered row within 460px.
            foreach (var child in linkRow.Children)
            {
                if (child is Button btn) btn.FontSize = 12.5;
            }

            row.Children.Add(linkRow);
        }

        return row;
    }

    private StackPanel CreateLinkRow(HubDialogLink destination, string name)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (destination.Label is { Length: > 0 } label)
            row.Children.Add(new TextBlock
            {
                Text = label,
                Classes = { "muted" },
                VerticalAlignment = VerticalAlignment.Center,
            });

        var link = new Button
        {
            Name = name,
            Content = destination.Caption,
            Classes = { "link" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        link.Click += (_, _) =>
        {
            if (destination.OnClick is { } onClick)
            {
                onClick(this);
                return;
            }

            if (destination.Url is { Length: > 0 } url)
            {
                _ = LinkOpener(url);
            }
        };
        row.Children.Add(link);
        return row;
    }

    internal void SetPrimaryCaption(string caption)
    {
        if (_primaryButton is not null)
        {
            _primaryButton.Content = caption;
        }
    }

    private void Build(HubDialogButtons buttons, bool danger, string? primaryCaption)
    {
        string Primary(string fallback) => string.IsNullOrEmpty(primaryCaption) ? fallback : primaryCaption;

        switch (buttons)
        {
            case HubDialogButtons.None:
                DialogButtons.IsVisible = false;
                // Informational dialogs have no IsCancel button to handle Escape.
                KeyDown += (_, e) =>
                {
                    if (e.Key != Key.Escape) return;
                    e.Handled = true;
                    Finish(HubDialogResult.Cancel);
                };
                break;

            case HubDialogButtons.OkCancel:
                Add(HubDialogResult.Cancel, HubStrings.Get("Cancel"), primary: false, cancel: true, danger: false);
                Add(HubDialogResult.Ok, Primary(HubStrings.Get("Ok")), primary: true, cancel: false, danger: danger);
                break;

            case HubDialogButtons.SaveDiscardCancel:
                Add(HubDialogResult.Cancel, HubStrings.Get("Cancel"), primary: false, cancel: true, danger: false);
                Add(HubDialogResult.Discard, HubStrings.Get("CodeDiscard"), primary: false, cancel: false, danger: true);
                Add(HubDialogResult.Save, Primary(HubStrings.Get("CodeSave")), primary: true, cancel: false, danger: false);
                break;

            case HubDialogButtons.YesNo:
                Add(HubDialogResult.No, HubStrings.Get("No"), primary: false, cancel: true, danger: false);
                Add(HubDialogResult.Yes, Primary(HubStrings.Get("Yes")), primary: true, cancel: false, danger: danger);
                break;

            default:
                Add(HubDialogResult.Ok, Primary(HubStrings.Get("Ok")), primary: true, cancel: false, danger: danger);
                break;
        }
    }

    private void Add(HubDialogResult result, string caption, bool primary, bool cancel, bool danger)
    {
        // IsDefault / IsCancel handle Enter and Esc, equivalent to WPF MessageBox's default-button and Esc behavior.
        var button = new Button
        {
            Content = caption,
            IsDefault = primary,
            IsCancel = cancel,
            Classes = { "compact" },
            Margin = new Thickness(0),
        };
        if (primary)
        {
            button.Classes.Add("primary");
            _primaryButton = button;
        }

        if (danger)
        {
            // Keep solid danger fill for the sole destructive confirmation key; when a safe primary action
            // shares the row (e.g. Save / Discard / Cancel), use the quieter destructive outline instead.
            button.Classes.Add(primary ? "danger" : "destructive");
        }

        button.Click += (_, _) => Finish(result);
        DialogButtons.Children.Add(button);
    }

    private void Finish(HubDialogResult result)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Result = result;

        if (_standalone is not null)
        {
            _standalone.TrySetResult(result);
            Close();
            return;
        }

        Close(result);
    }
}
