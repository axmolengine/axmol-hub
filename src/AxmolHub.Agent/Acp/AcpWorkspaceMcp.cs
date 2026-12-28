using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AxmolHub.Core;
using Microsoft.Extensions.AI;

namespace AxmolHub.Agent.Acp;

/// <summary>The desktop executable's headless MCP relay entry point (also works when launched via dotnet).</summary>
public sealed record AcpMcpLaunch(string Command, IReadOnlyList<string> Arguments);

/// <summary>
/// ACP's standard stdio MCP transport, with the tool bodies kept in Hub. A private current-user pipe connects
/// the CLI-launched relay to the live workspace scope. A server belongs to one conversation, not a workspace
/// shared by several conversations; idle servers and Ask turns never execute tools.
/// </summary>
internal sealed class AcpWorkspaceMcp : IDisposable
{
    public const string RelayOption = "--acp-workspace-mcp";
    private const string PipePrefix = "axmolhub-acp-";
    // macOS's per-user TMPDIR is long enough to exceed the Unix-domain socket path limit.
    // An absolute /tmp socket name also survives a CLI with a different TMPDIR.
    private readonly string _pipeName = (OperatingSystem.IsWindows() ? "" : "/tmp/") + PipePrefix + Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _workers;
    private readonly string _conversationId;
    private Turn? _active;
    private int _disposed;
    private int _catalogSeen;
    private int _connected;
    private int _rejected;

    private sealed class Turn : IDisposable
    {
        private readonly CancellationTokenSource _stop;
        public AcpTurnMode Mode { get; }
        public Func<WorkspaceToolScope?> Scope { get; }
        public Action? Activity { get; }
        public Action<string>? Diagnostic { get; }
        public CancellationToken Token { get; }

        public Turn(AcpTurnMode mode, Func<WorkspaceToolScope?> scope, Action? activity, Action<string>? diagnostic,
            CancellationToken token)
        {
            Mode = mode;
            Scope = scope;
            Activity = activity;
            Diagnostic = diagnostic;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Token = _stop.Token;
        }
        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    public bool IsRejected => Volatile.Read(ref _rejected) != 0;
    public bool CatalogSeen => Volatile.Read(ref _catalogSeen) != 0 && !IsRejected;
    public string Status => IsRejected ? "rejected; native fallback"
        : CatalogSeen ? "catalog requested" : Volatile.Read(ref _connected) != 0 ? "handshake received; catalog not requested" : "configured; connection not confirmed";
    public void NoteRejected() => Volatile.Write(ref _rejected, 1);
    public void ResetBinding()
    {
        Volatile.Write(ref _catalogSeen, 0);
        Volatile.Write(ref _connected, 0);
        Volatile.Write(ref _rejected, 0);
    }

