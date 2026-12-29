using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace AxmolHub;

/// <summary>
/// Shared single-line search input with a leading magnifier glyph and a trailing clear button.
/// Inherits from <see cref="TextBox"/> so focus, keyboard routing, automation names, and check
/// hooks behave identically to a plain text box.
/// </summary>
public class InlineSearchBox : TextBox
{
    public static readonly StyledProperty<string?> ClearToolTipProperty =
        AvaloniaProperty.Register<InlineSearchBox, string?>(nameof(ClearToolTip));

    private Button? _clearButton;

    public string? ClearToolTip
    {
        get => GetValue(ClearToolTipProperty);
        set => SetValue(ClearToolTipProperty, value);
    }

    public event EventHandler? Cleared;

    protected override Type StyleKeyOverride => typeof(InlineSearchBox);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        if (_clearButton is not null)
        {
            _clearButton.Click -= OnClearButtonClick;
        }

        base.OnApplyTemplate(e);
        _clearButton = e.NameScope.Find<Button>("PART_ClearButton");
        if (_clearButton is not null)
        {
            _clearButton.Click += OnClearButtonClick;
        }

        UpdateClearButtonVisibility();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            UpdateClearButtonVisibility();
        }
    }

    private void OnClearButtonClick(object? sender, RoutedEventArgs e)
    {
        Clear();
        Focus();
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateClearButtonVisibility()
    {
        if (_clearButton is not null)
        {
            _clearButton.IsVisible = !string.IsNullOrEmpty(Text);
        }
    }
}
