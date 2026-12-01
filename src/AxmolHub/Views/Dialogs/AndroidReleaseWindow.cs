using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Android release (signing) settings. A port of WPF's <c>AndroidReleaseWindow.cs</c>.
///
/// Two constraints copied from the WPF version: the configuration is saved **per project** in
/// <c>.axmol-hub.android-release.json</c>; passwords stay **only in the current session** and are
/// never persisted — so they must be re-entered every time, deliberately.
/// </summary>
public sealed class AndroidReleaseWindow : Window
{
    public AndroidSigningPasswords? Passwords { get; private set; }

    private readonly TextBox _keystore;
    private readonly TextBox _storePassword;
    private readonly TextBox _keyPassword;
    private readonly Button _browse;
    private readonly Button _create;
    private readonly Button _save;
    private readonly CancellationTokenSource _stop = new();
    private readonly ProjectEntry _project;
    private readonly string _toolsRoot;
    private readonly ProcessRunner _runner;

    public AndroidReleaseWindow(ProjectEntry project, string toolsRoot, ProcessRunner runner, AndroidSigningPasswords? previous = null)
    {
        _project = project;
        _toolsRoot = toolsRoot;
        _runner = runner;

        Title = HubStrings.Get("AndroidReleaseSettingsTitle");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var chrome = new HubDialogChrome(this, "CloseWindow", () => Close(HubDialogResult.Cancel));

        var defaultAppId = File.Exists(Path.Combine(project.Path, ".axproj"))
            ? AndroidPackageService.PackageName(project)
            : "";
        var current = AndroidReleaseSettings.Load(project)
                      ?? new AndroidReleaseSettings { ApplicationId = defaultAppId, KeyAlias = "upload" };

        var panel = new StackPanel();

        TextBox Field(string title, string value)
        {
            panel.Children.Add(new TextBlock { Text = title });
            var field = new TextBox { Text = value, Margin = new Thickness(0, 5, 0, 10) };
            panel.Children.Add(field);
            return field;
        }

        var application = Field(HubStrings.Get("AndroidReleaseApplicationId"), current.ApplicationId);
        var code = Field(HubStrings.Get("AndroidReleaseVersionCode"), current.VersionCode.ToString());
        var version = Field(HubStrings.Get("AndroidReleaseVersionName"), current.VersionName);
        _keystore = Field(HubStrings.Get("AndroidReleaseKeystorePath"), current.KeystorePath);
        var alias = Field(HubStrings.Get("AndroidReleaseKeyAlias"), current.KeyAlias);

        panel.Children.Add(new TextBlock { Text = HubStrings.Get("AndroidReleaseKeystorePassword") });
        _storePassword = new TextBox { Text = previous?.StorePassword ?? "", PasswordChar = '•', Classes = { "password" }, Margin = new Thickness(0, 5, 0, 10) };
        panel.Children.Add(_storePassword);

        panel.Children.Add(new TextBlock { Text = HubStrings.Get("AndroidReleaseKeyPassword") });
        _keyPassword = new TextBox { Text = previous?.KeyPassword ?? "", PasswordChar = '•', Classes = { "password" }, Margin = new Thickness(0, 5, 0, 12) };
        panel.Children.Add(_keyPassword);

        panel.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("AndroidReleaseSettingsNote"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
        });

        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        _browse = new Button { Content = HubStrings.Get("AndroidReleaseChooseKeystore"), Classes = { "compact" }, Margin = new Thickness(0) };
        _browse.Click += async (_, _) =>
        {
            var result = await Pickers.PickFileAsync(this, Title!,
                [new FilePickerFileType(HubStrings.Get("AndroidReleaseKeystoreFileType")) { Patterns = ["*.jks", "*.keystore", "*.p12", "*.pfx"] }]);
            if (result.Outcome == PickOutcome.Picked)
            {
                _keystore.Text = result.Path!;
            }
        };

        _create = new Button { Content = HubStrings.Get("AndroidReleaseCreateKeystore"), Classes = { "compact" }, Margin = new Thickness(0) };
        _save = new Button { Content = HubStrings.Get("AndroidReleaseVerifyAndSave"), Classes = { "compact", "primary" }, Margin = new Thickness(0) };
        var cancel = new Button { Content = HubStrings.Get("Cancel"), IsCancel = true, Classes = { "compact" }, Margin = new Thickness(0) };

        AndroidReleaseSettings Read() => new()
        {
            ApplicationId = application.Text?.Trim() ?? "",
            VersionCode = int.TryParse(code.Text, out var number) ? number : 0,
            VersionName = version.Text?.Trim() ?? "",
            KeystorePath = _keystore.Text?.Trim() ?? "",
            KeyAlias = alias.Text?.Trim() ?? "",
        };

        AndroidSigningPasswords ReadPasswords() =>
            new(_storePassword.Text ?? "", (_keyPassword.Text ?? "").Length == 0 ? _storePassword.Text ?? "" : _keyPassword.Text ?? "");

        Closed += (_, _) => _stop.Cancel();

        async Task Verify(bool newKey)
        {
            try
            {
                if (newKey)
                {
                    var result = await Pickers.SaveFileAsync(this, Title!, "upload.jks",
                        [new FilePickerFileType("JKS keystore") { Patterns = ["*.jks"] }]);
                    if (result.Outcome != PickOutcome.Picked)
                    {
                        return;
                    }

                    _keystore.Text = result.Path!;
                }

                _create.IsEnabled = _save.IsEnabled = _browse.IsEnabled = false;
                var settings = Read();
                var passwords = ReadPasswords();
                var environment = new PlatformBuildService(_runner)
                    .CreateEnvironment(_toolsRoot, BuildTargets.Get("android-arm64"));
                foreach (var name in new[] { "HOME", "TEMP" })
                {
                    Directory.CreateDirectory(environment[name]);
                }

                var signing = new AndroidSigningService(_runner, _toolsRoot);
                if (newKey)
                {
                    await signing.CreateAsync(settings, passwords, environment, _stop.Token);
                }

                await signing.ValidateAsync(settings, passwords, environment, _stop.Token);

                if (newKey)
                {
                    await HubDialog.ShowAsync(this, Title!, HubStrings.Get("AndroidReleaseKeystoreCreated"));
                    return;
                }

                settings.Save(_project);
                Passwords = passwords;
                Close(HubDialogResult.Ok);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (IsVisible)
                {
                    await HubDialog.ShowAsync(this, Title!, ex.Message);
                }
            }
            finally
            {
                _create.IsEnabled = _save.IsEnabled = _browse.IsEnabled = true;
            }
        }

        _create.Click += async (_, _) => await Verify(true);
        _save.Click += async (_, _) => await Verify(false);
        cancel.Click += (_, _) => Close(HubDialogResult.Cancel);

        buttons.Children.Add(_browse);
        buttons.Children.Add(_create);
        buttons.Children.Add(_save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = chrome.Wrap(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }
}
