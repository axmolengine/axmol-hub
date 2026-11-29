using System.Text;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// <c>AxmolHub --check-linux-integration [scratch-dir]</c> — the Linux desktop integration asserted on the
/// host that needs it.
///
/// <para><b>Why it exists.</b> The same gap that hides the secret store from this repository's proofs hides the
/// desktop entry: <c>AxmolHub.Checks</c> is <c>net8.0-windows</c>, <c>--verify-shell</c> needs a display, and CI
/// packages the AppImage without ever running it. "GNOME can find our logo" is therefore a claim about a Linux
/// session that nothing in the build checked — which is exactly how the icon went missing in the first place:
/// the desktop entry was written for months without an <c>Icon=</c> key, and no assertion noticed.</para>
///
/// <para><b>It runs the production entry point</b> (<see cref="DeepLinkProtocolRegistration.Register"/>) rather
/// than a parallel copy of it, so what is asserted is what ships.</para>
///
/// <para><b>It never touches a user's profile.</b> XDG data and configuration are pointed into the scratch
/// directory for the duration of the run, including the scheme default written by <c>xdg-mime</c>.</para>
///
/// <para>Output is <c>PASS:</c>/<c>FAIL:</c> lines plus the integration's own diagnostics, in English: this is
/// terminal text, not interface text. Exit code is the number of failed assertions.</para>
/// </summary>
internal static class LinuxIntegrationSelfCheck
{
    public static int Run(string? scratchDirectory)
    {
        var report = CheckReport.Console();
        bool Check(bool condition, string name) => report.Check(condition, name);

        if (!OperatingSystem.IsLinux())
        {
            // The integration is Linux-only by design (Windows uses the registry, macOS the Info.plist), so a
            // non-Linux host has nothing to fail on. Same reasoning as the secrets check's `backend=none` branch.
            Check(true, "this host is not Linux, and the desktop integration it would test is Linux-only");
            return report.ExitCode;
        }

        var scratch = string.IsNullOrWhiteSpace(scratchDirectory)
            ? Path.Combine(Path.GetTempPath(), "axmolhub-linux-integration-" + Environment.ProcessId)
            : Path.GetFullPath(scratchDirectory);
        var dataHome = Path.Combine(scratch, "xdg-data");
        var configHome = Path.Combine(scratch, "xdg-config");
        Directory.CreateDirectory(dataHome);
        Directory.CreateDirectory(configHome);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", configHome);

        var notes = new List<string>();

        // The icon bytes have to be in this process's own payload: the desktop entry points at files this
        // run lays down, and on an installed AppImage there is no source tree to fall back on. Reading them
        // off disk (rather than through avares://) is what makes this assertion possible with no display.
        Check(HubAppIcon.ReadPng(HubAppIcon.WindowIconSize) is { Length: > 0 }, $"the {HubAppIcon.WindowIconSize} px icon ships with the build and is readable");
        Check(HubAppIcon.ReadPng(512) is { Length: > 0 }, "the 512 px icon ships with the build and is readable");

        DeepLinkProtocolRegistration.Register(notes.Add);

        var desktopFile = Path.Combine(dataHome, "applications", LinuxDesktopIdentity.DesktopFile);
        var keys = ReadDesktopEntry(desktopFile);
        Check(keys is not null, $"the desktop entry was written to {desktopFile} and parses as key=value lines");

        // The three names have to be one string, or the desktop environment cannot tie the running window to
        // the entry and serves a generic icon instead: WM_CLASS matches StartupWMClass, and Icon= names the
        // theme entry the PNGs were installed under.
        Check(Get(keys, "StartupWMClass") == LinuxDesktopIdentity.Id, $"StartupWMClass names the window class ({LinuxDesktopIdentity.Id})");
        Check(Get(keys, "Icon") == LinuxDesktopIdentity.Id, $"Icon names the icon theme entry ({LinuxDesktopIdentity.Id})");
        Check(Get(keys, "Name") == "Axmol Hub", "the entry's Name keeps the two-word brand spelling");
        Check(Get(keys, "MimeType")?.Contains("x-scheme-handler/axmolhub", StringComparison.Ordinal) == true, "the URI scheme handler survived the extra keys");
        var exec = Get(keys, "Exec");
        var executable = UnquotedExecutable(exec);
        Check(executable is not null && Path.IsPathRooted(executable), "Exec quotes one rooted executable and keeps the %u argument");

        foreach (var bucket in new[] { 256, 512 })
        {
            var path = LinuxDesktopIntegration.IconPath(dataHome, bucket);
            var bytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
            Check(bytes is not null && IsPngSized(bytes, bucket), $"hicolor {bucket}x{bucket} holds a PNG that really is {bucket} px");
        }

        // The integration runs on every start, so a rewrite every time would touch two binaries per launch.
        var before = File.Exists(desktopFile) ? File.GetLastWriteTimeUtc(desktopFile) : default;
        DeepLinkProtocolRegistration.Register(null);
        Check(File.Exists(desktopFile) && File.GetLastWriteTimeUtc(desktopFile) == before, "a second registration rewrites nothing (bytes already match)");

        // Check the data passed to the helper without touching the session bus. A desktop click is still needed
        // to verify delivery, but the payload must not depend on the most recently notified session.
        var conversationId = Guid.NewGuid().ToString("N");
        var laterId = Guid.NewGuid().ToString("N");
        const string title = "计划等待确认";
        const string text = "会话「fix <A> & B」需要你的决定。";
        const string actionLabel = "打开会话";
        var first = LinuxNotificationHelper.StartInfo(title, text, actionLabel, conversationId, attributeToApp: true).ArgumentList;
        var later = LinuxNotificationHelper.StartInfo(title, text, actionLabel, laterId, attributeToApp: false).ArgumentList;
        Check(first[^3] == actionLabel && later[^3] == actionLabel
              && first[^2] == conversationId && later[^2] == laterId,
            "each helper receives its own session ID and open action label");
        Check(first[^1] == Get(keys, "StartupWMClass") && later[^1] == "",
            "attribution matches the window class unless the dock must not count the notification");

        const string escaped = "会话「fix &lt;A&gt; &amp; B」需要你的决定。";
        var link = $"axmolhub://sessions/{conversationId}";
        Check(LinuxNotificationHelper.BuildBody(text, actionLabel, conversationId, ["body"]) == text
              && LinuxNotificationHelper.BuildBody(text, actionLabel, conversationId, ["body-markup"]) == escaped
              && LinuxNotificationHelper.BuildBody(text, actionLabel, conversationId, ["body-markup", "body-hyperlinks"])
                 == $"{escaped}\n<a href=\"{link}\">{actionLabel}</a>",
            "plain bodies keep their text, markup bodies escape it, and only hyperlink-capable servers get an anchor");
        Check(HubHostOptions.ActivationArgument([link]) == link
              && SystemAttentionService.TryGetConversationId(link, out var sessionLinkId)
              && sessionLinkId == conversationId
              && !SystemAttentionService.TryGetConversationId($"axmolhub://conversation/{conversationId}", out _),
            "the desktop entry's URI argument reaches the plural sessions deep-link route");

        // The route that carries no identifier at all: GNOME raises the running window for a body click without
        // re-running Exec, so the conversation comes from what the notification remembered.
        using var attention = new SystemAttentionService();
        var now = DateTimeOffset.UtcNow;
        attention.RememberActivationTarget(conversationId, now);
        Check(attention.TryTakeActivationTarget(now) == conversationId
              && attention.TryTakeActivationTarget(now) is null,
            "a bare activation takes the last notified conversation exactly once");
        attention.RememberActivationTarget(conversationId,
            now - SystemAttentionService.ActivationTargetLifetime - TimeSpan.FromSeconds(1));
        Check(attention.TryTakeActivationTarget(now) is null,
            $"a target older than {SystemAttentionService.ActivationTargetLifetime.TotalSeconds:0} seconds is dropped");
        attention.RememberActivationTarget(conversationId, now);
        attention.ClearActivationTarget();
        Check(attention.TryTakeActivationTarget(now) is null,
            "a click that named its own conversation clears the pending target so a later raise cannot replay it");

        foreach (var note in notes) report.Line("note: " + note);
        return report.ExitCode;
    }

