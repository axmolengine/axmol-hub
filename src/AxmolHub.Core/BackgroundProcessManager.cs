using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace AxmolHub.Core;

internal sealed record BackgroundStartRequest(
    string? WorkspaceRoot, string WorkingDirectory, string Command,
    int ReadyPort, string? ReadyPattern, TimeSpan ReadyTimeout,
    IReadOnlyList<string> SensitiveValues, IReadOnlyDictionary<string, string>? EnvironmentOverrides,
    Action<string>? OnLine, Action<string>? Log);

internal sealed record BackgroundStartResult(
    bool Ok, string? ProcessId, int? Pid, int? ExitCode, string Output, string? Error, string? ReadyReason = null);

internal sealed record BackgroundProcessInfo(
    string ProcessId, int? Pid, string Command, bool Running, int? ExitCode, int? ReadyPort);

/// <summary>
/// Manages long-running background shell processes (dev servers, watchers) started via
/// <c>run_command(background=true)</c>. Reuses <see cref="ProcessRunner.CreateStartInfoAsync"/> and
/// <see cref="ProcessRunner.StopTree"/> so shell/environment/PATH and tree-kill rules stay in one place.
/// </summary>
public sealed class BackgroundProcessManager : IDisposable
{
    public const int MaxActivePerWorkspace = 8;
    public const int DefaultReadyTimeoutSeconds = 15;
    public const int MaxReadyTimeoutSeconds = 60;
    public const int DefaultTailLines = 80;
    public const int MaxTailLines = 400;
    private const int MaxBufferedLines = 400;
    private const int MaxLineLength = 2000;
    private static readonly TimeSpan DefaultGraceWait = TimeSpan.FromMilliseconds(1500);
    private static readonly string[] AutoReadyHints =
        ["now listening", "listening on", "listening at", "serving http", "http://127.0.0.1:", "http://localhost:", "ready in ", "local:"];

    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new(StringComparer.Ordinal);
    private int _nextId;
    private volatile bool _disposed;

    internal async Task<BackgroundStartResult> StartAsync(BackgroundStartRequest req, CancellationToken ct)
    {
        if (_disposed) return new(false, null, null, null, "", "Background process manager is no longer available.");
        var key = WorkspacePaths.CanonicalRoot(req.WorkspaceRoot) ?? "";
        var active = _processes.Values.Count(p => p.WorkspaceKey == key && p.IsRunning);
        if (active >= MaxActivePerWorkspace)
            return new(false, null, null, null, "",
                $"Too many background processes are running in this workspace ({active}/{MaxActivePerWorkspace}). Stop one with background_process(action='stop') first.");

        var shell = CommandShells.ForCurrent();
        Process process;
        try
        {
            var start = await ProcessRunner.CreateStartInfoAsync(
                shell.Executable, shell.ArgumentsFor(req.Command), req.WorkingDirectory,
                overrides: req.EnvironmentOverrides, cancellation: ct).ConfigureAwait(false);
            process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start '{shell.Executable}'.");
        }
        catch (Exception ex)
        {
            return new(false, null, null, null, "", $"Could not start background command: {ex.Message}");
        }
        try { process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }

        var id = "bg:" + Interlocked.Increment(ref _nextId);
        var managed = new ManagedProcess(id, key, req.Command, process,
            req.ReadyPort > 0 ? req.ReadyPort : null,
            string.IsNullOrWhiteSpace(req.ReadyPattern) ? null : req.ReadyPattern.Trim(),
            SecretRedaction.Prepare(req.SensitiveValues), req.OnLine, req.Log);
        _processes[id] = managed;
        req.Log?.Invoke($"Background process {id} (pid {managed.Pid}) started: {req.Command}");
        managed.StartReaders();

        var wait = req.ReadyTimeout <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(DefaultReadyTimeoutSeconds)
            : TimeSpan.FromSeconds(Math.Clamp(req.ReadyTimeout.TotalSeconds, 1, MaxReadyTimeoutSeconds));
        var reason = await WaitForReadinessAsync(managed, wait, ct).ConfigureAwait(false);
        var output = managed.SnapshotOutput(DefaultTailLines);
        if (!managed.IsRunning)
            return new(false, id, managed.Pid, managed.ExitCode, output,
                $"Background process exited during startup with exit code {managed.ExitCode?.ToString() ?? "unknown"}.");
        return new(true, id, managed.Pid, null, output, null, reason);
    }