    public AcpWorkspaceMcp(string conversationId)
    {
        _conversationId = conversationId;
        // The CLI may open a second stdio connection for a helper. Bound the concurrent connections.
        _workers = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ListenAsync(_stop.Token))));
    }

    public object Definition(AcpMcpLaunch launch) => new
    {
        name = AcpToolIdentity.HubServerName,
        command = launch.Command,
        args = launch.Arguments.Concat([RelayOption, _pipeName]).ToArray(),
        env = Array.Empty<object>(),
    };

    public void BeginTurn(AcpTurnMode mode, Func<WorkspaceToolScope?> scope, Action? activity,
        Action<string>? diagnostic, CancellationToken token)
    {
        EndTurn();
        Volatile.Write(ref _active, mode == AcpTurnMode.Ask ? null : new Turn(mode, scope, activity, diagnostic, token));
    }

    public void EndTurn() => Interlocked.Exchange(ref _active, null)?.Dispose();

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
                await using var rpc = new AcpJsonRpcConnection(reader, writer, requestHandler: HandleRequestAsync);
                await rpc.Completion.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (IOException)
            {
                // A relay disconnected or a pipe could not be opened. Do not hot-loop on a host error.
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
    }

    internal async Task<object?> HandleRequestAsync(string method, JsonElement args, CancellationToken token)
    {
        switch (method)
        {
            case "initialize":
                Volatile.Write(ref _connected, 1);
                var requested = AcpParsers.TryString(args, "protocolVersion");
                return new
                {
                    protocolVersion = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" ? requested : "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = AcpToolIdentity.HubServerName, version = "1.0.0" },
                    instructions = "Explore a workspace with workspace_map, fs_list, fs_find and fs_grep before opening "
                                   + "files; the project/engine/toolchain, session and browser-tab lists read Hub's own "
                                   + "records. Those tools are read-only; fs_request_access asks the person to open one "
                                   + "absolute path they named and changes no file. memory_write, send_to_session and the "
                                   + "browser tools write, and run only in Agent mode, under Hub's approval cards. "
                                   + "update_plan_task updates Hub's approved plan task status in Agent mode without an "
                                   + "approval card. Do not guess paths.",
                };
            case "ping":
                return new { };
            case "tools/list":
                Volatile.Write(ref _catalogSeen, 1);
                return new
                {
                    tools = WorkspaceExplorationFunctions.Create(WorkspaceToolScope.Empty)
                        .Select(f => new
                        {
                            name = f.Name,
                            description = f.Description,
                            inputSchema = f.JsonSchema,
                            annotations = new { readOnlyHint = WorkspaceExplorationFunctions.ReadOnlyToolNames.Contains(f.Name) },
                        }).ToArray(),
                };
            case "tools/call":
                break;
            default:
                throw new AcpRpcException(-32601, $"Unsupported MCP method '{method}'.");
        }

        var active = Volatile.Read(ref _active);
        if (active is null || active.Token.IsCancellationRequested || token.IsCancellationRequested || IsRejected)
            return Result("Workspace exploration is available only during an active Agent or Plan turn.", true);
        var scope = active.Scope();
        if (scope is null || scope.ConversationId != _conversationId || !ReferenceEquals(active, Volatile.Read(ref _active)))
            return Result("No active workspace scope for this MCP call.", true);

        var name = AcpParsers.TryString(args, "name");
        // A read-only turn is offered the read-only tools and the access request; a write is not in its list, so a
        // call to one is an unknown tool rather than a permission the mode waived.
        var declarations = active.Mode == AcpTurnMode.Agent
            ? WorkspaceExplorationFunctions.Create(scope)
            : WorkspaceExplorationFunctions.ReadOnly(scope);
        var function = declarations.FirstOrDefault(f => f.Name == name);
        if (function is null)
            return Result($"'{name}' is not one of the tools this turn offers.", true);
        var arguments = new AIFunctionArguments();
        if (AcpParsers.TryObject(args, "arguments", out var input))
            foreach (var item in input.EnumerateObject()) arguments[item.Name] = item.Value.Clone();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, active.Token);
        linked.Token.ThrowIfCancellationRequested();
        active.Activity?.Invoke();
        linked.Token.ThrowIfCancellationRequested();
        var value = await function.InvokeAsync(arguments, linked.Token).ConfigureAwait(false);
        if (!ReferenceEquals(active, Volatile.Read(ref _active)) || linked.IsCancellationRequested)
            return Result("The workspace turn ended.", true);
        active.Activity?.Invoke();
        var text = value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? "",
            _ => JsonSerializer.Serialize(value),
        };
        var failed = text.StartsWith("Refused", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Could not ", StringComparison.OrdinalIgnoreCase);
        active.Diagnostic?.Invoke($"ACP workspace MCP {function.Name}: {(failed ? "refused" : "returned result")}.");
        return Result(ToolResultCap.ApplyTokenBudget(text, 12000), failed);
    }

    private static object Result(string text, bool failed) => new
    {
        content = new[] { new { type = "text", text } },
        isError = failed,
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        EndTurn();
        _stop.Cancel();
        // Never wait for a worker that is resolving the live scope on the UI thread.
        _ = _workers.ContinueWith(t => { _ = t.Exception; _stop.Dispose(); }, TaskScheduler.Default);
    }

    public static async Task<int> RelayAsync(string pipeName)
    {
        var prefix = (OperatingSystem.IsWindows() ? "" : "/tmp/") + PipePrefix;
        if (!pipeName.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(pipeName[prefix.Length..], "N", out _)) return 1;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(10000).ConfigureAwait(false);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var send = input.CopyToAsync(pipe);
            var receive = pipe.CopyToAsync(output);
            await await Task.WhenAny(send, receive).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Hub workspace MCP relay: {ex.Message}");
            return 1;
        }
    }
}
