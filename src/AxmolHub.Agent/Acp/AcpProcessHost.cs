using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AxmolHub.Core;

namespace AxmolHub.Agent.Acp;

/// <summary>
/// Spawns and manages one local ACP CLI subprocess (<c>stdio</c> NDJSON JSON-RPC 2.0),
/// performs the <c>initialize</c> handshake, and retains bounded <c>stderr</c> diagnostics.
/// Never reads, caches, or transmits user OAuth tokens.
/// </summary>
public sealed class AcpProcessHost : IAsyncDisposable
{
    private const int MaxStderrChars = 8192;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Serializes launches and auth control operations per resolved CLI executable so overlapping
    /// subprocesses never race on shared local credential files or rotating OAuth refresh tokens.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ExecutableGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class GateReleaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private static async Task<IDisposable> AcquireExecutableGateAsync(string resolvedExecutable, CancellationToken cancellationToken)
    {
        var gate = ExecutableGates.GetOrAdd(resolvedExecutable, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateReleaser(gate);
    }

    private readonly Process _process;
    private readonly StringBuilder _stderr;
    private readonly object _stderrLock;
    private readonly Task _stderrPump;
    private readonly AcpJsonRpcConnection _connection;
    private int _disposed;

    private AcpProcessHost(
        Process process,
        AcpJsonRpcConnection connection,
        AcpInitializeResult init,
        StringBuilder stderr,
        object stderrLock,
        Task stderrPump)
    {
        _process = process;
        _connection = connection;
        InitializeResult = init;
        _stderr = stderr;
        _stderrLock = stderrLock;
        _stderrPump = stderrPump;
    }

    public AcpJsonRpcConnection Connection => _connection;
    public AcpInitializeResult InitializeResult { get; }
    public bool IsAlive => _disposed == 0 && !_connection.IsClosed && !HasProcessExited();
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    public string StderrTail
    {
        get
        {
            lock (_stderrLock) return _stderr.ToString().Trim();
        }
    }

    /// <summary>
    /// Resolves an ACP CLI executable name or explicit path across PATH and common Node/Homebrew
    /// global install directories without launching a shell.
    /// </summary>
    public static string? ResolveExecutable(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0) return null;

        if (Path.IsPathRooted(trimmed) || trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
            return ProbeCandidate(trimmed);

        var searchDirs = new List<string>();
        var pathEnv = HostEnvironment.PathValue;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            searchDirs.Add(dir.Trim());

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(appData)) searchDirs.Add(Path.Combine(appData, "npm"));
            if (!string.IsNullOrWhiteSpace(localAppData)) searchDirs.Add(Path.Combine(localAppData, "Programs"));
            if (!string.IsNullOrWhiteSpace(home)) searchDirs.Add(Path.Combine(home, ".volta", "bin"));
        }
        else
        {
            searchDirs.Add("/opt/homebrew/bin");
            searchDirs.Add("/usr/local/bin");
            if (!string.IsNullOrWhiteSpace(home))
            {
                searchDirs.Add(Path.Combine(home, ".local", "bin"));
                searchDirs.Add(Path.Combine(home, ".antigravity", "bin"));
                searchDirs.Add(Path.Combine(home, ".gemini", "antigravity", "bin"));
                searchDirs.Add(Path.Combine(home, ".npm-global", "bin"));
                searchDirs.Add(Path.Combine(home, ".volta", "bin"));
                searchDirs.Add(Path.Combine(home, ".asdf", "shims"));
                // Probe nvm-managed Node installs, newest directory name first.
                var nvmRoot = Path.Combine(home, ".nvm", "versions", "node");
                if (Directory.Exists(nvmRoot))
                {
                    try
                    {
                        foreach (var versionDir in Directory.EnumerateDirectories(nvmRoot)
                                     .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                            searchDirs.Add(Path.Combine(versionDir, "bin"));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !seen.Add(dir)) continue;
            var hit = ProbeCandidate(Path.Combine(dir, trimmed));
            if (hit is not null) return hit;
        }

        return null;
    }

    private static string? ProbeCandidate(string basePath)
    {
        if (OperatingSystem.IsWindows())
        {
            if (File.Exists(basePath) && !string.IsNullOrEmpty(Path.GetExtension(basePath)))
                return Path.GetFullPath(basePath);
            foreach (var ext in new[] { ".cmd", ".exe", ".bat" })
            {
                var withExt = basePath + ext;
                if (File.Exists(withExt)) return Path.GetFullPath(withExt);
            }
            return File.Exists(basePath) ? Path.GetFullPath(basePath) : null;
        }

        return File.Exists(basePath) ? Path.GetFullPath(basePath) : null;
    }

    private static void ApplyChildEnvironment(
        ProcessStartInfo startInfo,
        string resolvedExecutable,
        string? engineRoot,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        HostEnvironment.ApplyTo(startInfo.Environment);
        HostEnvironment.AppendPathDirectory(startInfo.Environment, Path.GetDirectoryName(resolvedExecutable));
        HostEnvironment.ApplyWorkspaceEngine(startInfo.Environment, engineRoot);
        if (extraEnv is null) return;
        foreach (var (key, value) in extraEnv)
        {
            if (!string.IsNullOrWhiteSpace(key) && value is not null)
                startInfo.Environment[key.Trim()] = value;
        }
    }

    private static ProcessStartInfo CreateProcessStartInfo(
        string resolvedExecutable,
        IReadOnlyList<string> args,
        string workingDirectory,
        bool redirectStandardInput,
        string? engineRoot = null,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        if (redirectStandardInput)
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        ApplyChildEnvironment(startInfo, resolvedExecutable, engineRoot, extraEnv);

        if (OperatingSystem.IsWindows()
            && (resolvedExecutable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || resolvedExecutable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(resolvedExecutable);
        }
        else
        {
            startInfo.FileName = resolvedExecutable;
        }

        foreach (var arg in args) startInfo.ArgumentList.Add(arg);
        return startInfo;
    }

    internal static async Task<(AiProviderAcp? Acp, string Command, string? ResolvedExecutable, string? Error)> TryPrepareAcpAsync(
        ModelProvider provider,
        bool includeInstallHint,
        CancellationToken cancellationToken)
    {
        if (!provider.IsAcp || provider.Acp is not { IsUsable: true } acp)
            return (null, string.Empty, null, "This provider is not configured as an ACP CLI agent.");

        await HostEnvironment.EnsureAsync(cancellationToken).ConfigureAwait(false);
        var command = provider.EffectiveAcpCommand;
        var resolved = ResolveExecutable(command);
        if (resolved is null)
        {
            var hint = includeInstallHint
                ? (acp.SetupUrl is { Length: > 0 } url
                    ? $"ACP CLI '{command}' was not found. Install it ({url}) or set its executable path in provider settings."
                    : $"ACP CLI '{command}' was not found on PATH. Install it or set its executable path in provider settings.")
                : $"ACP CLI '{command}' was not found.";
            if (!includeInstallHint
                || (!cancellationToken.IsCancellationRequested
                    && string.Equals(provider.EffectiveAcpCommand, command, StringComparison.Ordinal)))
            {
                provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.MissingCli, hint);
            }
            return (null, command, null, hint);
        }

        return (acp, command, resolved, null);
    }

    public static async Task<AcpProcessHost> StartAsync(
        string command,
        IReadOnlyList<string> args,
        string workingDirectory,
        bool enableFsCapabilities,
        CancellationToken cancellationToken = default,
        string? engineRoot = null,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        await HostEnvironment.EnsureAsync(cancellationToken).ConfigureAwait(false);
        var resolved = ResolveExecutable(command);
        if (resolved is null)
            throw new FileNotFoundException(
                $"ACP CLI executable '{command}' was not found on PATH or common install locations.",
                command);

        return await StartResolvedAsync(resolved, args, workingDirectory, enableFsCapabilities, cancellationToken, engineRoot, extraEnv)
            .ConfigureAwait(false);
    }

    internal static async Task<AcpProcessHost> StartResolvedAsync(
        string resolved,
        IReadOnlyList<string> args,
        string workingDirectory,
        bool enableFsCapabilities,
        CancellationToken cancellationToken = default,
        string? engineRoot = null,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        using var _ = await AcquireExecutableGateAsync(resolved, cancellationToken).ConfigureAwait(false);
        return await StartCoreAsync(resolved, args, workingDirectory, enableFsCapabilities, cancellationToken, engineRoot, extraEnv)
            .ConfigureAwait(false);
    }

    private static async Task<AcpProcessHost> StartCoreAsync(
        string resolved,
        IReadOnlyList<string> args,
        string workingDirectory,
        bool enableFsCapabilities,
        CancellationToken cancellationToken,
        string? engineRoot = null,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var cwd = ResolveWorkingDirectory(workingDirectory);

        var startInfo = CreateProcessStartInfo(resolved, args, cwd, redirectStandardInput: true, engineRoot, extraEnv);

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to launch ACP CLI '{resolved}'.");

        var stderrBuffer = new StringBuilder();
        var stderrGate = new object();
        string ReadStderr()
        {
            lock (stderrGate) return stderrBuffer.ToString().Trim();
        }

        var connection = new AcpJsonRpcConnection(process.StandardOutput, process.StandardInput, ReadStderr);

        // Pump stderr immediately so startup errors are captured even if initialize fails.
        var stderrTask = Task.Run(async () =>
        {
            try
            {
                var buffer = new char[1024];
                while (true)
                {
                    var n = await process.StandardError.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (n <= 0) break;
                    lock (stderrGate)
                    {
                        stderrBuffer.Append(buffer, 0, n);
                        if (stderrBuffer.Length > MaxStderrChars)
                            stderrBuffer.Remove(0, stderrBuffer.Length - MaxStderrChars);
                    }
                }
            }
            catch
            {
                // Process ended.
            }
        });

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(HandshakeTimeout);

            var initJson = await connection.SendRequestAsync(AcpProtocol.MethodInitialize, new
            {
                protocolVersion = AcpProtocol.ProtocolVersion,
                clientInfo = new AcpImplementationInfo("axmol-hub", "1.0.0", "Axmol Hub"),
                clientCapabilities = new AcpClientCapabilities(
                    Fs: enableFsCapabilities ? new AcpFsCapabilities(true, true) : new AcpFsCapabilities(false, false),
                    Terminal: false,
                    Session: new AcpSessionCapabilities(Notices: new { })),
            }, deadline.Token).ConfigureAwait(false);

            var init = AcpParsers.ParseInitializeResult(initJson);
            return new AcpProcessHost(process, connection, init, stderrBuffer, stderrGate, stderrTask);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            KillProcessTree(process);
            process.Dispose();
            throw;
        }
    }

    private static Task<AcpProcessHost> StartControlCoreAsync(
        AiProviderAcp acp,
        string resolved,
        CancellationToken cancellationToken,
        string? cwd = null)
        => StartCoreAsync(
            resolved,
            acp.Args,
            cwd ?? ResolveWorkingDirectory(),
            enableFsCapabilities: false,
            cancellationToken,
            extraEnv: acp.Env);

    internal static void RecordProbeStatus(
        ModelProvider provider,
        string command,
        AcpProbeStatus status,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested
            && string.Equals(provider.EffectiveAcpCommand, command, StringComparison.Ordinal))
        {
            provider.AcpStatus = status;
        }
    }

