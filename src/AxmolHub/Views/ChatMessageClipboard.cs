using System.Text.Json;
using Avalonia.Input;
using Avalonia.Input.Platform;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>Hub-private clipboard data retains attachment identity inside Hub and carries bytes so another
/// conversation can import the image without depending on the source session's path.</summary>
internal sealed record ChatMessageClipboardPayload(string Text, string ConversationId, IReadOnlyList<ChatMessageClipboardImage> Images);
internal sealed record ChatMessageClipboardImage(ChatImage Attachment, byte[] Bytes);

internal static class ChatMessageClipboard
{
    internal static readonly DataFormat<byte[]> Format = DataFormat.CreateBytesApplicationFormat("AxmolHub.ChatMessage.v1");
    private static readonly DataFormat<string> WaylandUtf8 = DataFormat.CreateStringPlatformFormat("text/plain;charset=utf-8");

    internal static Task SetTextAsync(IClipboard clipboard, string text)
    {
        var data = new DataTransfer();
        data.Add(CreateTextItem(text));
        return clipboard.SetDataAsync(data);
    }

    internal static DataTransferItem CreateMessageItem(ChatMessageClipboardPayload payload)
    {
        var item = CreateTextItem(payload.Text);
        item.Set(Format, JsonSerializer.SerializeToUtf8Bytes(payload));
        return item;
    }

    private static DataTransferItem CreateTextItem(string text)
    {
        var item = DataTransferItem.CreateText(text);
        // Avalonia 12.2 expands Text to several X11 targets ending in the lossy ASCII STRING.
        // Mutter reverses that target list when bridging to Wayland, and older Chromium picks the
        // first compatible offer. Re-announce the UTF-8 MIME type after Text so it comes before STRING
        // on Wayland. Avalonia serves both UTF-8 entries from the same standard Text value.
        if (LinuxWaylandRemoteDesktop.IsWayland && text.Any(c => !char.IsAscii(c)))
            item.Set(WaylandUtf8, text);
        return item;
    }

    internal static ChatMessageClipboardPayload? TryDeserialize(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<ChatMessageClipboardPayload>(bytes);
            if (payload is null || string.IsNullOrWhiteSpace(payload.ConversationId) || payload.Images is null
                || payload.Images.Count > ChatImageFormat.MaxImagesPerMessage)
                return null;
            foreach (var image in payload.Images)
            {
                var kind = ChatImageFormat.Identify(image.Bytes);
                if (kind is null || image.Bytes.LongLength > ChatImageFormat.MaxImageBytes
                    || image.Attachment.MediaType != kind.Value.MediaType
                    || image.Attachment.Bytes != image.Bytes.LongLength
                    || Path.GetFileName(image.Attachment.File) != image.Attachment.File)
                    return null;
            }
            return payload;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
