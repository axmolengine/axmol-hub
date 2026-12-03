using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AxmolHub.Core;

/// <summary>
/// Loopback-only HTTP/1.1 static preview server for local HTML and WASM/Emscripten builds.
/// Reuses one ephemeral port per directory, sends <c>application/wasm</c> MIME and COOP/COEP headers
/// for <c>SharedArrayBuffer</c>/pthreads, disables caching, and confines all reads inside the served root.
/// </summary>
public sealed class LocalPreviewServer(Action<string>? log = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, HostedDirectory> _hosts = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private volatile bool _disposed;

    public Uri ServeFile(string fullFilePath, string? queryAndFragment = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var full = Path.GetFullPath(fullFilePath);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("File path has no parent directory.", nameof(fullFilePath));
        var fileName = Path.GetFileName(full);
        if (string.IsNullOrEmpty(fileName)) throw new ArgumentException("File path has no file name.", nameof(fullFilePath));

        var root = WorkspacePaths.CanonicalRoot(directory) ?? directory;
        var host = _hosts.GetOrAdd(root, static (dir, sink) => new HostedDirectory(dir, sink), log);
        if (_disposed) { host.Dispose(); throw new ObjectDisposedException(nameof(LocalPreviewServer)); }
        return new Uri($"http://127.0.0.1:{host.Port}/{Uri.EscapeDataString(fileName)}{queryAndFragment ?? ""}", UriKind.Absolute);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var entry in _hosts.Values) entry.Dispose();
        _hosts.Clear();
    }

    private sealed class HostedDirectory : IDisposable
    {
        private readonly WorkspaceSandbox _sandbox;
        private readonly WorkspaceGuards _guards = new(null, []);
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private volatile bool _disposed;

        internal int Port { get; }

        internal HostedDirectory(string root, Action<string>? log)
        {
            _sandbox = WorkspaceSandbox.For(root);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            log?.Invoke($"Local preview server listening on http://127.0.0.1:{Port}/");
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try { _ = HandleClientAsync(await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false)); }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { break; }
                catch (SocketException) when (!_stop.IsCancellationRequested) { }
                catch (SocketException) { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 15000;
                try
                {
                    await using var stream = client.GetStream();
                    var line = await ReadRequestLineAsync(stream, _stop.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line)) return;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) { await WriteStatusAsync(stream, 400, "Bad Request", _stop.Token).ConfigureAwait(false); return; }

                    var method = parts[0];
                    if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase) && !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                    { await WriteStatusAsync(stream, 405, "Method Not Allowed", _stop.Token).ConfigureAwait(false); return; }

                    var rawTarget = parts[1];
                    var split = rawTarget.IndexOfAny(['?', '#']);
                    var decoded = DecodeRelativePath(split >= 0 ? rawTarget[..split] : rawTarget);
                    if (decoded is null) { await WriteStatusAsync(stream, 403, "Forbidden", _stop.Token).ConfigureAwait(false); return; }

                    var resolved = WorkspacePaths.ResolveRead(_sandbox, decoded.Length == 0 ? "index.html" : decoded, _guards);
                    if (!resolved.IsAllowed || string.IsNullOrEmpty(resolved.Full))
                    { await WriteStatusAsync(stream, 403, "Forbidden", _stop.Token).ConfigureAwait(false); return; }

                    var filePath = resolved.Full;
                    if (Directory.Exists(filePath))
                    {
                        var index = WorkspacePaths.ResolveRead(_sandbox, Path.Combine(filePath, "index.html"), _guards);
                        filePath = index.IsAllowed ? index.Full : "";
                    }
                    if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                    { await WriteStatusAsync(stream, 404, "Not Found", _stop.Token).ConfigureAwait(false); return; }

                    var info = new FileInfo(filePath);
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: {ContentTypeFor(filePath)}\r\nContent-Length: {info.Length}\r\n"
                        + "Cache-Control: no-store\r\nCross-Origin-Opener-Policy: same-origin\r\n"
                        + "Cross-Origin-Embedder-Policy: require-corp\r\nCross-Origin-Resource-Policy: same-origin\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, _stop.Token).ConfigureAwait(false);
                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && info.Length > 0)
                    {
                        await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
                        await file.CopyToAsync(stream, 64 * 1024, _stop.Token).ConfigureAwait(false);
                    }
                    await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
            }
        }

        private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[4096];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                if (lineEnd >= 0 && (text.Contains("\r\n\r\n", StringComparison.Ordinal) || total >= buffer.Length))
                    return text[..lineEnd];
            }
            if (total == 0) return null;
            var fallback = Encoding.ASCII.GetString(buffer, 0, total);
            var end = fallback.IndexOf("\r\n", StringComparison.Ordinal);
            return end >= 0 ? fallback[..end] : fallback;
        }

        private static string? DecodeRelativePath(string rawPath)
        {
            try
            {
                var unescaped = Uri.UnescapeDataString(rawPath).Replace('\\', '/');
                if (unescaped.Contains('\0') || unescaped.Split('/').Any(s => s == "..")) return null;
                var rel = unescaped.TrimStart('/');
                return Path.IsPathRooted(rel) ? null : rel;
            }
            catch (UriFormatException) { return null; }
        }

        private static async Task WriteStatusAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetBytes($"{code} {reason}\n");
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            try { _listener.Stop(); } catch (SocketException) { }
            _stop.Dispose();
        }
    }

    public static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".xhtml" => "application/xhtml+xml; charset=utf-8",
        ".js" or ".mjs" or ".cjs" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".wasm" => "application/wasm",
        ".json" or ".map" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".txt" or ".xml" or ".glsl" or ".vert" or ".frag" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };
}
