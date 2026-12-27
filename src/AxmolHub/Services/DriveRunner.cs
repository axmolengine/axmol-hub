using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using AxmolHub.Core;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AxmolHub;

/// <summary>
/// <c>--drive &lt;script.json&gt;</c> (DEBUG builds only): runs a scripted sequence against the real product window
/// and screenshots it, so a developer or the assistant can reach a specific state and look at it.
/// <code>{ "out": "tmp/drive", "steps": [ {"do":"navigate","page":"Assistant"}, {"do":"click","text":"Settings"},
/// {"do":"type","name":"Composer","value":"hi"}, {"do":"wait","ms":300}, {"do":"resize","w":1100,"h":700},
/// {"do":"language","value":"en-US"}, {"do":"screenshot","file":"a.png"} ] }</code>
/// <c>click</c>/<c>type</c> (value to enter) locate a control by <c>name</c> (Control.Name) or <c>text</c> (visible text);
/// <c>workspace</c> selects a root in the active conversation; <c>inspector-width</c>/<c>inspector-drag</c>
/// resize the sidebar (value/delta). <c>flyout</c> opens a named button's menu and optionally selects an item
/// by tag or header. <c>menu</c> chooses an item by its stable <c>Tag</c> from a named control's context menu, and
/// <c>wait</c> also accepts <c>until</c> (a name or text) with an optional <c>ms</c> timeout. <c>wheel</c> raises a
/// real wheel gesture on the transcript's scroll bar (<c>dy</c> positive scrolls up), and <c>fold</c> toggles the first
/// tool group head (<c>open</c>) — the two gestures a transcript bug usually needs. For AI assistant self-checks,
/// <c>send</c> submits a prompt (with optional <c>mode</c>), <c>wait-idle</c> waits for active runs to settle (or an
/// approval card when <c>stop_on_approval</c> is true), <c>assert-text</c> checks visible text presence/absence,
/// <c>assert-session</c> checks active conversation state, and <c>dump-state</c> writes a JSON snapshot.
/// The run exits 0 when every step succeeded and no shot is blank, and leaves <c>drive.evidence.txt</c> and
/// <c>drive.result.json</c> in <c>out</c>. It uses the user's real data root; settings are protected by the copy
/// made in <see cref="HubHostOptions.Parse"/>.
/// Set root-level <c>"keep_open": true</c> to retain the window after a successful script for manual/native input
/// acceptance, or <c>"timeout_s"</c> (5–600) to override the default script timeout.
/// </summary>
internal static class DriveRunner
{
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(300);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Attach(MainWindow window, IClassicDesktopStyleApplicationLifetime lifetime, string scriptPath)
    {
        var finished = false;
        var keepOpen = false;
        var report = new StringBuilder();
        var outDir = Path.GetDirectoryName(Path.GetFullPath(scriptPath))!;
        var ceiling = ReadTimeout(scriptPath);
        string? dataRoot = null;
        int? failedStep = null;
        string? failedError = null;
        var shots = 0;
        var digests = new HashSet<string>();

        void Finish(int code)
        {
            if (finished) return;
            finished = true;
            var line = (code == 0 ? "OK" : "FAIL") + " drive";
            report.Insert(0, line + Environment.NewLine);
            Console.WriteLine(report.ToString());
            try
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "drive.evidence.txt"), TextEol.ToLf(report.ToString()));
                var result = new
                {
                    ok = code == 0,
                    exitCode = code,
                    dataRoot,
                    shots,
                    distinctShots = digests.Count,
                    failedStep,
                    error = failedError,
                    crashLogTail = ReadRecentCrashLogTail(dataRoot),
                };
                File.WriteAllText(
                    Path.Combine(outDir, "drive.result.json"),
                    TextEol.ToLf(JsonSerializer.Serialize(result, JsonOptions) + "\n"));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
            }

            if (code != 0 || !keepOpen) lifetime.Shutdown(code);
        }

        window.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(scriptPath));
                var root = doc.RootElement;
                keepOpen = root.TryGetProperty("keep_open", out var keep) && keep.GetBoolean();
                if (root.TryGetProperty("out", out var o) && o.GetString() is { Length: > 0 } od)
                    outDir = Path.GetFullPath(od);
                Directory.CreateDirectory(outDir);
                dataRoot = App.Options.ResolveDataRoot(new PreferencesStore(App.Options.PreferencesPath).Load());
                report.AppendLine("data-root: " + dataRoot);

                var failed = false;
                var original = window.PreferredLanguage;
                var index = 0;
                foreach (var step in root.GetProperty("steps").EnumerateArray())
                {
                    index++;
                    var kind = Str(step, "do");
                    string? error = null;
                    try
                    {
                        error = await RunStep(window, lifetime, step, kind, outDir, digests, () => shots++);
                    }
                    catch (Exception ex)
                    {
                        error = ex.GetType().Name + ": " + ex.Message;
                    }

                    report.AppendLine($"{(error is null ? "ok  " : "FAIL")} #{index} {kind}" + (error is null ? "" : " - " + error));
                    if (error is not null)
                    {
                        failed = true;
                        failedStep = index;
                        failedError = error;
                        break;
                    }
                }

                window.UseLanguage(original);
                report.AppendLine($"shots: {shots} (distinct {digests.Count})");
                Finish(failed ? 1 : 0);
            }
            catch (Exception ex)
            {
                failedError = ex.GetType().Name + ": " + ex.Message;
                report.AppendLine(failedError);
                Finish(1);
            }
        }, DispatcherPriority.Loaded);

        DispatcherTimer.RunOnce(() =>
        {
            if (finished) return;
            failedError = "script exceeded " + ceiling.TotalSeconds + "s";
            report.AppendLine(failedError);
            Finish(1);
        }, ceiling);
    }

    private static async Task<string?> RunStep(MainWindow window, IClassicDesktopStyleApplicationLifetime lifetime,
        JsonElement step, string kind, string outDir, HashSet<string> digests, Action shotTaken)
    {
        switch (kind)
        {
            case "navigate":
                window.NavigateTo(Str(step, "page"));
                break;
            case "language":
                window.UseLanguage(Str(step, "value"));
                break;
            case "theme":
                if (window.UseTheme(Str(step, "value")) is { } themeError) return themeError;
                break;
            case "nav-view":
                window.SelectNavigationView(Str(step, "value"));
                break;
            case "select-session":
            {
                var wanted = Str(step, "contains");
                var match = window.Chat.Conversations.FirstOrDefault(c =>
                    c.Title.Contains(wanted, StringComparison.OrdinalIgnoreCase));
                if (match is null) return "session not found matching: " + wanted;
                window.Chat.OpenConversation(match.Id);
                window.NavigateTo("Assistant");
                break;
            }
            case "open-file":
            {
                var file = Path.GetFullPath(Str(step, "path"));
                var err = window.OpenWorkspaceFile(file);
                await Settle();
                return err;
            }
            case "close-child":
                foreach (var child in lifetime.Windows.Where(w => !ReferenceEquals(w, window)).ToArray())
                    child.Close();
                break;
            case "select-combo":
            {
                if (Find(window, Str(step, "name"), null) is not ComboBox combo)
                    return "ComboBox not found: " + step;
                var wanted = Str(step, "text");
                var selected = false;
                for (var i = 0; i < combo.ItemCount; i++)
                {
                    var item = combo.Items[i];
                    var label = item is ComboBoxItem cbi ? cbi.Content?.ToString() : item?.ToString();
                    if (label is not null && label.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedIndex = i;
                        selected = true;
                        break;
                    }
                }
                if (!selected) return "ComboBox item not found: " + wanted;
                break;
            }
            case "inspector":
            {
                var open = !step.TryGetProperty("open", out var o) || o.GetBoolean();
                var expanded = step.TryGetProperty("expanded", out var ex) && ex.GetBoolean();
                var tab = Opt(step, "tab");
                var currentlyOpen = window.InspectorVisibleForCheck || window.InspectorOverlayVisibleForCheck;
                if (!open)
                {
                    if (window.InspectorExpandedForCheck)
                    {
                        window.ClickInspectorExpandToggleForCheck();
                        await Settle();
                    }
                    if (window.InspectorVisibleForCheck)
                    {
                        window.ClickInspectorToggleForCheck();
                        await Settle();
                    }
                    return null;
                }
                if (!currentlyOpen)
                {
                    window.ClickInspectorToggleForCheck();
                    await Settle();
                }
                if (tab is not null)
                {
                    window.WorkspaceViewForCheck?.OpenTool(tab);
                    await Settle();
                }
                if (expanded != window.InspectorExpandedForCheck)
                {
                    window.ClickInspectorExpandToggleForCheck();
                    await Settle();
                }
                if (Opt(step, "scope") is { } scopeName
                    && Enum.TryParse<GitReviewScope>(scopeName, ignoreCase: true, out var scope))
                {
                    window.GetVisualDescendants().OfType<InspectorPanel>().FirstOrDefault()?.SetScope(scope);
                    await Settle();
                }
                return null;
            }
            case "show-files":
                window.WorkspaceViewForCheck?.ShowFiles();
                break;
            case "open-android-release":
            {
                var name = Opt(step, "project");
                var project = string.IsNullOrEmpty(name)
                    ? window.Workspace.State.Projects.FirstOrDefault()
                    : window.Workspace.State.Projects.FirstOrDefault(p =>
                        string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                if (project is null) return "project not found for Android release settings";
                _ = window.Workspace.EditAndroidReleaseAsync(project);
                break;
            }
            case "workspace":
            {
                var root = Path.GetFullPath(Str(step, "path"));
                if (!Directory.Exists(root)) return "workspace directory not found: " + root;
                var chat = window.Chat;
                var session = chat.ActiveConversation ?? chat.StartConversation();
                chat.SetWorkspaceRoot(session.Id, root);
                window.NavigateTo("Assistant");
                break;
            }
            case "inspector-drag":
                window.DragInspectorForCheck(step.GetProperty("delta").GetDouble());
                break;
            case "inspector-width":
                window.SetInspectorWidthForCheck(step.GetProperty("value").GetDouble());
                break;
            case "resize":
                window.Width = step.GetProperty("w").GetDouble();
                window.Height = step.GetProperty("h").GetDouble();
                break;
            case "wheel":
            {
                // A real wheel gesture over the transcript scroll bar: the panel's own tunnel handler owns the
                // offset, the stick-to-bottom flag and the repair request, so scrolling away behaves exactly
                // as it does under a hand. Positive dy scrolls up (away from the tail).
                var dy = step.TryGetProperty("dy", out var wheelDelta) ? wheelDelta.GetDouble() : 3;
                if (!RaiseWheel(window, dy)) return "transcript scroll bar not found";
                break;
            }
            case "fold":
            {
                // Toggles a tool group head by class (plus `text` to pick the group), because the caption changes
                // with the fold state: the repro recipe needs "expand", "collapse", "expand" exactly.
                var wanted = Opt(step, "text");
                ToggleButton? FindHead()
                {
                    foreach (var candidate in window.GetVisualDescendants().OfType<ToggleButton>()
                                 .Where(b => b.Classes.Contains("activity-group-head")))
                    {
                        if (wanted is null) return candidate;
                        var caption = string.Concat(candidate.GetVisualDescendants().OfType<TextBlock>()
                            .Select(t => t.Text));
                        if (caption.Contains(wanted, StringComparison.Ordinal)) return candidate;
                    }

                    return null;
                }

                var head = FindHead();
                // A fold changes the content height, so the head can end up outside the realized range: walk back
                // towards it (positive dy scrolls up, and a head sits above the rows it folds).
                for (var attempt = 0; head is null && attempt < 30; attempt++)
                {
                    if (!RaiseWheel(window, 2)) return "transcript scroll bar not found";
                    await Settle();
                    head = FindHead();
                }

                if (head is null) return "activity group head not found";
                head.IsChecked = step.TryGetProperty("open", out var open) ? open.GetBoolean() : true;
                break;
            }
            case "wait":
            {
                var ms = step.TryGetProperty("ms", out var m) ? m.GetInt32() : 5000;
                if (step.TryGetProperty("until", out var u))
                {
                    var target = u.GetString() ?? "";
                    var deadline = DateTime.UtcNow.AddMilliseconds(ms);
                    while (Find(window, target, target) is null)
                    {
                        if (DateTime.UtcNow > deadline) return "timeout waiting for '" + target + "'";
                        await Task.Delay(50);
                    }
                    break;
                }

                await Task.Delay(ms);
                break;
            }
            case "flyout":
            {
                if (Find(window, Opt(step, "name"), null) is not Button { Flyout: MenuFlyout flyout } owner)
                    return "menu flyout not found: " + step;
                flyout.ShowAt(owner);
                await Settle();
                if (Opt(step, "item") is not { } key) return null;
                var item = flyout.Items.OfType<MenuItem>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Tag as string, key, StringComparison.Ordinal)
                    || string.Equals(candidate.Header as string, key, StringComparison.Ordinal));
                if (item is null) return "flyout item not found: " + key;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                flyout.Hide();
                break;
            }
            case "menu":
            {
                var owner = Find(window, Opt(step, "name"), null);
                if (owner?.ContextMenu is not { } menu) return "context menu not found for: " + step;
                menu.Open(owner);
                await Settle();
                if (Opt(step, "item") is not { } key) return null;
                var item = menu.Items.OfType<MenuItem>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Tag as string, key, StringComparison.Ordinal));
                if (item is null) return "menu item not found: " + key;
                if (!item.IsEnabled) return "menu item is disabled: " + key;
                menu.Close();
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                break;
            }
            case "popup":
            {
                if (FindPopup(window, Str(step, "name")) is not { } popup) return "popup not found: " + step;
                popup.IsOpen = !step.TryGetProperty("close", out var close) || !close.GetBoolean();
                break;
            }
            case "dialog":
            {
                // Shown and left open for a person to look at; pair it with a long wait. Not awaited on purpose.
                var buttons = Enum.Parse<HubDialogButtons>(Opt(step, "buttons") ?? "Ok");
                var danger = step.TryGetProperty("danger", out var d) && d.GetBoolean();
                var body = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get(Str(step, "bodyKey")), 1);
                _ = HubDialog.ShowAsync(window, HubStrings.Get(Str(step, "titleKey")), body, buttons, danger);
                break;
            }
            case "click":
            case "type":
            {
                var control = Find(window, Opt(step, "name"), Opt(step, "text"));
                if (control is null) return "control not found: " + step;
                if (kind == "type")
                {
                    if (control is not TextBox box) return "not a TextBox: " + control.GetType().Name;
                    box.Focus();
                    box.Text = Str(step, "value");
                }
                else if (control is ListBoxItem item) item.IsSelected = true;
                else if (control is Button button)
                {
                    if (button is ToggleButton toggle) toggle.IsChecked = !toggle.IsChecked;
                    if (step.TryGetProperty("async", out var asyncClick) && asyncClick.GetBoolean())
                        Dispatcher.UIThread.Post(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                    else
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else return "not clickable: " + control.GetType().Name;
                break;
            }
            case "screenshot":
            {
                await Settle();
                var path = Path.Combine(outDir, Str(step, "file"));
                var scale = step.TryGetProperty("scale", out var s) ? s.GetDouble() : 1.0;
                Visual capture = window;
                if (Opt(step, "window") == "latest")
                {
                    capture = lifetime.Windows.LastOrDefault(w => w.IsVisible) ?? window;
                }
                else if (Opt(step, "menu") is { } menuOwner)
                {
                    var anchor = Find(window, menuOwner, null)?.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault();
                    if (anchor?.GetSelfAndVisualAncestors().OfType<TopLevel>().FirstOrDefault() is not { } popup)
                        return "context menu popup not open: " + menuOwner;
                    capture = popup;
                }
                else if (Opt(step, "popup") is { } popupName)
                {
                    // A Popup is its own top-level window, so the main-window capture never contains it.
                    if (FindPopup(window, popupName)?.Child is not Visual child
                        || TopLevel.GetTopLevel(child) is not Visual root)
                        return "popup not open: " + popupName;
                    capture = root;
                }
                var stats = SmokeCapture.Capture(capture, path, scale);
                digests.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
                shotTaken();
                return stats.IsBlank() ? "blank frame: " + path : null;
            }
            case "send":
            {
                window.NavigateTo("Assistant");
                await Settle();
                if (Opt(step, "mode") is { Length: > 0 } requestedMode)
                {
                    var mode = requestedMode.ToLowerInvariant() switch
                    {
                        "ask" => ChatModes.Ask,
                        "plan" => ChatModes.Plan,
                        "agent" => ChatModes.Agent,
                        _ => null,
                    };
                    if (mode is null) return "unknown mode: " + requestedMode;
                    window.Chat.SelectMode(mode);
                    await Settle();
                }

                if (Find(window, "InputBox", null) is not TextBox input) return "composer InputBox not found";
                if (Find(window, "SendButton", null) is not Button sendButton) return "composer SendButton not found";
                input.Focus();
                input.Text = Str(step, "text");
                await Settle();
                if (!sendButton.IsEnabled) return "composer SendButton is disabled";
                sendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            }
            case "wait-idle":
            {
                var ms = step.TryGetProperty("ms", out var m) ? m.GetInt32() : 30000;
                var stopOnApproval = !step.TryGetProperty("stop_on_approval", out var sa) || sa.GetBoolean();
                var deadline = DateTime.UtcNow.AddMilliseconds(ms);
                while (window.Chat.ActiveSessionCount > 0
                       && (!stopOnApproval || !HasPendingApproval(window.Chat.ActiveConversation)))
                {
                    if (DateTime.UtcNow > deadline) return "timeout waiting for idle";
                    await Task.Delay(50);
                }
                break;
            }
            case "assert-text":
            {
                var contains = Str(step, "contains");
                var absent = step.TryGetProperty("absent", out var a) && a.GetBoolean();
                var found = VisibleTexts(window).Any(t => t.Contains(contains, StringComparison.Ordinal));
                if (!absent && !found) return "text not found: " + contains;
                if (absent && found) return "unexpected text present: " + contains;
                return null;
            }
            case "assert-session":
            {
                var conv = window.Chat.ActiveConversation;
                if (conv is null) return "no active conversation";
                if (step.TryGetProperty("min_messages", out var min) && conv.Messages.Count < min.GetInt32())
                    return $"message count {conv.Messages.Count} < min_messages {min.GetInt32()}";
                if (step.TryGetProperty("max_messages", out var max) && conv.Messages.Count > max.GetInt32())
                    return $"message count {conv.Messages.Count} > max_messages {max.GetInt32()}";
                if (Opt(step, "mode") is { Length: > 0 } expectedMode
                    && !string.Equals(conv.Mode, expectedMode, StringComparison.OrdinalIgnoreCase))
                    return $"mode '{conv.Mode}' != '{expectedMode}'";
                if (Opt(step, "goal_state") is { Length: > 0 } expectedGoal
                    && !string.Equals(conv.GoalState, expectedGoal, StringComparison.OrdinalIgnoreCase))
                    return $"goal_state '{conv.GoalState}' != '{expectedGoal}'";
                if (step.TryGetProperty("has_pending_approval", out var expectedApproval)
                    && HasPendingApproval(conv) != expectedApproval.GetBoolean())
                    return $"has_pending_approval {HasPendingApproval(conv)} != {expectedApproval.GetBoolean()}";
                if (Opt(step, "last_reply_contains") is { Length: > 0 } needle)
                {
                    var reply = conv.Messages.LastOrDefault(t => t.Role == ChatRoles.Assistant && !string.IsNullOrEmpty(t.Text))?.Text;
                    if (reply is null || !reply.Contains(needle, StringComparison.Ordinal))
                        return "last assistant reply does not contain: " + needle;
                }
                return null;
            }
            case "dump-state":
            {
                var conv = window.Chat.ActiveConversation;
                var lastReply = conv?.Messages.LastOrDefault(t => t.Role == ChatRoles.Assistant && !string.IsNullOrEmpty(t.Text))?.Text;
                if (lastReply is { Length: > 1000 }) lastReply = lastReply[..1000];
                var state = new
                {
                    activeSessionCount = window.Chat.ActiveSessionCount,
                    toast = window.ToastTextForCheck,
                    conversation = conv is null ? null : new
                    {
                        id = conv.Id,
                        title = conv.Title,
                        mode = conv.Mode,
                        goalState = conv.GoalState,
                        goalStopReason = conv.GoalStopReason,
                        messageCount = conv.Messages.Count,
                        hasPendingApproval = HasPendingApproval(conv),
                        lastAssistantText = lastReply,
                    },
                };
                var file = Opt(step, "file") is { Length: > 0 } name ? name : "state.json";
                Directory.CreateDirectory(outDir);
                File.WriteAllText(
                    Path.Combine(outDir, file),
                    TextEol.ToLf(JsonSerializer.Serialize(state, JsonOptions) + "\n"));
                return null;
            }
            default:
                return "unknown step: " + kind;
        }

        await Settle();
        return null;
    }

    private static async Task Settle()
    {
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(50);
    }

    /// <summary>Raises a wheel gesture on the transcript's scroll bar, so the panel's own handlers run.</summary>
    private static bool RaiseWheel(Window window, double dy)
    {
        var bar = window.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.Name == "TranscriptScrollBar");
        if (bar is null) return false;
        var pointer = new Pointer(0, PointerType.Mouse, true);
        bar.RaiseEvent(new PointerWheelEventArgs(bar, pointer, bar, default, 0, new PointerPointProperties(),
            KeyModifiers.None, new Vector(0, dy)) { RoutedEvent = InputElement.PointerWheelChangedEvent });
        return true;
    }

    /// <summary>A Popup is not in the visual tree, so it is found through the logical tree.</summary>
    private static Popup? FindPopup(Control root, string name)
        => root.GetLogicalDescendants().OfType<Popup>().FirstOrDefault(popup => popup.Name == name);

    private static TimeSpan ReadTimeout(string scriptPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(scriptPath));
            if (doc.RootElement.TryGetProperty("timeout_s", out var value) && value.TryGetInt32(out var seconds))
                return TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 600));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Keep the default timeout so window.Opened reports the script error clearly.
        }

        return Ceiling;
    }

    private static string? ReadRecentCrashLogTail(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        try
        {
            var logsDir = Path.Combine(dataRoot, "logs");
            if (!Directory.Exists(logsDir)) return null;
            var latest = new DirectoryInfo(logsDir).GetFiles($"crash-*-{Environment.ProcessId}.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is null) return null;
            var text = TextEol.ToLf(File.ReadAllText(latest.FullName));
            return text.Length > 4000 ? text[^4000..] : text;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool HasPendingApproval(Conversation? conversation)
        => conversation?.Messages.Any(m =>
            m.ApprovalState == ChatApprovalStates.Pending || m.PlanApprovalState == PlanApprovalStates.Pending) == true;

    private static IEnumerable<string> VisibleTexts(Visual root)
    {
        foreach (var v in root.GetVisualDescendants())
        {
            if (v is not Control c || !c.IsVisible || c.Bounds.Width <= 0) continue;
            var text = c switch
            {
                TextBlock tb => tb.Text,
                TextBox box => box.Text,
                ContentControl cc when cc.Content is string s => s,
                _ => null,
            };
            if (!string.IsNullOrEmpty(text)) yield return text;
        }
    }

    private static string Str(JsonElement e, string key) => e.GetProperty(key).GetString() ?? "";

    private static string? Opt(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetString() : null;

    /// <summary>First visible control whose Name equals <paramref name="name"/>, else whose visible text
    /// equals <paramref name="text"/>; a text match resolves up to its nearest interactive ancestor.</summary>
    private static Control? Find(Visual root, string? name, string? text)
    {
        foreach (var v in root.GetVisualDescendants())
        {
            if (v is not Control c || !c.IsVisible || c.Bounds.Width <= 0) continue;
            if (name is { Length: > 0 } && c.Name == name) return c;
        }

        if (text is not { Length: > 0 }) return null;
        foreach (var v in root.GetVisualDescendants())
        {
            if (v is not Control c || !c.IsVisible || c.Bounds.Width <= 0) continue;
            var shown = c switch
            {
                TextBlock tb => tb.Text,
                ContentControl cc when cc.Content is string s => s,
                _ => null,
            };
            if (shown != text) continue;
            for (var p = (Visual)c; p is not null; p = p.GetVisualParent())
            {
                if (p is ListBoxItem or ToggleButton or Button or TextBox) return (Control)p;
            }

            return c;
        }

        return null;
    }
}
