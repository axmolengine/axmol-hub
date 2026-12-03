using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AxmolHub.Core;

/// <summary>
/// Lightweight loopback-only HTTP/1.1 static preview server for local HTML and WASM/Emscripten builds.
/// Runs in-process with zero external tools or URL reservations, sends COOP/COEP headers required by
/// SharedArrayBuffer/pthreads and <c>application/wasm</c> MIME types, and disables caching so rebuilds
/// always load fresh assets.
/// </summary>
public sealed class LocalPreviewServer : IDisposable
{
    private readonly ConcurrentDictionary<string, HostedDirectory> _hosts = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Action<string>? _log;
    private volatile bool _disposed;

    public LocalPreviewServer(Action<string>? log = null) => _log = log;

    /// <summary>
    /// Ensures the directory containing <paramref name="fullFilePath"/> is served on loopback HTTP and
    /// returns the preview URL for that file (preserving any optional query/fragment suffix).
    /// </summary>
    public Uri ServeFile(string fullFilePath, string? queryAndFragment = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var full = Path.GetFullPath(fullFilePath);
        var directory = Path.GetDirectoryName(full)
            ?? throw new ArgumentException("File path has no parent directory.", nameof(fullFilePath));
        var fileName = Path.GetFileName(full);
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("File path has no file name.", nameof(fullFilePath));
        return ServeDirectory(directory, fileName, queryAndFragment);
    }

    /// <summary>
    /// Ensures <paramref name="fullDirectoryPath"/> is served on loopback HTTP and returns the URL for
    /// <paramref name="relativeEntry"/> inside it.
    /// </summary>
    public Uri ServeDirectory(string fullDirectoryPath, string relativeEntry = "", string? queryAndFragment = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var root = WorkspacePaths.CanonicalRoot(fullDirectoryPath) ?? Path.GetFullPath(fullDirectoryPath);
        var host = _hosts.GetOrAdd(root, static (dir, state) => new HostedDirectory(dir, state), _log);
        if (_disposed)
        {
            host.Dispose();
            throw new ObjectDisposedException(nameof(LocalPreviewServer));
        }

        var segments = relativeEntry
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var pathPart = "/" + string.Join('/', segments);
        var suffix = string.IsNullOrEmpty(queryAndFragment) ? "" : queryAndFragment;
        return new Uri($"http://127.0.0.1:{host.Port}{pathPart}{suffix}", UriKind.Absolute);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var entry in _hosts.Values)
            entry.Dispose();
        _hosts.Clear();
    }

    private sealed class HostedDirectory : IDisposable
    {
        private readonly string _root;
        private readonly WorkspaceSandbox _sandbox;
        private readonly WorkspaceGuards _guards = new(null, []);
        private readonly Action<string>? _log;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private volatile bool _disposed;

        internal int Port { get; }

        internal HostedDirectory(string root, Action<string>? log)
        {
            _root = root;
            _sandbox = WorkspaceSandbox.For(root);
            _log = log;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _log?.Invoke($"Local preview server listening on http://127.0.0.1:{Port}/");
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_stop.IsCancellationRequested) break;
                    continue;
                }
                _ = HandleClientAsync(client);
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
                    var requestLine = await ReadRequestLineAsync(stream, _stop.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(requestLine)) return;

                    var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        await WriteErrorAsync(stream, 400, "Bad Request", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var method = parts[0];
                    if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                        && !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteErrorAsync(stream, 405, "Method Not Allowed", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var rawTarget = parts[1];
                    var queryIndex = rawTarget.IndexOfAny(['?', '#']);
                    var rawPath = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;
                    var decodedPath = DecodePath(rawPath);
                    if (decodedPath is null)
                    {
                        await WriteErrorAsync(stream, 400, "Bad Request", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var relative = decodedPath.TrimStart('/');
                    if (relative.Length == 0) relative = "index.html";

                    if (relative.Contains('\0') || Path.IsPathRooted(relative))
                    {
                        await WriteErrorAsync(stream, 403, "Forbidden", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var resolved = WorkspacePaths.ResolveRead(_sandbox, relative, _guards);
                    if (!resolved.IsAllowed || string.IsNullOrEmpty(resolved.Full))
                    {
                        await WriteErrorAsync(stream, 403, "Forbidden", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var filePath = resolved.Full;
                    if (Directory.Exists(filePath))
                    {
                        var indexCandidate = Path.Combine(filePath, "index.html");
                        var indexResolved = WorkspacePaths.ResolveRead(_sandbox, indexCandidate, _guards);
                        filePath = indexResolved.IsAllowed ? indexResolved.Full : "";
                    }

                    if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                    {
                        await WriteErrorAsync(stream, 404, "Not Found", _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var info = new FileInfo(filePath);
                    var contentType = ContentTypeFor(filePath);
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\n"
                        + $"Content-Type: {contentType}\r\n"
                        + $"Content-Length: {info.Length}\r\n"
                        + "Cache-Control: no-store\r\n"
                        + "Cross-Origin-Opener-Policy: same-origin\r\n"
                        + "Cross-Origin-Embedder-Policy: require-corp\r\n"
                        + "Cross-Origin-Resource-Policy: same-origin\r\n"
                        + "Connection: close\r\n\r\n");
                    await stream.WriteAsync(header, _stop.Token).ConfigureAwait(false);

                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && info.Length > 0)
                    {
                        await using var file = new FileStream(
                            filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                            bufferSize: 64 * 1024, useAsync: true);
                        await file.CopyToAsync(stream, 64 * 1024, _stop.Token).ConfigureAwait(false);
                    }
                    await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                    .ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0 || lineEnd >= 0 && total >= buffer.Length)
                    return lineEnd >= 0 ? text[..lineEnd] : text;
            }
            if (total == 0) return null;
            var fallback = Encoding.ASCII.GetString(buffer, 0, total);
            var end = fallback.IndexOf("\r\n", StringComparison.Ordinal);
            return end >= 0 ? fallback[..end] : fallback;
        }

        private static string? DecodePath(string rawPath)
        {
            try
            {
                var unescaped = Uri.UnescapeDataString(rawPath);
                if (unescaped.Contains('\0')) return null;
                var normalized = unescaped.Replace('\\', '/');
                foreach (var segment in normalized.Split('/'))
                {
                    if (segment == "..") return null;
                }
                return normalized;
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        private static async Task WriteErrorAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetBytes($"{code} {reason}\n");
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {code} {reason}\r\n"
                + "Content-Type: text/plain; charset=utf-8\r\n"
                + $"Content-Length: {body.Length}\r\n"
                + "Cache-Control: no-store\r\n"
                + "Connection: close\r\n\r\n");
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            try { _listener.Stop(); }
            catch (SocketException) { }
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