    internal static async Task<ModelCapabilityBatch> ProbeOnHostAsync(
        AcpProcessHost host,
        ModelProvider provider,
        string command,
        string probeCwd,
        CancellationToken cancellationToken)
    {
        var authHint = $"'{command}' is not signed in yet. Use browser sign-in below or run '{command}' in a terminal.";
        var supportsLogout = host.InitializeResult.AgentCapabilities.SupportsLogout;
        var models = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AcpSessionInfo? probedSession = null;

        // Try a lightweight session/new to read advertised model choices; if the CLI requires sign-in,
        // mark AuthRequired so SettingsPage can offer the standard ACP authenticate trigger.
        try
        {
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            var sessionJson = await host.Connection.SendRequestAsync(AcpProtocol.MethodSessionNew, new
            {
                cwd = probeCwd,
                mcpServers = Array.Empty<object>(),
            }, probeTimeout.Token).ConfigureAwait(false);

            probedSession = AcpParsers.ParseSessionResult(sessionJson);
            foreach (var modelId in probedSession.AvailableModels)
                if (seen.Add(modelId)) models.Add(modelId);
        }
        catch (AcpRpcException ex) when (LooksLikeAuthRequired(ex))
        {
            RecordProbeStatus(provider, command, new AcpProbeStatus(AcpProbeStates.AuthRequired, authHint, supportsLogout), cancellationToken);
            return ModelCapabilityBatch.Unreachable(authHint);
        }
        catch (AcpRpcException)
        {
            // Some ACP agents reject session/new outside a project directory; initialize succeeded,
            // so fall back to the default model entry below.
        }

        if (provider.AcpStatus is { State: AcpProbeStates.AuthRequired, AuthFailedOnPrompt: true } priorAuth)
        {
            // Preserve a confirmed runtime prompt 401: CLIs such as CodeBuddy still succeed on session/new
            // while holding a dead local session file.
            var hint = priorAuth.Message ?? authHint;
            RecordProbeStatus(provider, command, new AcpProbeStatus(AcpProbeStates.AuthRequired, hint, supportsLogout, AuthFailedOnPrompt: true), cancellationToken);
            return ModelCapabilityBatch.Unreachable(hint);
        }

        if (models.Count == 0)
            models.Add(AcpModelsSource.DefaultModelName);

        var reasoning = new Dictionary<string, AiModelReasoning>(StringComparer.OrdinalIgnoreCase);
        if (probedSession?.AvailableEfforts is { Count: > 0 } observedEfforts)
        {
            // Apply observed thought_level options to the current model (or all models if no current id).
            var targets = probedSession.CurrentModelId is { Length: > 0 } cur
                ? new[] { cur }
                : models.ToArray();
            foreach (var target in targets)
            {
                reasoning[target] = new AiModelReasoning
                {
                    Efforts = [.. observedEfforts],
                    DefaultEffort = probedSession.CurrentEffort,
                };
            }
        }

        var capabilities = models.ToDictionary(
            id => id,
            _ => new ModelCapabilities
            {
                InputModalities = host.InitializeResult.AgentCapabilities.PromptImages ? ["text", "image"] : ["text"],
                Source = CapabilitySource.EndpointReported,
                ObservedAt = DateTimeOffset.Now,
            },
            StringComparer.OrdinalIgnoreCase);

        RecordProbeStatus(provider, command, new AcpProbeStatus(AcpProbeStates.Ready, SupportsLogout: supportsLogout), cancellationToken);
        return new ModelCapabilityBatch(
            models,
            reasoning,
            capabilities,
            Problem: null);
    }

