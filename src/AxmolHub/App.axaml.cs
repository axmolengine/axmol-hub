using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

public partial class App : Application
{
    /// <summary>Command line and host directory. Filled in by <see cref="Program.Main"/> before AppBuilder.</summary>
    internal static HubHostOptions Options { get; set; } = HubHostOptions.Parse([]);
    internal static DeepLinkActivationBroker? Activations { get; set; }
    private WindowsTrayIntegration? _trayIntegration;
    private NativeMenuItem? _aboutNativeMenuItem;
    private static bool _templateHandlersRegistered;

    public override void Initialize()
    {
        if (!_templateHandlersRegistered)
        {
            _templateHandlersRegistered = true;
            MenuItem.InputGestureProperty.Changed.AddClassHandler<MenuItem>(OnMenuItemInputGestureChanged);
            TemplatedControl.TemplateAppliedEvent.AddClassHandler<MenuItem>(OnMenuItemTemplateApplied);
            TemplatedControl.TemplateAppliedEvent.AddClassHandler<DataGrid>(OnDataGridTemplateApplied);
            Control.LoadedEvent.AddClassHandler<ProgressBar>(OnProgressBarLoaded);
        }
        AvaloniaXamlLoader.Load(this);
        if (NativeMenu.GetMenu(this) is { } appMenu)
        {
            _aboutNativeMenuItem = appMenu.Items.OfType<NativeMenuItem>().FirstOrDefault();
            appMenu.Opening += (_, _) => RefreshNativeMenuLanguage();
        }
    }

    /// <summary>Restarts Avalonia 12 Fluent's indeterminate <see cref="ProgressBar"/> keyframe animation when a
    /// bar is reattached to a visual tree (for example, reopening a reused <see cref="Popup"/> or switching back to
    /// a cached page). Detaching stops the animation without flipping <c>:indeterminate</c>, so leaving the
    /// property at <see langword="true"/> leaves the indicator frozen at offset 0. <see cref="AvaloniaObject.SetCurrentValue{T}"/>
    /// avoids overwriting any active binding.</summary>
    private static void OnProgressBarLoaded(ProgressBar bar, RoutedEventArgs e)
    {
        if (!bar.IsIndeterminate) return;
        bar.SetCurrentValue(ProgressBar.IsIndeterminateProperty, false);
        bar.SetCurrentValue(ProgressBar.IsIndeterminateProperty, true);
    }

    /// <summary>Keep DataGrid content out of the scrollbar tracks. Headers and rows must end at the same
    /// column so they measure star widths against the same viewport.</summary>
    private static void OnDataGridTemplateApplied(DataGrid grid, TemplateAppliedEventArgs e)
    {
        if (e.NameScope.Find<Control>("PART_RowsPresenter") is not { } rowsPresenter)
            return;

        rowsPresenter.ClipToBounds = true;
        Grid.SetRowSpan(rowsPresenter, 1);
        Grid.SetColumnSpan(rowsPresenter, 2);

        if (rowsPresenter.Parent is not Grid root)
            return;

        var rowsRow = Grid.GetRow(rowsPresenter);
        var rowsCol = Grid.GetColumn(rowsPresenter);

        if (e.NameScope.Find<ScrollBar>("PART_HorizontalScrollbar") is { } hScroll
            && FindDirectChild(hScroll, root) is { } hHost)
        {
            if (Grid.GetRow(hHost) == rowsRow)
            {
                if (root.RowDefinitions.Count <= rowsRow + 1)
                    root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(hHost, rowsRow + 1);
            }
            var rowSpan = Grid.GetRow(hHost) - rowsRow;
            if (rowSpan >= 1) Grid.SetRowSpan(rowsPresenter, rowSpan);
        }

        if (e.NameScope.Find<ScrollBar>("PART_VerticalScrollbar") is { } vScroll
            && FindDirectChild(vScroll, root) is { } vHost)
        {
            var trackColumn = Grid.GetColumn(vHost);
            var rowColumnSpan = trackColumn - rowsCol;
            if (rowColumnSpan >= 1) Grid.SetColumnSpan(rowsPresenter, rowColumnSpan);

            if (e.NameScope.Find<Control>("PART_ColumnHeadersPresenter") is { } headersPresenter
                && ReferenceEquals(headersPresenter.Parent, root))
            {
                var headerColumnSpan = trackColumn - Grid.GetColumn(headersPresenter);
                if (headerColumnSpan >= 1)
                {
                    Grid.SetColumnSpan(headersPresenter, headerColumnSpan);
                    headersPresenter.ClipToBounds = true;
                }
            }
        }
    }

