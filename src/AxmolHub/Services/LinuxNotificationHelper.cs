using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace AxmolHub;

/// <summary>
/// Sends actionable GNOME notifications without associating them with Hub's running window. This runs in a
/// separate process because GNOME otherwise finds the window by the D-Bus sender's PID even without a hint.
/// </summary>
internal static class LinuxNotificationHelper
{
    internal const string Option = "--linux-notification-helper";
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";

    internal static ProcessStartInfo StartInfo(string title, string markupBody, string actionLabel)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("Could not determine the Hub executable path.");
        var start = new ProcessStartInfo(executable);
        if (System.IO.Path.GetFileName(executable) == "dotnet")
            start.ArgumentList.Add(typeof(LinuxNotificationHelper).Assembly.Location);
        start.ArgumentList.Add(Option);
        start.ArgumentList.Add(title);
        start.ArgumentList.Add(markupBody);
        start.ArgumentList.Add(actionLabel);
        return start;
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4 || DBusAddress.Session is not { } address) return 1;
        try
        {
            using var bus = new DBusConnection(address);
            var timeout = TimeSpan.FromSeconds(5);
            await bus.ConnectAsync().AsTask().WaitAsync(timeout).ConfigureAwait(false);
            // There is only one notification per helper. GNOME forwards both signals to this sender only.
            var action = new TaskCompletionSource<(uint Id, string? Key)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var invoked = await bus.WatchSignalAsync(Service, Path, Service, "ActionInvoked", ReadAction,
                notification => { if (notification.HasValue) action.TrySetResult(notification.Value); },
                ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            using var closed = await bus.WatchSignalAsync(Service, Path, Service, "NotificationClosed", ReadClosed,
                notification => { if (notification.HasValue) action.TrySetResult(notification.Value); },
                ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            var id = await bus.CallMethodAsync(Notify(bus, args[1], args[2], args[3]), ReadId)
                .WaitAsync(timeout).ConfigureAwait(false);
            var completed = await Task.WhenAny(action.Task, bus.DisconnectedAsync()).ConfigureAwait(false);
            if (completed != action.Task) return 1;
            var reply = await action.Task.ConfigureAwait(false);
            if (reply.Id == id && reply.Key == SystemAttentionService.LinuxActivationActionKey)
            {
                Console.WriteLine(reply.Key);
                try { await bus.CallMethodAsync(CloseNotification(bus, id)).WaitAsync(timeout).ConfigureAwait(false); }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static MessageBuffer Notify(DBusConnection bus, string title, string body, string actionLabel)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: "Notify",
            signature: "susssasa{sv}i");
        writer.WriteString("Axmol Hub");
        writer.WriteUInt32(0);
        writer.WriteString(LinuxDesktopIdentity.Id);
        writer.WriteString(title);
        writer.WriteString(body);
        writer.WriteArray(new[] { SystemAttentionService.LinuxActivationActionKey, actionLabel });
        var hints = writer.WriteDictionaryStart();
        writer.WriteDictionaryEnd(hints);
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    private static MessageBuffer CloseNotification(DBusConnection bus, uint id)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: "CloseNotification",
            signature: "u");
        writer.WriteUInt32(id);
        return writer.CreateMessage();
    }

    private static uint ReadId(Message message, object? _) => message.GetBodyReader().ReadUInt32();

    private static (uint Id, string? Key) ReadAction(Message message, object? _)
    {
        var reader = message.GetBodyReader();
        return (reader.ReadUInt32(), reader.ReadString());
    }

    private static (uint Id, string? Key) ReadClosed(Message message, object? state) => (ReadId(message, state), null);
}
