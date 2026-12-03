using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AxmolHub.Core;

/// <summary>Request to launch a managed background shell process (such as a local dev server).</summary>
public sealed record BackgroundProcessStartRequest(
    string? WorkspaceRoot,
    string WorkingDirectory,
    string Command,
    int ReadyPort,
    string? ReadyPattern,
    TimeSpan ReadyTimeout,
    IReadOnlyList<string> SensitiveValues,
    IReadOnlyDictionary<string, string>? EnvironmentOverrides = null,
    Action<string>? OnLine = null,
    Action<string>? Log = null);

/// <summary>Outcome of launching a managed background process.</summary>
public sealed record BackgroundProcessStartResult(
    bool Ok,
    string? ProcessId,
    int? Pid,
    bool Running,
    bool Ready,
    int? ExitCode,
    string Output,
    string? Error,
    string? ReadyReason = null);

/// <summary>Summary of one managed background process.</summary>
public sealed record BackgroundProcessSummary(
    string ProcessId,
    int? Pid,
    string Command,
    string WorkingDirectory,
    bool Running,
    int? ExitCode,
    DateTime StartedUtc,
    int? ReadyPort);

/// <summary>Recent log lines captured from a managed background process.</summary>
public sealed record BackgroundProcessLogsResult(
    bool Ok,
    string? ProcessId,
    int? Pid,
    bool Running,
    int? ExitCode,
    string Output,
    string? Error);

/// <summary>Outcome of stopping one or more managed background processes.</summary>
public sealed record BackgroundProcessStopResult(
    bool Ok,
    int StoppedCount,
    bool SurvivedKill,
    string? Output,
    string? Error);