    private static Dictionary<string, string>? ReadDesktopEntry(string path)
    {
        if (!File.Exists(path)) return null;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0 || lines[0].Trim() != "[Desktop Entry]") return null;
        foreach (var line in lines[1..])
        {
            if (line.Length == 0 || line[0] == '#' || line[0] == '[') continue;
            var separator = line.IndexOf('=');
            if (separator <= 0) return null;
            keys[line[..separator]] = line[(separator + 1)..];
        }

        return keys;
    }

    private static string? Get(Dictionary<string, string>? keys, string name) => keys is not null && keys.TryGetValue(name, out var value) ? value : null;

    // Exec has the shape "<exe>" %u: first strip the trailing arguments, then require the rest to be fully quoted.
    private static string? UnquotedExecutable(string? value)
    {
        if (value is null) return null;
        const string argument = " %u";
        if (!value.EndsWith(argument, StringComparison.Ordinal)) return null;
        var quoted = value[..^argument.Length];
        if (quoted.Length < 2 || quoted[0] != '"' || quoted[^1] != '"') return null;
        return Unquote(quoted[1..^1]);
    }

    private static string Unquote(string value)
    {
        // Desktop-entry values escape backslash and the shell-significant characters; only what the test's
        // own Exec line can contain is undone here.
        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\' || index + 1 >= value.Length) { builder.Append(value[index]); continue; }
            builder.Append(value[index + 1]);
            index++;
        }

        return builder.ToString();
    }

    private static bool IsPngSized(byte[] bytes, int size)
    {
        // PNG signature, then IHDR: width at 16, height at 20, both big-endian.
        if (bytes.Length < 24) return false;
        if (bytes[0] != 0x89 || bytes[1] != (byte)'P' || bytes[2] != (byte)'N' || bytes[3] != (byte)'G') return false;
        return ReadBigEndian32(bytes, 16) == size && ReadBigEndian32(bytes, 20) == size;
    }

    private static int ReadBigEndian32(byte[] bytes, int offset)
        => (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
}