    internal IReadOnlyList<BackgroundProcessInfo> List(string? workspaceRoot)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        return _processes.Values.Where(p => p.WorkspaceKey == key).OrderBy(p => p.StartedUtc)
            .Select(p => new BackgroundProcessInfo(p.Id, p.Pid, p.Command, p.IsRunning, p.ExitCode, p.ReadyPort))
            .ToArray();
    }

    internal (bool Ok, BackgroundProcessInfo? Info, string Output, string? Error) ReadLogs(string? workspaceRoot, string id, int tailLines)
    {
        if (!TryGetOwned(workspaceRoot, id, out var p))
            return (false, null, "", $"Background process '{id}' was not found in this workspace.");
        return (true, new(p.Id, p.Pid, p.Command, p.IsRunning, p.ExitCode, p.ReadyPort),
            p.SnapshotOutput(Math.Clamp(tailLines, 1, MaxTailLines)), null);
    }

    internal (bool Ok, int Count, bool SurvivedKill, string? Error) Stop(string? workspaceRoot, string? id)
    {
        if (id is not null)
        {
            if (!TryGetOwned(workspaceRoot, id, out var one))
                return (false, 0, false, $"Background process '{id}' was not found in this workspace.");
            var survived = one.StopAndDispose();
            _processes.TryRemove(id, out _);
            return (true, 1, survived, null);
        }
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        int count = 0;
        var survivedAny = false;
        foreach (var p in _processes.Values.Where(p => p.WorkspaceKey == key).ToArray())
        {
            survivedAny |= p.StopAndDispose();
            if (_processes.TryRemove(p.Id, out _)) count++;
        }
        return (true, count, survivedAny, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var p in _processes.Values) p.StopAndDispose();
        _processes.Clear();
    }

    private bool TryGetOwned(string? workspaceRoot, string id, out ManagedProcess managed)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        return _processes.TryGetValue(id, out managed!) && managed.WorkspaceKey == key;
    }

    private static async Task<string> WaitForReadinessAsync(ManagedProcess p, TimeSpan timeout, CancellationToken ct)
    {
        var hasExplicit = p.ReadyPort is > 0 || p.ReadyPattern is { Length: > 0 };
        var effectiveWait = hasExplicit ? timeout : (timeout < DefaultGraceWait ? timeout : DefaultGraceWait);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(effectiveWait);
        var token = deadline.Token;
        var portTask = p.ReadyPort is { } port ? PollLoopbackPortAsync(port, token) : null;
        var tasks = new List<Task> { p.ExitedTask, Task.Delay(Timeout.Infinite, token) };
        if (p.PatternMatchedTask is { } pat) tasks.Add(pat);
        if (portTask is not null) tasks.Add(portTask);
        try
        {
            var winner = await Task.WhenAny(tasks).ConfigureAwait(false);
            if (ReferenceEquals(winner, p.ExitedTask)) { await p.DrainShortAsync().ConfigureAwait(false); return "exited"; }
            if (portTask is not null && ReferenceEquals(winner, portTask) && await portTask.ConfigureAwait(false))
                return $"port {p.ReadyPort} is listening";
            if (p.PatternMatchedTask is not null && ReferenceEquals(winner, p.PatternMatchedTask))
                return p.ReadyPattern is { Length: > 0 } patText ? $"output matched '{patText}'" : "server listening banner detected";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return hasExplicit
            ? $"still running after {(int)effectiveWait.TotalSeconds}s (readiness condition not yet observed)"
            : "running";
    }

    private static async Task<bool> PollLoopbackPortAsync(int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (await TryConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false)
                || await TryConnectAsync(IPAddress.IPv6Loopback, port, ct).ConfigureAwait(false))
                return true;
            try { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    private static async Task<bool> TryConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(250);
            await client.ConnectAsync(address, port, attempt.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception) { return false; }
    }

    private sealed class ManagedProcess(
        string id, string workspaceKey, string command, Process process,
        int? readyPort, string? readyPattern, IReadOnlyList<string> preparedSecrets,
        Action<string>? onLine, Action<string>? log)
    {
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private readonly TaskCompletionSource<bool>? _patternSignal = readyPattern is { Length: > 0 } || readyPort is null
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        private Task? _stdoutTask, _stderrTask;
        private int _stopped;

        internal string Id { get; } = id;
        internal string WorkspaceKey { get; } = workspaceKey;
        internal string Command { get; } = command;
        internal int? Pid { get; } = Safe(() => process.Id);
        internal int? ReadyPort { get; } = readyPort;
        internal string? ReadyPattern { get; } = readyPattern;
        internal DateTime StartedUtc { get; } = DateTime.UtcNow;
        internal Task ExitedTask { get; } = process.WaitForExitAsync();
        internal Task<bool>? PatternMatchedTask => _patternSignal?.Task;
        internal bool IsRunning => Volatile.Read(ref _stopped) == 0 && Safe(() => !process.HasExited) == true;
        internal int? ExitCode => Safe(() => process.HasExited ? process.ExitCode : (int?)null);

        internal void StartReaders()
        {
            _stdoutTask = PumpAsync(process.StandardOutput, isError: false);
            _stderrTask = PumpAsync(process.StandardError, isError: true);
        }

        private async Task PumpAsync(StreamReader reader, bool isError)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } raw)
                {
                    var line = SecretRedaction.RedactPrepared(TextEol.ToLf(raw), preparedSecrets);
                    if (line.Length > MaxLineLength) line = line[..MaxLineLength] + "…";
                    var entry = isError ? "[stderr] " + line : line;
                    lock (_gate)
                    {
                        _lines.Enqueue(entry);
                        while (_lines.Count > MaxBufferedLines) _lines.Dequeue();
                    }
                    log?.Invoke($"[{Id}] {entry}");
                    onLine?.Invoke(entry);
                    if (_patternSignal is { Task.IsCompleted: false }
                        && (ReadyPattern is { Length: > 0 } pat
                            ? line.Contains(pat, StringComparison.OrdinalIgnoreCase)
                            : AutoReadyHints.Any(h => line.Contains(h, StringComparison.OrdinalIgnoreCase))))
                        _patternSignal.TrySetResult(true);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException) { }
        }

        internal Task DrainShortAsync()
            => Task.WhenAny(Task.WhenAll(_stdoutTask ?? Task.CompletedTask, _stderrTask ?? Task.CompletedTask), Task.Delay(250));

        internal string SnapshotOutput(int tailLines)
        {
            lock (_gate)
                return _lines.Count == 0 ? "" : string.Join('\n', _lines.Count <= tailLines ? _lines : _lines.Skip(_lines.Count - tailLines));
        }

        internal bool StopAndDispose()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return false;
            var survived = false;
            try { survived = !ProcessRunner.StopTree(process); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            finally
            {
                log?.Invoke($"Background process {Id} (pid {Pid}) stopped (survived={survived})");
                try { process.Dispose(); } catch (Exception) { }
            }
            return survived;
        }

        private static T? Safe<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return default; }
        }
    }
}
