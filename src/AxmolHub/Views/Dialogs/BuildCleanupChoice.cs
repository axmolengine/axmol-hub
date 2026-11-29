using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

internal sealed class BuildCleanupChoice : StackPanel
{
    private readonly Func<BuildCleanup?> _resolve;
    private readonly CheckBox _check = new() { Name = "ClearBuildDirectories", Content = HubStrings.Get("CleanBeforeBuild") };
    private readonly TextBlock _paths = new() { MaxWidth = 520, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
    public BuildCleanup? Cleanup { get; private set; }
    public bool CanContinue => _check.IsChecked != true || Cleanup is not null;
    public event Action? Changed;

    public BuildCleanupChoice(Func<BuildCleanup?> resolve)
    {
        _resolve = resolve;
        Margin = new Thickness(0, 8, 0, 8);
        Children.Add(_check);
        Children.Add(_error);
        ToolTip.SetTip(_check, _paths);
        ToolTip.AddToolTipOpeningHandler(_check, (sender, e) =>
        {
            var scope = _check.IsChecked == true ? Cleanup : TryResolve(out _);
            e.Cancel = scope is null;
            if (scope is not null) _paths.Text = string.Join('\n', scope.Directories);
        });
        _check.IsCheckedChanged += (_, _) => Refresh();
    }

    public void Refresh()
    {
        ToolTip.SetIsOpen(_check, false);
        string? error = null;
        Cleanup = _check.IsChecked == true ? TryResolve(out error) : null;
        _error.Text = error;
        _error.IsVisible = error is not null;
        Changed?.Invoke();
    }

    private BuildCleanup? TryResolve(out string? error)
    {
        error = null;
        try
        {
            return _resolve();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return null;
        }
    }
}
