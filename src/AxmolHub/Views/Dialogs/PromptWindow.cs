using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace AxmolHub;

/// <summary>
/// A one-field prompt: a title, a single text box, optional inline validation, and OK/Cancel. Built in code like the
/// other dialogs.
///
/// It exists as a general dialog rather than an inline editor inside list/tree rows because rows are rebuilt on every
/// refresh — an inline <c>TextBox</c> would be thrown away mid-edit the moment a watcher or state update repainted.
/// A modal window is not rebuilt, so the text the user is typing survives.
/// </summary>
public sealed class PromptWindow : Window
{
    private readonly TextBox _input;
    private readonly TextBlock _error;

    public string Value => (_input.Text ?? "").Trim();

    private PromptWindow(
        string title,
        string initialValue,
        string? placeholder,
        string? primaryCaption,
        Func<string, string?>? validate,
        bool selectStem)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var chrome = new HubDialogChrome(this, "CloseWindow", () => Close(HubDialogResult.Cancel));

        _input = new TextBox { Text = initialValue };
        if (placeholder is { Length: > 0 }) _input.PlaceholderText = placeholder;

        _error = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        _error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.DangerText"));
        _input.TextChanged += (_, _) =>
        {
            if (_error.IsVisible)
            {
                _error.Text = "";
                _error.IsVisible = false;
            }
        };

        // The title is the caption bar's now, so the body is the field (plus validation hint when needed):
        // the dialog says its title once — Window.Title — which is the same rule the header's caption follows.
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(_input);
        body.Children.Add(_error);

        void Confirm()
        {
            if (validate?.Invoke(Value) is { Length: > 0 } message)
            {
                _error.Text = message;
                _error.IsVisible = true;
                _input.Focus();
                return;
            }
            Close(HubDialogResult.Ok);
        }

        var (footer, _, _) = HubDialogChrome.Footer(
            string.IsNullOrEmpty(primaryCaption) ? HubStrings.Get("Save") : primaryCaption,
            HubStrings.Get("Cancel"),
            Confirm,
            () => Close(HubDialogResult.Cancel));
        Content = chrome.Wrap(body, footer);

        Opened += (_, _) =>
        {
            _input.Focus();
            if (selectStem && initialValue.Length > 0)
            {
                var dot = initialValue.LastIndexOf('.');
                if (dot > 0)
                {
                    _input.SelectionStart = 0;
                    _input.SelectionEnd = dot;
                    return;
                }
            }
            _input.SelectAll();
        };
    }

    /// <summary>Shows the prompt. Returns the trimmed text on confirmation, or <c>null</c> on cancel. An empty string
    /// is returned as-is when no <paramref name="validate"/> predicate is supplied.</summary>
    public static async Task<string?> ShowAsync(
        Window? owner,
        string title,
        string initialValue = "",
        string? placeholder = null,
        string? primaryCaption = null,
        Func<string, string?>? validate = null,
        bool selectStem = false)
    {
        var dialog = new PromptWindow(title, initialValue, placeholder, primaryCaption, validate, selectStem);
        var result = owner is null
            ? await dialog.ShowDialog<HubDialogResult>(null!)
            : await dialog.ShowDialog<HubDialogResult>(owner);
        return result == HubDialogResult.Ok ? dialog.Value : null;
    }
}