    /// <summary>
    /// Runs a standalone ACP probe for <see cref="AcpModelsSource"/> to verify CLI availability,
    /// report setup/sign-in issues cleanly, and discover advertised models (always keeping <c>default</c>).
    /// Prefer <see cref="AcpHostPool.ProbeAsync"/> when a pool is available so warm hosts and probe results are reused.
    /// </summary>
    public static async Task<ModelCapabilityBatch> ProbeAsync(
        ModelProvider provider,
        CancellationToken cancellationToken = default)
    {
        var (acp, command, resolved, prepError) = await TryPrepareAcpAsync(
            provider, includeInstallHint: true, cancellationToken).ConfigureAwait(false);
        if (acp is null)
            return ModelCapabilityBatch.Unreachable(prepError!);

        try
        {
            using var _ = await AcquireExecutableGateAsync(resolved!, cancellationToken).ConfigureAwait(false);
            var probeCwd = ResolveWorkingDirectory();
            await using var host = await StartControlCoreAsync(acp, resolved!, cancellationToken, probeCwd).ConfigureAwait(false);
            return await ProbeOnHostAsync(host, provider, command, probeCwd, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ModelCapabilityBatch.Unreachable("ACP agent check was cancelled.");
        }
        catch (Exception ex)
        {
            var err = $"ACP CLI '{command}' failed to start: {ex.Message}";
            RecordProbeStatus(provider, command, new AcpProbeStatus(AcpProbeStates.Error, err), cancellationToken);
            return ModelCapabilityBatch.Unreachable(err);
        }
    }

    /// <summary>
    /// Invokes the standard ACP <c>authenticate</c> RPC on the local CLI subprocess so the official CLI
    /// itself launches browser sign-in and caches credentials locally. Hub never handles any token.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> AuthenticateAsync(
        ModelProvider provider,
        CancellationToken cancellationToken = default)
    {
        var (acp, command, resolved, prepError) = await TryPrepareAcpAsync(
            provider, includeInstallHint: false, cancellationToken).ConfigureAwait(false);
        if (acp is null)
            return (false, prepError);

        try
        {
            using var _ = await AcquireExecutableGateAsync(resolved!, cancellationToken).ConfigureAwait(false);
            try
            {
                await using var host = await StartControlCoreAsync(acp, resolved!, cancellationToken).ConfigureAwait(false);
                if (host.InitializeResult.AuthMethods.Count > 0 || acp.LoginArgs.Count == 0)
                {
                    var methodId = SelectAuthMethodId(host.InitializeResult.AuthMethods, acp.AuthMethodId);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(TimeSpan.FromMinutes(3));
                    await host.Connection.SendRequestAsync(AcpProtocol.MethodAuthenticate, new { methodId }, deadline.Token).ConfigureAwait(false);
                    provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.Ready, SupportsLogout: host.InitializeResult.AgentCapabilities.SupportsLogout);
                    provider.AcpPromptAuthFailed = false;
                    return (true, null);
                }
            }
            catch (AcpRpcException ex) when (ex.Code is -32601 or -32602 && acp.LoginArgs.Count > 0) { }
            catch (AcpProcessExitedException) when (acp.LoginArgs.Count > 0) { }

            return await RunLoginSubcommandAsync(provider, command, resolved!, acp.LoginArgs, acp.Env, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return (false, cancellationToken.IsCancellationRequested ? "Sign-in was cancelled." : "Sign-in timed out."); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static async Task<(bool Ok, string? Error)> RunLoginSubcommandAsync(
        ModelProvider provider,
        string command,
        string resolved,
        IReadOnlyList<string> loginArgs,
        IReadOnlyDictionary<string, string>? extraEnv,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateProcessStartInfo(resolved, loginArgs, ResolveWorkingDirectory(), redirectStandardInput: false, extraEnv: extraEnv);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return (false, $"Failed to start '{command}' for sign-in.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();

            if (process.ExitCode == 0)
            {
                provider.AcpStatus = new AcpProbeStatus(
                    AcpProbeStates.Ready,
                    SupportsLogout: provider.AcpStatus?.SupportsLogout ?? false);
                provider.AcpPromptAuthFailed = false;
                return (true, null);
            }

            var detail = stderr.Length > 0 ? stderr : stdout;
            return (false, string.IsNullOrWhiteSpace(detail)
                ? $"Sign-in exited with code {process.ExitCode}."
                : detail);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            return (false, cancellationToken.IsCancellationRequested ? "Sign-in was cancelled." : "Sign-in timed out.");
        }
        catch (Exception ex)
        {
            KillProcessTree(process);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Invokes the ACP <c>logout</c> RPC on the local CLI subprocess to sign out the CLI's cached
    /// session. Fails cleanly when the agent does not advertise <c>agentCapabilities.auth.logout</c>.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> LogoutAsync(
        ModelProvider provider,
        CancellationToken cancellationToken = default)
    {
        var (acp, command, resolved, prepError) = await TryPrepareAcpAsync(
            provider, includeInstallHint: false, cancellationToken).ConfigureAwait(false);
        if (acp is null)
            return (false, prepError);

        var authHint = $"'{command}' is not signed in yet. Use browser sign-in below or run '{command}' in a terminal.";
        if (provider.AcpStatus is { SupportsLogout: false })
        {
            provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.AuthRequired, authHint, SupportsLogout: false, AuthFailedOnPrompt: true);
            provider.AcpPromptAuthFailed = true;
            return (true, null);
        }

        try
        {
            using var _ = await AcquireExecutableGateAsync(resolved!, cancellationToken).ConfigureAwait(false);
            await using var host = await StartControlCoreAsync(acp, resolved!, cancellationToken).ConfigureAwait(false);

            if (!host.InitializeResult.AgentCapabilities.SupportsLogout)
            {
                provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.AuthRequired, authHint, SupportsLogout: false, AuthFailedOnPrompt: true);
                provider.AcpPromptAuthFailed = true;
                return (true, null);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));

            await host.Connection.SendRequestAsync(AcpProtocol.MethodLogout, new { }, deadline.Token)
                .ConfigureAwait(false);

            provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.AuthRequired, authHint, SupportsLogout: true);
            provider.AcpPromptAuthFailed = false;
            return (true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (false, "Sign-out was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static string SelectAuthMethodId(IReadOnlyList<AcpAuthMethod> methods, string? preferredMethodId = null)
    {
        static bool ContainsAny(string text, params string[] terms)
            => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        static bool IsApiKey(AcpAuthMethod m) => ContainsAny(m.Id, "api-key", "apikey", "api_key");

        var preferred = preferredMethodId?.Trim();
        if (!string.IsNullOrEmpty(preferred))
        {
            var matched = methods.FirstOrDefault(m => string.Equals(m.Id, preferred, StringComparison.OrdinalIgnoreCase));
            if (matched is not null) return matched.Id;
            if (methods.Count == 0) return preferred;
        }
        if (methods.Count == 0) return "oauth-personal";
        return methods.FirstOrDefault(m => m.Id.Equals("oauth-personal", StringComparison.OrdinalIgnoreCase)
                                           || m.Id.Equals("chat-gpt", StringComparison.OrdinalIgnoreCase))?.Id
               ?? methods.FirstOrDefault(m => !IsApiKey(m)
                                              && (ContainsAny(m.Id, "oauth", "chatgpt", "chat-gpt", "browser")
                                                  || ContainsAny(m.Name, "google", "chatgpt", "personal")))?.Id
               ?? methods.FirstOrDefault(m => !IsApiKey(m))?.Id
               ?? methods[0].Id;
    }

    /// <summary>Returns a user-owned working directory for ACP processes. Packaged macOS apps launch with cwd '/', which CLIs such as Copilot reject on session/new.</summary>
    public static string ResolveWorkingDirectory(string? preferred = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && Directory.Exists(preferred))
            return preferred;

        var current = Environment.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(current)
            && Directory.Exists(current)
            && !string.Equals(Path.GetPathRoot(current), current, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return home;

        return Path.GetTempPath();
    }

    internal static bool LooksLikeAuthRequired(AcpRpcException ex)
    {
        if (LooksLikeAuthRequired(ex.Message)) return true;
        if (ex.ErrorData is not { Length: > 0 } data) return false;
        if (LooksLikeAuthRequired(data)) return true;
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && (AcpParsers.TryInt(doc.RootElement, "statusCode") == 401
                       || AcpParsers.TryInt(doc.RootElement, "code") == 401);
        }
        catch (JsonException) { return false; }
    }

    internal static bool LooksLikeAuthRequired(string message)
        => message.Contains("auth", StringComparison.OrdinalIgnoreCase)
           || message.Contains("login", StringComparison.OrdinalIgnoreCase)
           || message.Contains("sign in", StringComparison.OrdinalIgnoreCase)
           || message.Contains("credential", StringComparison.OrdinalIgnoreCase)
           || message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);

    private bool HasProcessExited()
    {
        try { return _process.HasExited; }
        catch { return true; }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may have exited between check and kill.
        }
    }

