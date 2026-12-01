using System.Globalization;
using Avalonia.Controls;
using AxmolHub.Core;

namespace AxmolHub;

public sealed record CloneRepositoryRequest(string Url, string TargetDirectory, string FolderName);

public partial class CloneRepositoryView : UserControl
{
    private readonly Func<string, WorkspacePathVerdict?> _validateTarget = null!;
    private readonly Func<Task<string?>> _browseParent = null!;
    private readonly Action<CloneRepositoryRequest> _submit = null!;
    private readonly Action _close = null!;
    private CloneRepositoryRequest? _validRequest;
    private bool _browsing;

    public CloneRepositoryView() => InitializeComponent();

    public CloneRepositoryView(string defaultParentDirectory,
        Func<string, WorkspacePathVerdict?> validateTarget,
        Func<Task<string?>> browseParent,
        Action<CloneRepositoryRequest> submit,
        Action close)
    {
        InitializeComponent();
        _validateTarget = validateTarget;
        _browseParent = browseParent;
        _submit = submit;
        _close = close;

        ParentBox.Text = defaultParentDirectory;
        UrlBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Validate(showInvalidUrl: false); };
        ParentBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Validate(showInvalidUrl: false); };
        BrowseButton.Click += async (_, _) => await BrowseAsync();
        CloseButton.Click += (_, _) => _close();
        CancelButton.Click += (_, _) => _close();
        CloneButton.Click += (_, _) => Submit();
        Validate(showInvalidUrl: false);
    }

    internal event Action? LayoutChanged;

    internal double PreferredHeight => 266
        + (TargetPreview.IsVisible ? 26 : 0)
        + (ErrorLabel.IsVisible ? 52 : 0);

    internal void FocusInitialControl() => UrlBox.Focus();

    internal void Submit()
    {
        Validate(showInvalidUrl: true);
        if (_validRequest is not { } request) return;
        _close();
        _submit(request);
    }

    private async Task BrowseAsync()
    {
        if (_browsing) return;
        _browsing = true;
        try
        {
            if (await _browseParent() is { Length: > 0 } picked)
            {
                ParentBox.Text = picked;
                Validate(showInvalidUrl: false);
            }
        }
        finally { _browsing = false; }
    }

    private void Validate(bool showInvalidUrl)
    {
        _validRequest = null;
        var url = (UrlBox.Text ?? "").Trim();
        var parentText = (ParentBox.Text ?? "").Trim();
        var hadPreview = TargetPreview.IsVisible;
        var hadError = ErrorLabel.IsVisible;

        TargetPreview.IsVisible = false;
        ErrorLabel.IsVisible = false;

        if (url.Length == 0)
        {
            if (showInvalidUrl) ShowError(HubStrings.Get("WorkspaceCloneInvalidUrl"));
            Finish();
            return;
        }

        if (!GitRepository.TryParseCloneFolderName(url, out var folderName))
        {
            if (showInvalidUrl) ShowError(HubStrings.Get("WorkspaceCloneInvalidUrl"));
            Finish();
            return;
        }

        if (parentText.Length == 0 || !Path.IsPathRooted(parentText))
        {
            ShowError(HubStrings.Get("WorkspaceCloneInvalidParent"));
            Finish();
            return;
        }

        string target;
        try
        {
            target = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentText)), folderName);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowError(HubStrings.Get("WorkspaceCloneInvalidParent"));
            Finish();
            return;
        }

        TargetPreview.Text = "→ " + ShortenHome(target);
        ToolTip.SetTip(TargetPreview, target);
        TargetPreview.IsVisible = true;

        if (Directory.Exists(target) || File.Exists(target))
        {
            ShowError(string.Format(CultureInfo.CurrentCulture, HubStrings.Get("WorkspaceCloneTargetExists"), ShortenHome(target)));
            Finish();
            return;
        }

        if (_validateTarget(target) is { } verdict)
        {
            ShowError(MainWindow.WorkspaceRejectionMessage(verdict, target));
            Finish();
            return;
        }

        _validRequest = new CloneRepositoryRequest(url, target, folderName);
        Finish();

        void Finish()
        {
            CloneButton.IsEnabled = _validRequest is not null;
            if (TargetPreview.IsVisible != hadPreview || ErrorLabel.IsVisible != hadError)
                LayoutChanged?.Invoke();
        }
    }

    private void ShowError(string message)
    {
        ErrorLabel.Text = message;
        ErrorLabel.IsVisible = true;
    }

    private static string ShortenHome(string fullPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return fullPath;
        var relative = Path.GetRelativePath(home, fullPath);
        if (relative == ".") return "~";
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative)
            ? "~" + Path.DirectorySeparatorChar + relative
            : fullPath;
    }
}