/// <summary>
/// Manages long-running background shell processes (dev servers, preview hosts, watchers) started by the
/// assistant through <c>run_command(background=true)</c>. Unlike foreground commands, these processes never
/// trigger idle-silence stall prompts, expose live logs and explicit stop controls, and are terminated cleanly
/// when Hub exits.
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
    [
        "now listening",
        "listening on",
        "listening at",
        "serving http",
        "http://127.0.0.1:",
        "http://localhost:",
        "https://127.0.0.1:",
        "https://localhost:",
        "ready in ",
        "local:",
    ];

    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new(StringComparer.Ordinal);
    private int _nextId;
    private volatile bool _disposed;

    public async Task<BackgroundProcessStartResult> StartAsync(
        BackgroundProcessStartRequest request,
        CancellationToken cancellationToken)
    {
        if (_disposed)
            return new BackgroundProcessStartResult(false, null, null, false, false, null, "",
                "Background process manager is no longer available.");

        var workspaceKey = WorkspacePaths.CanonicalRoot(request.WorkspaceRoot) ?? "";
        var runningCount = _processes.Values.Count(p => p.WorkspaceKey == workspaceKey && p.IsRunning);
        if (runningCount >= MaxActivePerWorkspace)
        {
            return new BackgroundProcessStartResult(false, null, null, false, false, null, "",
                $"Too many background processes are already running in this workspace ({runningCount}/{MaxActivePerWorkspace}). "
                + "Stop an unused one with background_process(action='stop') first.");
        }

        await HostEnvironment.EnsureAsync(cancellationToken).ConfigureAwait(false);
        var shell = CommandShells.ForCurrent();
        var start = new ProcessStartInfo(shell.Executable)
        {
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in shell.ArgumentsFor(request.Command))
            start.ArgumentList.Add(arg);
        if (!OperatingSystem.IsWindows())
            HostEnvironment.ApplyTo(start.Environment);
        if (request.EnvironmentOverrides is not null)
        {
            foreach (var entry in request.EnvironmentOverrides)
                start.Environment[entry.Key] = entry.Value;
        }
        if (!OperatingSystem.IsWindows() && !shell.Executable.Contains(Path.DirectorySeparatorChar))
        {
            start.Environment.TryGetValue("PATH", out var childPath);
            start.FileName = CommandShells.Resolve(shell.Executable, childPath)
                ?? throw new System.ComponentModel.Win32Exception(2, $"Executable '{shell.Executable}' was not found in the child process PATH.");
        }

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new InvalidOperationException($"Failed to start shell '{shell.Executable}'.");
        }
        catch (Exception ex)
        {
            return new BackgroundProcessStartResult(false, null, null, false, false, null, "",
                $"Could not start background command: {ex.Message}");
        }

        try { process.StandardInput.Close(); }
        catch (IOException) { }
        catch (InvalidOperationException) { }

        var id = "bg:" + Interlocked.Increment(ref _nextId);
        var managed = new ManagedProcess(
            id,
            workspaceKey,
            request.Command,
            request.WorkingDirectory,
            process,
            request.ReadyPort > 0 ? request.ReadyPort : null,
            string.IsNullOrWhiteSpace(request.ReadyPattern) ? null : request.ReadyPattern.Trim(),
            request.SensitiveValues,
            request.OnLine,
            request.Log);

        _processes[id] = managed;
        request.Log?.Invoke($"Background process {id} (pid {managed.Pid}) started: {request.Command}");
        managed.StartReaders();

        var readyTimeout = request.ReadyTimeout <= TimeSpan.Zero
            ? TimeSpan.FromSeconds(DefaultReadyTimeoutSeconds)
            : TimeSpan.FromSeconds(Math.Clamp(request.ReadyTimeout.TotalSeconds, 1, MaxReadyTimeoutSeconds));

        var (ready, readyReason) = await WaitForReadinessAsync(managed, readyTimeout, cancellationToken)
            .ConfigureAwait(false);

        var output = managed.SnapshotOutput(DefaultTailLines);
        if (!managed.IsRunning)
        {
            var exitCode = managed.ExitCode;
            return new BackgroundProcessStartResult(
                Ok: false,
                ProcessId: id,
                Pid: managed.Pid,
                Running: false,
                Ready: false,
                ExitCode: exitCode,
                Output: output,
                Error: $"Background process exited during startup with exit code {exitCode?.ToString() ?? "unknown"}.");
        }

        return new BackgroundProcessStartResult(
            Ok: true,
            ProcessId: id,
            Pid: managed.Pid,
            Running: true,
            Ready: ready,
            ExitCode: null,
            Output: output,
            Error: null,
            ReadyReason: readyReason);
    }

    public IReadOnlyList<BackgroundProcessSummary> List(string? workspaceRoot)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        return _processes.Values
            .Where(p => p.WorkspaceKey == key)
            .OrderBy(p => p.StartedUtc)
            .Select(p => new BackgroundProcessSummary(
                p.Id, p.Pid, p.Command, p.WorkingDirectory, p.IsRunning, p.ExitCode, p.StartedUtc, p.ReadyPort))
            .ToArray();
    }

    public BackgroundProcessLogsResult ReadLogs(string? workspaceRoot, string processId, int tailLines)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        if (!_processes.TryGetValue(processId, out var managed) || managed.WorkspaceKey != key)
            return new BackgroundProcessLogsResult(false, processId, null, false, null, "",
                $"Background process '{processId}' was not found in this workspace.");

        var clamped = Math.Clamp(tailLines, 1, MaxTailLines);
        return new BackgroundProcessLogsResult(
            true,
            managed.Id,
            managed.Pid,
            managed.IsRunning,
            managed.ExitCode,
            managed.SnapshotOutput(clamped),
            null);
    }

    public BackgroundProcessStopResult Stop(string? workspaceRoot, string processId)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        if (!_processes.TryGetValue(processId, out var managed) || managed.WorkspaceKey != key)
            return new BackgroundProcessStopResult(false, 0, false, null,
                $"Background process '{processId}' was not found in this workspace.");

        var (survived, output) = managed.StopAndDispose();
        _processes.TryRemove(processId, out _);
        return new BackgroundProcessStopResult(true, 1, survived, output, null);
    }

    public BackgroundProcessStopResult StopAll(string? workspaceRoot)
    {
        var key = WorkspacePaths.CanonicalRoot(workspaceRoot) ?? "";
        var targets = _processes.Values.Where(p => p.WorkspaceKey == key).ToArray();
        var stopped = 0;
        var survivedAny = false;
        foreach (var managed in targets)
        {
            var (survived, _) = managed.StopAndDispose();
            survivedAny |= survived;
            if (_processes.TryRemove(managed.Id, out _))
                stopped++;
        }
        return new BackgroundProcessStopResult(true, stopped, survivedAny, null, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var managed in _processes.Values)
            managed.StopAndDispose();
        _processes.Clear();
    }

    private static async Task<(bool Ready, string? Reason)> WaitForReadinessAsync(
        ManagedProcess managed,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var hasExplicitCondition = managed.ReadyPort is > 0 || managed.ReadyPattern is { Length: > 0 };
        var effectiveWait = hasExplicitCondition
            ? timeout
            : (timeout < DefaultGraceWait ? timeout : DefaultGraceWait);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(effectiveWait);
        var token = deadline.Token;

        var exitTask = managed.ExitedTask;
        var patternTask = managed.PatternMatchedTask;
        var portTask = managed.ReadyPort is { } port
            ? PollLoopbackPortAsync(port, token)
            : null;

        try
        {
            var candidates = new List<Task> { exitTask };
            if (patternTask is not null) candidates.Add(patternTask);
            if (portTask is not null) candidates.Add(portTask);

            var delayTask = Task.Delay(Timeout.Infinite, token);
            candidates.Add(delayTask);

            var winner = await Task.WhenAny(candidates).ConfigureAwait(false);
            if (ReferenceEquals(winner, exitTask))
            {
                await managed.DrainShortAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                return (false, "exited");
            }
            if (portTask is not null && ReferenceEquals(winner, portTask) && await portTask.ConfigureAwait(false))
                return (true, $"port {managed.ReadyPort} is listening");
            if (patternTask is not null && ReferenceEquals(winner, patternTask))
                return (true, managed.ReadyPattern is { Length: > 0 } p
                    ? $"output matched '{p}'"
                    : "server listening banner detected");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Readiness wait elapsed while the process is still running.
        }

        cancellationToken.ThrowIfCancellationRequested();
        return hasExplicitCondition
            ? (false, $"still running after {(int)effectiveWait.TotalSeconds}s (readiness condition not yet observed)")
            : (true, "running");
    }

    private static async Task<bool> PollLoopbackPortAsync(int port, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (await TryConnectLoopbackAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false)
                || await TryConnectLoopbackAsync(IPAddress.IPv6Loopback, port, cancellationToken).ConfigureAwait(false))
                return true;
            try
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    private static async Task<bool> TryConnectLoopbackAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(250);
            await client.ConnectAsync(address, port, attempt.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class ManagedProcess
    {
        private readonly Process _process;
        private readonly IReadOnlyList<string> _sensitiveValues;
        private readonly Action<string>? _onLine;
        private readonly Action<string>? _log;
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private readonly TaskCompletionSource<bool>? _patternSignal;
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private int _stopped;

        internal string Id { get; }
        internal string WorkspaceKey { get; }
        internal string Command { get; }
        internal string WorkingDirectory { get; }
        internal int? Pid { get; }
        internal int? ReadyPort { get; }
        internal string? ReadyPattern { get; }
        internal DateTime StartedUtc { get; } = DateTime.UtcNow;
        internal Task ExitedTask { get; }
        internal Task<bool>? PatternMatchedTask => _patternSignal?.Task;

        internal bool IsRunning
        {
            get
            {
                if (Volatile.Read(ref _stopped) != 0) return false;
                try { return !_process.HasExited; }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return false; }
            }
        }

        internal int? ExitCode
        {
            get
            {
                try { return _process.HasExited ? _process.ExitCode : null; }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return null; }
            }
        }

        internal ManagedProcess(
            string id,
            string workspaceKey,
            string command,
            string workingDirectory,
            Process process,
            int? readyPort,
            string? readyPattern,
            IReadOnlyList<string> sensitiveValues,
            Action<string>? onLine,
            Action<string>? log)
        {
            Id = id;
            WorkspaceKey = workspaceKey;
            Command = command;
            WorkingDirectory = workingDirectory;
            _process = process;
            ReadyPort = readyPort;
            ReadyPattern = readyPattern;
            _sensitiveValues = sensitiveValues;
            _onLine = onLine;
            _log = log;
            Pid = SafePid(process);
            ExitedTask = process.WaitForExitAsync();
            if (readyPattern is { Length: > 0 } || readyPort is null)
                _patternSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal void StartReaders()
        {
            _stdoutTask = PumpAsync(_process.StandardOutput, isError: false);
            _stderrTask = PumpAsync(_process.StandardError, isError: true);
        }

        private async Task PumpAsync(StreamReader reader, bool isError)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } raw)
                {
                    var line = SecretRedaction.Redact(TextEol.ToLf(raw), _sensitiveValues);
                    if (line.Length > MaxLineLength) line = line[..MaxLineLength] + "…";
                    var entry = isError ? "[stderr] " + line : line;
                    lock (_gate)
                    {
                        _lines.Enqueue(entry);
                        while (_lines.Count > MaxBufferedLines) _lines.Dequeue();
                    }
                    _log?.Invoke($"[{Id}] {entry}");
                    _onLine?.Invoke(entry);
                    CheckReadyLine(line);
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }

        private void CheckReadyLine(string line)
        {
            if (_patternSignal is null || _patternSignal.Task.IsCompleted) return;
            if (ReadyPattern is { Length: > 0 } explicitPattern)
            {
                if (line.Contains(explicitPattern, StringComparison.OrdinalIgnoreCase))
                    _patternSignal.TrySetResult(true);
                return;
            }
            foreach (var hint in AutoReadyHints)
            {
                if (line.Contains(hint, StringComparison.OrdinalIgnoreCase))
                {
                    _patternSignal.TrySetResult(true);
                    return;
                }
            }
        }

        internal async Task DrainShortAsync(TimeSpan grace)
        {
            var tasks = new List<Task>(2);
            if (_stdoutTask is not null) tasks.Add(_stdoutTask);
            if (_stderrTask is not null) tasks.Add(_stderrTask);
            if (tasks.Count == 0) return;
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(grace)).ConfigureAwait(false);
        }

        internal string SnapshotOutput(int tailLines)
        {
            lock (_gate)
            {
                if (_lines.Count == 0) return "";
                if (_lines.Count <= tailLines) return string.Join('\n', _lines);
                return string.Join('\n', _lines.Skip(_lines.Count - tailLines));
            }
        }

        internal (bool SurvivedKill, string Output) StopAndDispose()
        {
            var output = SnapshotOutput(DefaultTailLines);
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return (false, output);
            var survived = false;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    survived = !_process.WaitForExit((int)ProcessRunner.KillGrace.TotalMilliseconds);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // Process already exited.
            }
            finally
            {
                _log?.Invoke($"Background process {Id} (pid {Pid}) stopped (survived={survived})");
                try { _process.Dispose(); }
                catch (Exception) { }
            }
            return (survived, output);
        }

        private static int? SafePid(Process process)
        {
            try { return process.Id; }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return null; }
        }
    }
}
