using Tmds.DBus.Protocol;

namespace AxmolHub;

/// <summary>Publishes approval counts from one session bus connection. Docks track the sender as well as the app ID.</summary>
internal sealed class LinuxLauncherBadge
{
    private const string UnityName = "com.canonical.Unity";
    private const string LauncherInterface = UnityName + ".LauncherEntry";
    private const string BusName = "org.freedesktop.DBus";

    private int _requestedCount;
    private int? _sentCount;
    private DBusConnection? _bus;
    private Task? _connect;
    private bool _closed;

    // Calls and continuations run on the window's dispatcher. Check the latest count again after connecting
    // so a pending connection never replays a badge the user has already resolved.
    internal async ValueTask<bool> SetCountAsync(int count)
    {
        if (_closed) return false;
        _requestedCount = count;
        if (_bus is null)
        {
            if (DBusAddress.Session is not { } address) return false;
            _bus = new DBusConnection(address);
        }
        var bus = _bus;
        try
        {
            await (_connect ??= bus.ConnectAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(2));
            if (_bus != bus || _requestedCount != count) return false;
            if (_sentCount == count) return true;
            if (!TrySend(bus, count))
            {
                DropConnection();
                return false;
            }
            _sentCount = count;
            return true;
        }
        catch
        {
            if (_bus != bus) return false;
            DropConnection();
            throw;
        }
    }

    internal void Close()
    {
        _closed = true;
        // The dock discards launcher state when the unique sender leaves the bus.
        DropConnection();
    }

    private void DropConnection()
    {
        var bus = _bus;
        _bus = null;
        _connect = null;
        _sentCount = null;
        bus?.Dispose();
    }

    // GNOME docks implementing LauncherEntry can fall back to counting attributed notifications at badge zero.
    internal static async Task<bool> DockCountsNotificationsAsync(CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':')
                .Contains("GNOME", StringComparer.OrdinalIgnoreCase) != true)
            return false;

        var bus = DBusConnection.Session;
        return await bus.CallMethodAsync(CreateNameHasOwnerCall(bus), static (message, _) => message.GetBodyReader().ReadBool())
            .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }

    private static MessageBuffer CreateNameHasOwnerCall(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: BusName, path: "/org/freedesktop/DBus",
            @interface: BusName, member: "NameHasOwner", signature: "s");
        writer.WriteString(UnityName);
        return writer.CreateMessage();
    }

    private static bool TrySend(DBusConnection bus, int count)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteSignalHeader(path: "/com/canonical/Unity/LauncherEntry/axmol_hub",
            @interface: LauncherInterface, member: "Update", signature: "sa{sv}");
        writer.WriteString("application://" + LinuxDesktopIdentity.DesktopFile);
        var properties = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("count");
        writer.WriteVariantInt64(count);
        writer.WriteDictionaryEntryStart();
        writer.WriteString("count-visible");
        writer.WriteVariantBool(count > 0);
        writer.WriteDictionaryEnd(properties);
        return bus.TrySendMessage(writer.CreateMessage());
    }
}