    /// <summary>
    /// Runs a short-lived, non-interactive command against the provider's local ACP CLI executable under the
    /// same per-executable gate used by ACP sessions so overlapping calls never race on local credentials.
    /// </summary>
    public static async Task<(bool Success, string Stdout, string Error, bool TimedOut)> RunOneShotCommandAsync(
        ModelProvider provider,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var (acp, _, resolved, prepError) = await TryPrepareAcpAsync(provider, includeInstallHint: false, cancellationToken).ConfigureAwait(false);
        if (acp is null || resolved is null)
            return (false, "", prepError ?? "ACP CLI was not found.", false);

        using var gate = await AcquireExecutableGateAsync(resolved, cancellationToken).ConfigureAwait(false);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var process = new Process
        {
            StartInfo = CreateProcessStartInfo(resolved, args, Path.GetTempPath(), redirectStandardInput: false, extraEnv: acp.Env),
        };
        try
        {
            if (!process.Start()) return (false, "", "Failed to start CLI process.", false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return (false, "", ex.Message, false);
        }

        var stdoutTask = WebFetch.ReadBoundedAsync(process.StandardOutput.BaseStream, 256 * 1024, timeoutCts.Token);
        var stderrTask = WebFetch.ReadBoundedAsync(process.StandardError.BaseStream, 16 * 1024, timeoutCts.Token);
        var waitTask = process.WaitForExitAsync(timeoutCts.Token);
        try
        {
            await Task.WhenAll(waitTask, stdoutTask, stderrTask).ConfigureAwait(false);
            var stdout = Encoding.UTF8.GetString(stdoutTask.Result);
            var stderr = Encoding.UTF8.GetString(stderrTask.Result).Trim();
            if (process.ExitCode == 0) return (true, stdout, "", false);
            var newline = stderr.IndexOfAny(['\r', '\n']);
            var line = newline >= 0 ? stderr[..newline] : stderr;
            var error = line.Length > 160 ? line[..160] : line.Length > 0 ? line : $"Exited with code {process.ExitCode}";
            return (false, "", error, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillProcessTree(process);
            timeoutCts.Cancel();
            try { await Task.WhenAll(waitTask, stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            return (false, "", "timeout", true);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            timeoutCts.Cancel();
            try { await Task.WhenAll(waitTask, stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (InvalidDataException ex)
        {
            KillProcessTree(process);
            timeoutCts.Cancel();
            try { await Task.WhenAll(waitTask, stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            return (false, "", ex.Message, false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch
        {
            // Fall through to process-tree termination.
        }

        KillProcessTree(_process);
        await _connection.DisposeAsync().ConfigureAwait(false);
        try { await _stderrPump.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        _process.Dispose();
    }
}
