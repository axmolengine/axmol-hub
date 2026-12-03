using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Process-wide unhandled-exception recorder. Writes LF-normalized crash diagnostics under the active
/// logs directory (falling back to the user directory or system temp before startup finishes) without
/// swallowing fatal exceptions or interfering with handled WebView startup failures.
/// </summary>
internal static class CrashLog
{
    private static readonly object Gate = new();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static int _processInstalled;
    private static int _uiInstalled;
    private static string _logDirectory = Path.Combine(HubStorageLayout.UserDirectory, "logs");
    private static Action<string>? _sessionLog;

    internal static void InstallProcessHandlers()
    {
        if (Interlocked.Exchange(ref _processInstalled, 1) != 0)
            return;

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal static void InstallUiThreadHandler()
    {
        if (Interlocked.Exchange(ref _uiInstalled, 1) != 0)
            return;

        Dispatcher.UIThread.UnhandledException += OnUiThreadUnhandledException;
    }

    internal static void SetLogDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return;

        lock (Gate)
        {
            _logDirectory = directory;
        }
    }

    internal static void AttachSessionLog(Action<string>? writeLog)
    {
        lock (Gate)
        {
            _sessionLog = writeLog;
        }
    }

    internal static string? Record(string source, Exception? exception, bool isTerminating, string? fallbackDetails = null)
    {
        var details = exception?.ToString();
        if (string.IsNullOrWhiteSpace(details))
            details = string.IsNullOrWhiteSpace(fallbackDetails) ? "(no exception details)" : fallbackDetails;

        var now = DateTimeOffset.Now;
        var report = TextEol.ToLf(
            $"=== Axmol Hub Crash Report ===\n"
            + $"Timestamp: {now:O}\n"
            + $"Version: {HubReleaseInfo.DisplayVersion}\n"
            + $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\n"
            + $"Runtime: {RuntimeInformation.FrameworkDescription}\n"
            + $"ProcessId: {Environment.ProcessId}\n"
            + $"Source: {source}\n"
            + $"IsTerminating: {isTerminating}\n"
            + $"\n{details}\n");

        string? writtenPath = null;
        Action<string>? sessionLog;
        lock (Gate)
        {
            writtenPath = TryWriteReport(_logDirectory, now, report)
                          ?? TryWriteReport(Path.Combine(Path.GetTempPath(), "AxmolHub", "logs"), now, report);
            sessionLog = _sessionLog;
        }

        try
        {
            var summary = exception is not null
                ? $"Unhandled exception ({source}): {exception.GetType().Name}: {exception.Message}"
                : $"Unhandled exception ({source})";
            if (writtenPath is not null)
                summary += $" (crash log: {writtenPath})";
            Trace.TraceError(summary);
            sessionLog?.Invoke(summary);
        }
        catch
        {
            // Never throw from a crash handler.
        }

        return writtenPath;
    }

    private static string? TryWriteReport(string directory, DateTimeOffset timestamp, string report)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var fileName = $"crash-{timestamp.LocalDateTime:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log";
            var path = Path.Combine(directory, fileName);
            var prefix = File.Exists(path) ? "\n" : "";
            File.AppendAllText(path, prefix + report, Utf8NoBom);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static void OnAppDomainUnhandledException(object? sender, UnhandledExceptionEventArgs args)
        => Record("AppDomain.UnhandledException", args.ExceptionObject as Exception, args.IsTerminating,
            args.ExceptionObject?.ToString());

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
        => Record("TaskScheduler.UnobservedTaskException", args.Exception, isTerminating: false);

    private static void OnUiThreadUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs args)
    {
        if (args.Handled || WebViewInitialization.WillHandle(args.Exception))
            return;

        Record("Dispatcher.UIThread.UnhandledException", args.Exception, isTerminating: false);
    }
}
