using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.X11;
using Velopack;

namespace AxmolHub;

internal static class Program
{
    // Held for the process lifetime: disposing the registration restores the default SIGHUP action.
    private static PosixSignalRegistration? _hangup;

    // Avalonia's startup code must complete before AppMain; the entry point itself is STA.
    // Difference from the WPF version: the official template is natively a [STAThread] Main,
    // so we don't need to change App.xaml from ApplicationDefinition to Page and set
    // StartupObject by hand the way WPF does.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [AxmolHub.Agent.Acp.AcpWorkspaceMcp.RelayOption, var pipeName])
        {
            Environment.ExitCode = AxmolHub.Agent.Acp.AcpWorkspaceMcp.RelayAsync(pipeName).GetAwaiter().GetResult();
            return;
        }

        if (OperatingSystem.IsLinux() && args is [LinuxNotificationHelper.Option, ..])
        {
            Environment.ExitCode = LinuxNotificationHelper.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        // Velopack launches this process with --veloapp-* flags for install/update/uninstall
        // hook callbacks; we must handle and exit before any UI initialization, otherwise the
        // main window pops up during installation.
        // Put it first (even before the encoding setup): this path must have no side effects.
        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
        {
            velopack.OnAfterInstallFastCallback(_ =>
            {
                DeepLinkProtocolRegistration.RegisterWindowsAfterInstall();
                WindowsMuiCache.ClearForCurrentInstall();
            });
            velopack.OnBeforeUninstallFastCallback(_ => DeepLinkProtocolRegistration.UnregisterWindowsOnUninstall());
        }
        velopack.Run();
        SystemAttentionService.SetWindowsAppUserModelId();
        // The macOS notification delegate has to exist before the application finishes launching: a click that
        // started this process delivers its response right after, and an unset delegate drops that click.
        MacUserNotifications.Prepare();

        // Verification-mode reports go to stdout and contain Chinese. Without UTF-8 they are
        // garbled on Windows (hit on the very first P5 self-check run: the assertion results
        // were entirely unreadable, i.e. no evidence).
        // A WinExe launched by double-clicking has no console, so setting the encoding throws
        // IOException here and must be swallowed — losing readable logs is a pity, but failing to
        // start is a real fault.
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch (IOException)
        {
        }

        // Same rule as the Velopack hook above: decide and leave before any UI exists. --check-secrets opens no
        // window on purpose, so a CI runner with no display server can still assert that its platform stores a
        // provider key — the one claim neither the Windows-only Checks project nor --verify-shell can reach.
        if (HubHostOptions.IsBuildApiIndex(args))
        {
            Environment.ExitCode = RunBuildApiIndex(HubHostOptions.BuildApiIndexArguments(args));
            return;
        }

        if (HubHostOptions.IsSecretsSelfTest(args))
        {
            Environment.ExitCode = SecretStoreSelfCheck.Run(HubHostOptions.SecretsScratchArgument(args));
            return;
        }

        // Same headless contract as --check-secrets, for the other thing only a real Linux session can prove:
        // that the desktop entry and the icon theme entries the shell reads to draw our logo are actually
        // written, and name the same identifier the window advertises.
        if (HubHostOptions.IsLinuxIntegrationSelfTest(args))
        {
            Environment.ExitCode = LinuxIntegrationSelfCheck.Run(HubHostOptions.LinuxIntegrationScratchArgument(args));
            return;
        }

        // Same headless contract, for the macOS notification channel: the ABI it pins (the global block layout,
        // the two delegate encodings, the presentation options) is invisible to the compiler, and a CI runner
        // has no desktop session to click a banner in. No authorization is requested and nothing is painted.
        if (HubHostOptions.IsMacNotificationSelfTest(args))
        {
            Environment.ExitCode = MacNotificationSelfCheck.Run();
            return;
        }

        // Same headless contract as --check-secrets, for the claim that no stub transport in this repository can
        // make: that a real address resolved, a real server answered, and page text came back through the body the
        // model calls. It sends one GET and writes nothing, which is why it may read the real settings file — the
        // outbound switch is part of what is being proven.
        if (HubHostOptions.IsWebFetchSelfTest(args))
        {
            Environment.ExitCode = WebFetchSelfCheck.Run(HubHostOptions.WebFetchArgument(args),
                HubHostOptions.Parse(args).PreferencesPath);
            return;
        }

        // Argument parsing must happen before AppBuilder: it decides which window to show.
        App.Options = HubHostOptions.Parse(args);
        if (!App.Options.IsAutomation && !App.Options.IsDrive)
        {
            App.Activations = DeepLinkActivationBroker.Start(HubHostOptions.ActivationArgument(args));
            if (App.Activations.IsSecondaryInstance)
            {
                App.Activations.Dispose();
                return;
            }
        }

        // A windowed app has no controlling terminal whose hangup it must answer, and decides its own lifetime.
        // Children stay in Hub's process group, and on macOS stopping and killing a child (the idle-timeout
        // process-tree kill) makes the kernel send SIGHUP to that whole group, Hub included: the app would vanish
        // without a crash log. Children reset signal dispositions on exec, so they still see SIGHUP themselves.
        if (!OperatingSystem.IsWindows())
            _hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);

        CrashLog.InstallProcessHandlers();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLog.Record("Program.Main", ex, isTerminating: true);
            throw;
        }
        finally
        {
            App.Activations?.Dispose();
        }
    }

    private static int RunBuildApiIndex(string[] arguments)
    {
        if (arguments.Length < 2)
        {
            Console.Error.WriteLine("Usage: AxmolHub --build-api-index <engineDir> <outputDir> [revision] [releaseTag]");
            return 1;
        }
        try
        {
            var revision = arguments.Length >= 3 && !string.IsNullOrWhiteSpace(arguments[2]) ? arguments[2] : null;
            var releaseTag = arguments.Length >= 4 && !string.IsNullOrWhiteSpace(arguments[3])
                ? arguments[3]
                : AxmolHub.Core.AxmolApiIndexPackage.DefaultReleaseTag;
            var result = AxmolHub.Core.AxmolApiIndexPackage.BuildOfficial(arguments[0], arguments[1], revision, releaseTag);
            Console.WriteLine($"Built official API index for Axmol {result.Entry.Version} ({result.Entry.CoreDirectory}/, rev={result.Entry.Revision ?? "none"}): {result.SymbolCount} symbols, {result.Entry.Size} bytes, sha256={result.Entry.Sha256}");
            Console.WriteLine($"Archive: {result.ArchivePath}");
            Console.WriteLine($"Manifest: {result.ManifestPath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Build API index failed: {ex.Message}");
            return 1;
        }
    }

    // The visual designer also calls this method; do not delete.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // X11 only (ignored on Windows/macOS): Avalonia defaults the window class to the entry
            // assembly name, and the desktop-entry matching that serves the taskbar icon needs the
            // kebab identity instead. See LinuxDesktopIdentity.
            .With(new X11PlatformOptions { WmClass = LinuxDesktopIdentity.Id })
#if DEBUG
            .WithDeveloperTools()
#endif
            .LogToTrace();
}
