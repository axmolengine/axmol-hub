using System.Runtime.InteropServices;

namespace AxmolHub.Core;

/// <summary>A compact description of the OS running Hub, using facts already available to .NET.</summary>
internal static class HostOsContext
{
    private const string Prefix = "Host OS: ";
    private const int BudgetUnits = 32 * ContextTrimmer.CharactersPerToken;
    private static readonly string PlatformName = BuildTargets.Host switch
    {
        "windows" => "Windows", "macos" => "macOS", "linux" => "Linux", _ => "Unknown",
    };
    private static string _line = Prefix + PlatformName;
    // The first Linux OSDescription lookup may read os-release inside the runtime, so do it off the UI thread.
    private static readonly Lazy<Task> Initialization = new(() => Task.Run(() => Volatile.Write(ref _line, ReadLine())));

    internal static void WarmUp() => _ = Initialization.Value;
    internal static string Line => Volatile.Read(ref _line);

    private static string ReadLine()
    {
        try
        {
            var version = Environment.OSVersion.Version;
            return PlatformName != "Linux" ? Format(PlatformName, version) : Format(PlatformName, version,
                RuntimeInformation.OSDescription, Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"),
                Environment.GetEnvironmentVariable("XDG_SESSION_DESKTOP"), Environment.GetEnvironmentVariable("KDE_SESSION_VERSION"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Security.SecurityException or PlatformNotSupportedException)
        {
            return Prefix + PlatformName;
        }
    }

    internal static string Format(string platform, Version version, string? description = null,
        string? currentDesktop = null, string? sessionDesktop = null, string? kdeVersion = null)
    {
        var line = Prefix + platform;
        var versionText = version.Major == 0 ? null : version.ToString(version.Revision > 0 ? 4 : version.Build >= 0 ? 3 : 2);
        if (platform != "Linux")
            return versionText is null ? line : line + (platform == "Windows" ? " NT " : " ") + versionText;

        var kernel = versionText is null ? "" : "; kernel " + versionText;
        // When os-release is missing, .NET returns a raw uname description (Linux <release> <build details>).
        // Do not send it. Only use a bounded distro label without paths, lines or other control characters.
        description = description?.Replace("GNU/Linux", "Linux", StringComparison.Ordinal);
        if (description is { Length: > 0 and <= 96 }
            && !(description.StartsWith("Linux ", StringComparison.Ordinal) && description.Length > 6 && char.IsAsciiDigit(description[6]))
            && description.All(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '+' or '(' or ')'))
        {
            var distro = Prefix + description;
            if (!description.Split(' ').Contains("Linux", StringComparer.OrdinalIgnoreCase)) distro += " (Linux)";
            if (Fits(distro + kernel)) line = distro;
        }

        var desktop = DesktopName(currentDesktop) ?? DesktopName(sessionDesktop);
        if (desktop == "KDE Plasma" && kdeVersion is "5" or "6" && Fits(line + "; KDE Plasma " + kdeVersion + kernel))
            desktop += " " + kdeVersion;
        if (desktop is not null && Fits(line + "; " + desktop + kernel)) line += "; " + desktop;
        return line + kernel;
    }

    // Reserve space for the two LF separators when inserted into the existing system message.
    private static bool Fits(string line) => TokenWeighing.Units(line) + 2 <= BudgetUnits;

    private static string? DesktopName(string? session)
    {
        if (session is not { Length: > 0 and <= 256 }) return null;
        foreach (var part in session.Split(':'))
        {
            var name = part.ToLowerInvariant() switch
            {
                "gnome" or "gnome-classic" => "GNOME",
                "kde" or "plasma" or "plasmawayland" => "KDE Plasma",
                "xfce" or "xfce4" => "Xfce",
                "cinnamon" or "x-cinnamon" => "Cinnamon",
                "mate" => "MATE",
                "lxqt" => "LXQt",
                _ => null,
            };
            if (name is not null) return name;
        }
        return null;
    }
}
