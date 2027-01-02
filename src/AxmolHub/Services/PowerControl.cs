using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using AxmolHub.Core;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;
using static AxmolHub.MacObjcInterop;

namespace AxmolHub;

/// <summary>One idle-sleep assertion per window. All transitions, including Windows execution state,
/// stay on the UI thread. On macOS also keep the display awake for interactive work.</summary>
internal sealed class PowerControl(Func<ValueTask<Action>> acquire, Func<Task> suspend, Action<Exception> report) : IDisposable
{
    private bool _requested, _disposed;
    private Action? _release;
    internal bool IsKeepingAwake => _requested && _release is not null;
    internal event Action? Acquired;
    internal Task PendingAcquisition { get; private set; } = Task.CompletedTask;

    internal static PowerControl Create(Action<Exception> report) => App.Options.IsAutomation || App.Options.IsDrive
        ? new(() => ValueTask.FromResult<Action>(() => { }), () => Task.CompletedTask, report)
        : new(AcquireAsync, SuspendAsync, report);

    internal void KeepAwake(bool needed)
    {
        if (_disposed || _requested == needed) return;
        _requested = needed;
        if (PendingAcquisition.IsCompleted) PendingAcquisition = ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        try
        {
            if (_requested && _release is null) _release = await acquire();
            // A late reply must follow the latest request, including cancellation and window close.
            if (!_requested)
            {
                _release?.Invoke();
                _release = null;
            }
        }
        catch (Exception ex) { if (!_disposed) report(ex); return; }
        if (IsKeepingAwake) Acquired?.Invoke();
    }

    internal Task SleepAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_release is not null) throw new InvalidOperationException("Power assertion still pending.");
        return suspend();
    }

    public void Dispose()
    {
        KeepAwake(false);
        _disposed = true;
    }

    private const string Reason = "Axmol Hub tasks and AI sessions";

    private static async ValueTask<Action> AcquireAsync()
    {
        if (OperatingSystem.IsMacOS())
        {
            var idleSystemSleepDisabled = (nint)1 << 20;
            var idleDisplaySleepDisabled = (nint)1 << 40;
            var options = idleSystemSleepDisabled | idleDisplaySleepDisabled;
            var info = Send(Class("NSProcessInfo"), Sel("processInfo"));
            var activity = Send(info, Sel("beginActivityWithOptions:reason:"), options, AutoreleasedNSString(Reason));
            if (activity == 0) throw new InvalidOperationException("NSProcessInfo.beginActivity failed.");
            Send(activity, Sel("retain"));
            return () =>
            {
                SendVoid(info, Sel("endActivity:"), activity);
                SendVoid(activity, Sel("release"));
            };
        }
        if (OperatingSystem.IsWindows())
        {
            const uint continuous = 0x80000000, systemRequired = 1;
            SetExecutionState(continuous | systemRequired);
            return () => SetExecutionState(continuous);
        }
        if (OperatingSystem.IsLinux())
        {
            var fd = await DBusConnection.System.CallMethodAsync(LogindCall(inhibit: true),
                static (message, _) => message.GetBodyReader().ReadHandle<SafeFileHandle>());
            var desktop = await InhibitDesktopIdleAsync();
            return () => { fd.Dispose(); desktop?.Dispose(); };
        }
        throw new PlatformNotSupportedException();
    }

    // Some desktops implement their own idle timer independently of logind. A private bus
    // connection scopes the portal request to this lease, even on timeout or process exit.
    private static async Task<DBusConnection?> InhibitDesktopIdleAsync()
    {
        if (DBusAddress.Session is not { } address) return null;
        var bus = new DBusConnection(address);
        try
        {
            var timeout = TimeSpan.FromSeconds(2);
            await bus.ConnectAsync().AsTask().WaitAsync(timeout);
            await bus.CallMethodAsync(DesktopIdleCall(bus)).WaitAsync(timeout);
            return bus;
        }
        catch (Exception ex)
        {
            bus.Dispose();
            System.Diagnostics.Trace.WriteLine($"Desktop idle inhibition unavailable; using logind: {ex.Message}");
            return null;
        }
    }

    private static MessageBuffer DesktopIdleCall(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: "org.freedesktop.portal.Desktop", path: "/org/freedesktop/portal/desktop",
            @interface: "org.freedesktop.portal.Inhibit", member: "Inhibit", signature: "sua{sv}");
        writer.WriteString("");
        writer.WriteUInt32(8); // Idle only: do not inhibit explicit suspend.
        var options = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("reason");
        writer.WriteVariant(VariantValue.String(Reason));
        writer.WriteDictionaryEnd(options);
        return writer.CreateMessage();
    }

    private static async Task SuspendAsync()
    {
        if (OperatingSystem.IsMacOS())
        {
            var result = await new ProcessRunner(_ => { }).RunAsync("/usr/bin/pmset", ["sleepnow"], "/",
                environment: new Dictionary<string, string>());
            if (result.ExitCode != 0) throw new InvalidOperationException($"pmset ({result.ExitCode}): {(result.Error + result.Output).Trim()}");
        }
        else if (OperatingSystem.IsWindows()) SuspendWindows();
        else if (OperatingSystem.IsLinux()) await DBusConnection.System.CallMethodAsync(LogindCall(inhibit: false));
        else throw new PlatformNotSupportedException();
    }

    private static MessageBuffer LogindCall(bool inhibit)
    {
        using var writer = DBusConnection.System.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: "org.freedesktop.login1", path: "/org/freedesktop/login1",
            @interface: "org.freedesktop.login1.Manager", member: inhibit ? "Inhibit" : "Suspend", signature: inhibit ? "ssss" : "b");
        if (inhibit)
        {
            writer.WriteString("idle");
            writer.WriteString("Axmol Hub");
            writer.WriteString(Reason);
            writer.WriteString("block");
        }
        else writer.WriteBool(false); // No interactive authorization.
        return writer.CreateMessage();
    }

    private static void SetExecutionState(uint flags)
    {
        if (SetThreadExecutionState(flags) == 0) throw new InvalidOperationException("SetThreadExecutionState failed.");
    }

    [SupportedOSPlatform("windows")]
    private static void SuspendWindows()
    {
        // Enable only a privilege already assigned to this token, and restore its original state.
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustPrivileges);
        var token = identity.AccessToken;
        if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var id)) throw new Win32Exception();
        var requested = new TokenPrivileges { Count = 1, Id = id, Attributes = 2 };
        var size = Marshal.SizeOf<TokenPrivileges>();
        if (!AdjustTokenPrivileges(token, false, ref requested, size, out var previous, out _) || Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception();
        try
        {
            if (SetSuspendState(0, 0, 0) == 0) throw new Win32Exception();
        }
        finally
        {
            if (previous.Count != 0 && !AdjustTokenPrivileges(token, false, ref previous, size, out _, out _))
                throw new Win32Exception();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges { internal uint Count; internal long Id; internal uint Attributes; }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern byte SetSuspendState(byte hibernate, byte force, byte disableWakeEvents);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long id);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, ref TokenPrivileges privileges,
        int size, out TokenPrivileges previous, out int length);
}