    private static Control? FindDirectChild(Control descendant, Grid root)
    {
        Control current = descendant;
        while (current.Parent is Control parent && !ReferenceEquals(parent, root))
            current = parent;
        return ReferenceEquals(current.Parent, root) ? current : null;
    }

    /// <summary>Keep the has-gesture style class aligned with <see cref="MenuItem.InputGesture"/> so both custom
    /// and framework-owned menus (such as TextBox context flyouts) reserve a separate column and gap for shortcuts
    /// without requiring every caller to tag items manually.</summary>
    private static void OnMenuItemInputGestureChanged(MenuItem item, AvaloniaPropertyChangedEventArgs e)
        => item.Classes.Set("has-gesture", e.NewValue is not null);

    /// <summary>FluentTheme sets PART_ChevronPath's size/data and PART_Popup's border radius/padding as
    /// template LocalValues, which outrank Style setters; patch them once when each MenuItem template applies
    /// so submenus match primary menus and use Hub's compact rounded chevron.</summary>
    private static void OnMenuItemTemplateApplied(MenuItem item, TemplateAppliedEventArgs e)
    {
        item.Classes.Set("has-gesture", item.InputGesture is not null);

        if (e.NameScope.Find<Avalonia.Controls.Shapes.Path>("PART_ChevronPath") is { } chevron)
        {
            chevron.Width = 5.4;
            chevron.Height = 9;
            chevron.Stretch = Stretch.Uniform;
            if (Current?.TryFindResource("Hub.Icon.MenuChevron", out var raw) == true
                && raw is Geometry geometry)
            {
                chevron.Data = geometry;
            }
        }

        if (e.NameScope.Find<Popup>("PART_Popup") is { Child: Border popupBorder })
        {
            popupBorder.CornerRadius = new CornerRadius(10);
            popupBorder.Padding = new Thickness(4);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        CrashLog.InstallUiThreadHandler();
        try
        {
            HubAppIcon.ApplyMacDockIcon();
            Start(desktop);
        }
        catch (Exception ex)
        {
            CrashLog.Record("App.Startup", ex, isTerminating: true);
            // The main window can't be built on this path, so HubDialog must support a null owner
            // (the WPF version's MessageBox here is standalone too). See Views/HubDialog.axaml.
            // The title comes from the text table: hard-coding Chinese here would render blank on a
            // Linux machine without CJK fonts, and "startup failed" is exactly when the title matters
            // most. At this point HubStrings.Language is still the cold-start language, so the
            // English copy is available.
            _ = HubDialog.ShowAsync(null, HubStrings.Get("StartupFailed"), ex.ToString());
            desktop.Shutdown(1);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private const string AboutProductName = "Axmol Hub";

    internal static string AboutWebsite =>
        HubStrings.Language == HubTexts.ChineseLanguage
            ? "https://axmol.dev/zh/hub"
            : "https://axmol.dev/hub";

    internal static string UserGuideUrl =>
        HubStrings.Language == HubTexts.ChineseLanguage
            ? "https://axmol.dev/zh/hub/docs/"
            : "https://axmol.dev/hub/docs/";

    /// <summary>Refreshes the native application menu's About item after language changes (a
    /// <see cref="NativeMenuItem"/> is outside the visual tree so it cannot use <c>{DynamicResource}</c>).</summary>
    internal void RefreshNativeMenuLanguage()
    {
        if (_aboutNativeMenuItem is not null)
        {
            _aboutNativeMenuItem.Header = HubStrings.Get("AboutAppMenu");
        }
    }

    /// <summary>The application menu's About entry, clicked (see the <c>NativeMenu</c> in App.axaml).</summary>
    private void OnAboutMenuClick(object? sender, EventArgs e)
        => _ = ShowAboutAsync((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow);

    /// <summary>
    /// One place for this surface: both menu entries and <c>--verify-shell</c> come through here, so the
    /// check reads the same dialog a click opens rather than a re-enactment of it. A null owner is the platform's
    /// own arrangement (HubDialog degrades to a non-modal Show), which is also what lets the check drive it without
    /// blocking the suite.
    ///
    /// <para>The header shows the product name and assembly version on separate lines, followed by the one-sentence
    /// description and links (including third-party licenses and the EULA). The logo is the same 256 px icon the
    /// window wears, read once and kept: a box the user can open all day must not reload it on every open, and a
    /// missing icon file is an appearance problem rather than a reason for the dialog to fail.</para>
    /// </summary>
    internal static async Task<HubDialogResult> ShowAboutAsync(Window? owner)
    {
        var website = AboutWebsite;
        Func<Window?, Task>? followUp = null;
        var result = await HubDialog.ShowAsync(
            owner,
            HubStrings.Get("AboutTitle"),
            HubStrings.Get("AboutTagline"),
            buttons: HubDialogButtons.None,
            picture: AboutPicture(),
            heading: AboutProductName,
            subheading: string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                HubStrings.Get("AboutVersionFormat"),
                HubReleaseInfo.DisplayVersion),
            links:
            [
                new(website, website, HubStrings.Get("AboutWebsiteLabel")),
                new("Simdsoft Limited.", "https://simdsoft.com", HubStrings.Get("AboutCopyrightLabel")),
            ],
            footerLinks:
            [
                new(HubStrings.Get("AboutLicenseNotices"), OnClick: dialog => { followUp ??= LicenseWindow.ShowAsync; dialog.Close(); }),
                new(HubStrings.Get("AboutEula"), OnClick: dialog => { followUp ??= LicenseWindow.ShowEulaAsync; dialog.Close(); }),
            ],
            centerBody: true);

        // Open after About finishes closing so owner's modal state is restored cleanly first.
        if (followUp is not null) await followUp(owner);
        return result;
    }

    private static Bitmap? _aboutPicture;

    private static Bitmap? AboutPicture()
    {
        if (_aboutPicture is not null) return _aboutPicture;
        try
        {
            var path = HubAppIcon.FilePath(HubAppIcon.WindowIconSize);
            if (File.Exists(path)) _aboutPicture = new Bitmap(path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not load the Hub logo for the About box: {ex}");
        }

        return _aboutPicture;
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // Settings must be read before any window is constructed, because HubStrings.Apply must
        // first load the copy into the resource dictionary: DynamicResource resolves by key on
        // demand, so building the window first and loading after would leave a batch of labels
        // resolved to null — with no error, just blank. The WPF version uses the same order.
        var preferencesStore = new PreferencesStore(Options.PreferencesPath);
        var settingsExist = File.Exists(Options.PreferencesPath);
        var preferences = preferencesStore.Load();
        // Choose the default data location once. Authentication always uses the fixed user directory.
        // Explicit test/development profiles stay isolated; drive runs must not alter the real settings.
        if (!settingsExist && !Options.IsAutomation && !Options.IsDrive
            && Options.PreferencesPath == HubHostOptions.DefaultPreferencesPath)
        {
            preferences.UseHomeDataDirectory = HubStorageLayout.UseHomeDataForNewInstall(
                settingsExist, Directory.Exists(HubStorageLayout.LegacyDataRoot));
            preferencesStore.Save(preferences);
        }

        // Opt-in diagnostic recording of the bytes that actually leave on each model request. Set before any
        // client is built so the first request of the run is already covered. A relative name lands under the
        // data root, because a recording whose location depends on where the app happened to be started from is
        // a recording that cannot be found afterwards.
        if (Options.WireLogDirectory is { Length: > 0 } wireLog)
            Agent.WireLog.Directory = System.IO.Path.IsPathRooted(wireLog)
                ? wireLog
                : System.IO.Path.Combine(Options.ResolveDataRoot(preferences), wireLog);

        // Verification mode must be closed: assertions and reports contain concrete copy, so if it
        // followed the user's language setting, the same binary would pass on one machine and fail
        // on another. That's why verification mode forces Chinese from the start (the shell
        // self-check switches the language for real and back internally, and handles its own cleanup).
        //
        // ChineseLanguage must be written explicitly here — don't rely on the `new HubPreferences()`
        // default: that default is the "cold-start language", which was changed to English on
        // 2026-10-03 (see HubTexts.DefaultLanguage). Previously the two happened to both be Chinese,
        // so this constraint looked like "use the default" when it was actually two separate things.
        // Widened from "shell/ops self-check only" to every automation mode: the theme now comes
        // from the same settings file, and it changes what the assertions actually measure. The
        // gallery asserts "switching the variant really changes the background", which only holds
        // when the run starts from a known variant — on a machine whose system theme is light,
        // "follow system" would start the run in light and the same binary would fail there.
        // Pinning dark here is the same closure as pinning Chinese (and makes --smoke screenshots
        // comparable across machines).
        if (Options.IsAutomation)
        {
            preferences = new HubPreferences { Language = HubTexts.ChineseLanguage, Theme = HubTheme.Dark };
        }

        HubStrings.Apply(preferences.Language, this);

        // Theme before the first window, for the same reason as the copy: the variant decides which
        // side of every ThemeDictionaries token DynamicResource resolves to.
        ThemeService.Apply(preferences.Theme, this);

        // Seed the update service with the user's background-download preference before the startup
        // check runs, so a check that finds an update can start fetching it right away.
        UpdateService.Instance.AutoDownload = preferences.AutoDownloadUpdates;
        UpdateService.Instance.UpdateChannel = preferences.UpdateChannel;

        // P4's three self-check/verification modes each use a dedicated window; the product mode
        // opens the main window.
        if (Options.VerifyThemeReport is { } themeReport)
        {
            var gallery = new ControlGalleryWindow();
            desktop.MainWindow = gallery;
            gallery.RunThemeVerification(desktop, themeReport);
            return;
        }

        if (Options.VerifyFoundationReport is { } foundationReport)
        {
            var check = new FoundationCheckWindow();
            desktop.MainWindow = check;
            check.Run(desktop, foundationReport);
            return;
        }

        if (Options.VerifyShellReport is { } shellReport)
        {
            var check = new ShellCheckWindow();
            desktop.MainWindow = check;
            check.Run(desktop, shellReport);
            return;
        }

        if (Options.VerifyOpsReport is { } opsReport)
        {
            var check = new OpsCheckWindow();
            desktop.MainWindow = check;
            check.Run(desktop, opsReport, Options.VerifyOpsEngines);
            return;
        }

        if (Options.Gallery)
        {
            desktop.MainWindow = new ControlGalleryWindow();
            return;
        }

        // The three-tier data-root priority (command line > settings file > default) matches the
        // WPF version; see HubHostOptions.ResolveDataRoot.
        // The settings store and settings object are handed to the shell together: changing the
        // language in the settings page must be persisted back to the same store and object,
        // otherwise the preferences cached in the shell would diverge from disk.
        var dataRoot = Options.ResolveDataRoot(preferences);
        if (!Options.IsAutomation)
            CrashLog.SetLogDirectory(System.IO.Path.Combine(dataRoot, "logs"));
        var window = new MainWindow(dataRoot, preferencesStore, preferences,
            isolatedAuthForChecks: Options.IsAutomation || Options.DriveIsolatedAuth);
        CrashLog.AttachSessionLog(window.WriteLog);
        UpdateService.Instance.WriteLog = window.WriteLog;
        UpdateService.Instance.GetFailureLog = () => window.CurrentLog;
        desktop.MainWindow = window;
        desktop.Exit += (_, _) => window.StopSleep();
        desktop.Exit += (_, _) => window.StopTaskbarProgress();

        if (OperatingSystem.IsWindows() && !Options.IsAutomation)
        {
            _trayIntegration = WindowsTrayIntegration.Create(this, window);
            if (_trayIntegration is { } trayIntegration)
            {
                window.EnableTrayCloseBehavior();
                desktop.Exit += (_, _) =>
                {
                    trayIntegration.Dispose();
                    _trayIntegration = null;
                };
            }
        }

        // The macOS counterpart of the tray block above: the close button hides the window (see
        // MainWindow.ShouldHideOnCloseForCheck), and the Dock icon is the way back — AppKit's reopen event, which
        // arrives whether Hub was in the background or is still frontmost with nothing on screen (the state a close
        // leaves behind), plus the did-become-active notification for the Cmd-Tab half. Neither is what Avalonia
        // would provide: ActivationKind.Reopen never comes, because this version's
        // ClassicDesktopStyleApplicationLifetime does not implement IActivatableLifetime. See MacDockActivation; the
        // shell self-check raises both signals for real.
        //
        // The menu entry is the fallback for the one case AppKit leaves us nothing to answer for — no application
        // delegate at all — and is deliberately not installed otherwise: with the reopen hook in place a second
        // route to the same window would be chrome nobody needs.
        if (OperatingSystem.IsMacOS() && !Options.IsAutomation)
        {
            var dockClickAnswers = MacDockActivation.Install(
                window.RestoreFromActivation,
                uri => Activations?.ActivateUri(uri));
            desktop.Exit += (_, _) => MacDockActivation.Uninstall();
            if (!dockClickAnswers) MacApplicationMenu.Install(this, window.ActivateFromRequest);
        }

        if (!Options.IsAutomation)
        {
            try
            {
                DeepLinkProtocolRegistration.Register(window.WriteLog);
            }
            catch (Exception ex)
            {
                window.WriteLog("Deeplink protocol registration failed: " + ex);
            }

            window.Opened += (_, _) => Activations?.SetHandler(uri =>
                Dispatcher.UIThread.Post(() => _ = window.HandleActivationAsync(uri)),
                () => Dispatcher.UIThread.Post(window.ActivateFromRequest));
        }

        if (Options.TestSystemAttention)
            window.Opened += (_, _) => _ = window.RunSystemAttentionDiagnosticAsync();

        // Silent startup update check. Fire-and-forget: it must never block the window from coming
        // up, and its only visible effect is the sidebar's update button (fed by UpdateService.Changed)
        // — **no modal prompt**: an available update is a passive badge, and the actual fetch / restart
        // is a deliberate press on that button.
        // Automation / gallery / verification modes never phone home — a self-check binary checking
        // for updates would be a side effect nobody asked for and would fail on offline CI.
        if (!Options.IsAutomation && !Options.IsDrive)
        {
            window.Opened += async (_, _) => await UpdateService.Instance.CheckAsync();
        }

        // The three screenshot switches are mutually exclusive: --smoke exits right after one shot,
        // while --smoke-pages switches pages eight times in a row.
        // When both are passed, --smoke-pages wins (broader coverage) without an error.
        if (Options.DriveScriptPath is { } driveScript)
        {
            DriveRunner.Attach(window, desktop, driveScript);
        }
        else if (Options.SmokePagesDirectory is { } pagesDirectory)
        {
            PageShots.Attach(window, desktop, pagesDirectory);
        }
        else if (Options.SmokeImagePath is { } smokeImage)
        {
            SmokeRunner.Attach(window, desktop, smokeImage);
        }
    }
}
