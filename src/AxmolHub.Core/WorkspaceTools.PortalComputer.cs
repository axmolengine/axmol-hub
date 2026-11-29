using System.ComponentModel;

namespace AxmolHub.Core;

public sealed partial class WorkspaceTools
{
    [Description("Capture a named application window. On Wayland the user selects one window in the system portal; the supplied name is a request, not verified application identity. No whole-display capture or permanent portal grant. Single-action mode waits 3 seconds after selection/approval for a consistent focus baseline. Explicit temporary continuous interaction reuses the selected stream without that delay.")]
    public Task<string> CaptureScreenAsync(
        [Description("Requested window title. On Wayland the user must select the intended window in the system picker.")] string target = "",
        [Description("Whole-display capture is disabled.")] bool fullscreen = false,
        [Description("Optional process filter for native window backends. Not available for Wayland portals.")] int process_id = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.PortalComputer is null) return Task.FromResult(CaptureScreen(target, fullscreen, process_id, cancellationToken));
        if (fullscreen) return Task.FromResult("Refused: whole-display capture is disabled. Select one window in the portal.");
        return ExecutePortalComputerAsync(new(target.Trim(), "screenshot", null, 0, 0, null, null, 0), process_id, cancellationToken);
    }

    [Description("Observe or control a window. Native backends reuse application-session permission; sensitive or unclassified inputs require confirmation. On Wayland a temporary portal session is not an executable grant. Explicit continuous interaction consent reuses permission for that shared stream; otherwise calls require individual approval. After Wayland input approval Hub waits up to 15 seconds for the user to switch to the intended app. Other application focus cannot be verified. Inspect returned frames and never replay input automatically.")]
    internal Task<string> ComputerUseAsync(
        [Description("Requested window. Wayland uses the user-selected portal stream and cannot verify its title or process.")] string application,
        [Description("screenshot, click, double_click, repeat_click (Windows only), move, drag, type, press_key, or scroll. Never substitute scripts or window messages for repeat_click.")] string action,
        [Description("Pointer x in screenshot pixels; omit for repeat_click. -1 with y=-1 uses center for scrolling.")] int x = -1,
        [Description("Pointer y in screenshot pixels; omit for repeat_click.")] int y = -1,
        [Description("Text to type, at most 1000 characters.")] string? text = null,
        [Description("One named key, letter or digit.")] string? key = null,
        [Description("Vertical scroll steps, -10 to 10 excluding zero.")] int scroll = 0,
        [Description("Native process filter; unavailable for Wayland portal sessions.")] int process_id = 0,
        [Description("Latest frame_id for one input only. For repeat_click, use the frame returned by move.")] string? frame_id = null,
        [Description("Drag end x in screenshot pixels.")] int end_x = -1,
        [Description("Drag end y in screenshot pixels.")] int end_y = -1,
        [Description("Drag duration, 100 to 3000 ms (default 400). For repeat_click required: greater than interval_ms and at most 180000 ms.")] int? duration_ms = null,
        [Description("press_key modifiers: command, control, alt, shift.")] string[]? modifiers = null,
        [Description("Horizontal scroll steps, -10 to 10.")] int horizontal_scroll = 0,
        [Description("Required for repeat_click: minimum delay between clicks, at least 50 ms and less than duration_ms.")] int interval_ms = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.PortalComputer is null)
            return Task.FromResult(ComputerUse(application, action, x, y, text, key, scroll, process_id, frame_id,
                end_x, end_y, duration_ms, modifiers, horizontal_scroll, interval_ms, cancellationToken));
        var normalizedAction = (action ?? "").Trim().ToLowerInvariant();
        if (normalizedAction == "repeat_click") return Task.FromResult(ComputerInput.RepeatClickUnsupported);
        return ExecutePortalComputerAsync(new(application.Trim(), normalizedAction, frame_id, x, y, text, key, scroll)
        {
            EndX = end_x, EndY = end_y, DurationMs = duration_ms ?? 400, Modifiers = modifiers ?? [], HorizontalScroll = horizontal_scroll,
        }, process_id, cancellationToken);
    }

    private async Task<string> ExecutePortalComputerAsync(PortalComputerRequest request, int processId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Application) || request.Application.Length > 256)
            return "Refused: name the intended window, up to 256 characters. The user selects it in the portal.";
        if (processId != 0) return "Refused: Wayland portals cannot verify process_id. Do not infer a process from the shared stream.";
        var action = new ComputerActionRequest(request.Action, request.X, request.Y, request.Text, request.Key, request.Scroll)
        {
            EndX = request.EndX, EndY = request.EndY, DurationMs = request.DurationMs,
            Modifiers = request.Modifiers, HorizontalScroll = request.HorizontalScroll,
        };
        if (ComputerInput.Validate(action) is { } invalid) return invalid;
        if (request.Modifiers.Contains("command")) return "Refused [unsupported]: Command is not a Linux modifier.";
        if (context.PortalComputerApproved?.Invoke() != true)
            return "Refused: this portal call has no current confirmation or temporary interaction permission. No permanent application grant applies.";
        using var lease = ComputerDesktop.TryEnter();
        if (lease is null) return "Refused: another conversation is using the desktop. Observe again after it finishes.";
        var delivered = false;
        try
        {
            var result = await context.PortalComputer!.ExecuteAsync(request with
            {
                StillApproved = context.PortalComputerApproved, InputDeliveryStarted = () => delivered = true,
            }, cancellationToken).ConfigureAwait(false);
            if (result.Frame is not { } frame) return result.Detail;
            if (context.PortalComputerApproved?.Invoke() != true)
                return "Refused: portal confirmation was revoked before attaching the frame.";
            if (frame.Stats.IsBlank()) return "Refused: portal returned a blank frame. No picture was attached; ask the user before retrying.";
            var verdict = ChatImageFormat.Admit(frame.Png, 0);
            if (verdict != ChatImageVerdict.Accepted) return ChatImageFormat.ResultFor(verdict, frame.Png.LongLength);
            if (context.Sessions is not { } store) return "Refused: attachment storage is unavailable.";
            var image = store.SaveImage(context.ConversationId, frame.Png);
            context.RecordFrames?.Invoke([image]);
            return result.Detail + $"\nimage={frame.Width}×{frame.Height}; attached={image.File}. Portal-selected window; application identity and keyboard focus are unverified. Inspect the picture before claiming success.";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            return "Refused: " + ex.Message + (request.Action == "screenshot" ? " Do not retry automatically."
                : delivered ? " [partial-input] Input may have been partially delivered; observe again, never replay automatically."
                : " [not-sent] No input was sent. Observe again.");
        }
    }
}
