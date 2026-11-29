using System.Diagnostics;
using System.Threading.Channels;
using Tmds.DBus.Protocol;

namespace AxmolHub;

/// <summary>
/// Sends actionable Linux notifications without relying on notify-send's capability checks. A separate process
/// lets us omit attribution on docks that count notifications: GNOME can otherwise match the sender's PID.
/// </summary>
internal static class LinuxNotificationHelper
{
    internal const string Option = "--linux-notification-helper";
    // Do not register the default action: GNOME has invoked it on banner timeout, without a click.
    internal const string OpenActionKey = "axmolhub-open";
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";

    internal static ProcessStartInfo StartInfo(string title, string body, string actionLabel, string conversationId,
        bool attributeToApp)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("Could not determine the Hub executable path.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (System.IO.Path.GetFileName(executable) == "dotnet")
            start.ArgumentList.Add(typeof(LinuxNotificationHelper).Assembly.Location);
        start.ArgumentList.Add(Option);
        start.ArgumentList.Add(title);
        start.ArgumentList.Add(body);
        start.ArgumentList.Add(actionLabel);
        start.ArgumentList.Add(conversationId);
        start.ArgumentList.Add(attributeToApp ? LinuxDesktopIdentity.Id : "");
        return start;
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [Option, var title, var body, var actionLabel, var conversationId, var desktopEntry]
            || !SystemAttentionService.IsConversationId(conversationId) || DBusAddress.Session is not { } address)
            return 1;
        try
        {
            using var bus = new DBusConnection(address);
            var timeout = TimeSpan.FromSeconds(5);
            await bus.ConnectAsync().AsTask().WaitAsync(timeout).ConfigureAwait(false);
            var capabilities = await GetCapabilitiesAsync(bus, timeout).ConfigureAwait(false);
            var notificationBody = BuildBody(body, actionLabel, conversationId, capabilities);

            // Subscribe before Notify, but only accept signals for the returned ID. Some servers broadcast
            // signals for other notifications, and ours could be clicked before Notify's reply is processed.
            var signals = Channel.CreateUnbounded<(uint Id, string? Key)>();
            using var invoked = await bus.WatchSignalAsync(Service, Path, Service, "ActionInvoked", ReadAction,
                notification => { if (notification.HasValue) signals.Writer.TryWrite(notification.Value); },
                ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            using var closed = await bus.WatchSignalAsync(Service, Path, Service, "NotificationClosed", ReadClosed,
                notification => { if (notification.HasValue) signals.Writer.TryWrite(notification.Value); },
                ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(timeout).ConfigureAwait(false);
            var id = await bus.CallMethodAsync(Notify(bus, title, notificationBody, actionLabel, desktopEntry), ReadId)
                .WaitAsync(timeout).ConfigureAwait(false);
            var disconnected = bus.DisconnectedAsync();
            while (true)
            {
                var next = signals.Reader.ReadAsync().AsTask();
                if (await Task.WhenAny(next, disconnected).ConfigureAwait(false) != next) return 1;
                var reply = await next.ConfigureAwait(false);
                if (reply.Id != id) continue;
                if (reply.Key is null) return 0;
                if (reply.Key != OpenActionKey) continue;

                Console.WriteLine(OpenActionKey);
                try { await bus.CallMethodAsync(CloseNotification(bus, id)).WaitAsync(timeout).ConfigureAwait(false); }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
                return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<string[]> GetCapabilitiesAsync(DBusConnection bus, TimeSpan timeout)
    {
        try
        {
            return await bus.CallMethodAsync(Call(bus, "GetCapabilities"),
                    static (message, _) => message.GetBodyReader().ReadArrayOfString())
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or TimeoutException)
        {
            // Some GNOME sessions deny this probe but still accept Notify with a named action. Escape the
            // body for those servers, but never assume a hyperlink will be usable.
            return ["body-markup"];
        }
    }

    internal static string BuildBody(string body, string actionLabel, string conversationId,
        IReadOnlyCollection<string> capabilities)
    {
        if (!capabilities.Contains("body-markup")) return body;
        var text = EscapeMarkupText(body);
        if (!capabilities.Contains("body-hyperlinks")) return text;
        return text + $"\n<a href=\"axmolhub://sessions/{Uri.EscapeDataString(conversationId)}\">"
                    + EscapeMarkupText(actionLabel) + "</a>";
    }

    private static string EscapeMarkupText(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static MessageBuffer Notify(DBusConnection bus, string title, string body, string actionLabel,
        string desktopEntry)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: "Notify",
            signature: "susssasa{sv}i");
        writer.WriteString("Axmol Hub");
        writer.WriteUInt32(0);
        writer.WriteString(LinuxDesktopIdentity.Id);
        writer.WriteString(title);
        writer.WriteString(body);
        writer.WriteArray(new[] { OpenActionKey, actionLabel });
        var hints = writer.WriteDictionaryStart();
        if (desktopEntry.Length > 0)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString("desktop-entry");
            writer.WriteVariant(VariantValue.String(desktopEntry));
        }
        writer.WriteDictionaryEnd(hints);
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    private static MessageBuffer Call(DBusConnection bus, string member)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: member);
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
