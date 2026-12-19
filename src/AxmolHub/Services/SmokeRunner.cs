using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace AxmolHub;

/// <summary>
/// <c>--smoke &lt;png&gt;</c>: renders the main window to PNG, then reports pass/fail via exit code.
/// The installation verification script relies on it to decide "can the self-contained build come
/// up" (installer/Test.ps1 step 3).
///
/// Two key differences from the WPF version:
/// 1. **WPF's <c>Window.ContentRendered</c> doesn't exist in Avalonia**, so the first-frame signal
///    has to be built by hand. Here Opened + Post(Loaded) lets layout and render finish first;
///    capturing too early yields a solid-color image.
/// 2. **An added "screenshot is non-blank" assertion**. The original only asserted "the process can
///    start and exit 0", and a blank window fully satisfies that — a fake green that passes lying
///    down. The criterion is FrameStats.IsBlank (Core).
/// </summary>
internal static class SmokeRunner
{
    public static void Attach(Window window, IClassicDesktopStyleApplicationLifetime lifetime, string imagePath)
    {
        SmokeCapture.RunOnOpened(
            window,
            lifetime,
            imagePath + ".evidence.txt",
            TimeSpan.FromSeconds(15),
            "FAIL  窗口在 15 秒内没有触发 Opened",
            () =>
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var stats = SmokeCapture.Capture(window, imagePath);
                // The one thing a still frame cannot show: whether the Win32 subclass that delivers Windows 11
                // Snap Layouts really went on. It can only be installed once the window is shown, so the smoke
                // run - which does show it - is the place to report it.
                if (window is MainWindow shell)
                {
                    Console.WriteLine("SNAPHOOK installed=" + shell.SnapHookInstalledForCheck);
                }

                return (
                    stats.IsBlank() ? 1 : 0,
                    (stats.IsBlank() ? "FAIL  " : "OK    ")
                    + $"smoke {stats.Width}x{stats.Height} distinct={stats.DistinctColors} variance={stats.LuminanceVariance:F2} -> {imagePath}");
            });
    }
}
