using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using AxmolHub.Core;
using Microsoft.Win32.SafeHandles;

namespace AxmolHub;

/// <summary>Routes launches from a second Hub process to the first process for this user.</summary>
internal sealed class DeepLinkActivationBroker : IDisposable
{
    private const int MaximumMessageBytes = 4096;
    private const string ActivateMessage = "\0";
    private const uint AsfwAny = unchecked((uint)-1);
    // PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE
    private const uint WindowsPipeOpenMode = 0x00000003 | 0x40000000 | 0x00080000;
    // PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS
    private const uint WindowsPipeMode = 0x00000008;
    private const int ErrorPrivilegeNotHeld = 1314;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Lazy<string?> CurrentWindowsUserSid = new(QueryCurrentWindowsUserSid);
    private readonly string _pipeName;
    private readonly Mutex? _singleInstance;
    private readonly bool _ownsSingleInstance;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly object _handlerLock = new();
    private readonly Task? _listener;
    private Action<string>? _handler;
    private Action? _activationHandler;

    private DeepLinkActivationBroker(string? initialUri, string pipeName, Mutex? singleInstance, bool ownsSingleInstance)
    {
        _pipeName = pipeName;
        _singleInstance = singleInstance;
        _ownsSingleInstance = ownsSingleInstance;
        if (initialUri is not null) _pending.Enqueue(initialUri);
        if (ownsSingleInstance) _listener = ListenAsync(_shutdown.Token);
    }

    public bool IsSecondaryInstance { get; private set; }

    public static DeepLinkActivationBroker Start(string? initialUri)
    {
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName)))[..16];
        var name = "AxmolHub-" + suffix;
        var mutex = new Mutex(false, name);
        var owns = false;
        try
        {
            try
            {
                owns = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                owns = true;
            }

            var forwarded = owns || TryForward(name, initialUri ?? ActivateMessage);
            if (!owns) mutex.Dispose();

            var broker = new DeepLinkActivationBroker(initialUri, name, owns ? mutex : null, owns);
            if (!owns)
            {
                broker._pending.Clear();
                broker.IsSecondaryInstance = true;
                if (!forwarded)
                {
                    System.Diagnostics.Trace.TraceWarning("Axmol Hub could not notify the running instance.");
                }
            }

            return broker;
        }
        catch
        {
            if (owns) mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    public void SetHandler(Action<string> handler, Action activate)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(activate);
        string[] queued;
        lock (_handlerLock)
        {
            _handler = handler;
            _activationHandler = activate;
            queued = _pending.ToArray();
            _pending.Clear();
        }

        foreach (var message in queued) Dispatch(message, handler, activate);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        if (_ownsSingleInstance) _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _shutdown.Dispose();
    }

    internal void ActivateUri(string uri) => Deliver(uri);

    private void Deliver(string uri)
    {
        Action<string>? handler;
        Action? activationHandler;
        lock (_handlerLock)
        {
            if (uri == ActivateMessage)
            {
                activationHandler = _activationHandler;
                handler = null;
            }
            else
            {
                handler = _handler;
                activationHandler = null;
            }

            if (handler is null && activationHandler is null)
            {
                _pending.Enqueue(uri);
                return;
            }
        }

        if (activationHandler is not null) activationHandler();
        else handler!(uri);
    }

    private static void Dispatch(string message, Action<string> handler, Action activate)
    {
        if (message == ActivateMessage) activate();
        else handler(message);
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreateServerPipe(_pipeName);
                await pipe.WaitForConnectionAsync(cancellationToken);
                var message = await ReadMessageAsync(pipe, cancellationToken);
                Deliver(message);
                await pipe.WriteAsync(new byte[] { 1 }, cancellationToken);
                await pipe.FlushAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (IOException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Axmol Hub deeplink pipe: " + ex.Message);
                try
                {
                    await Task.Delay(250, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError("Axmol Hub deeplink listener failed: " + ex);
            }
        }
    }

    private static NamedPipeServerStream CreateServerPipe(string pipeName)
    {
        if (OperatingSystem.IsWindows())
            return CreateWindowsServerPipe(pipeName);

        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static async Task<string> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumMessageBytes) throw new InvalidDataException("Invalid deeplink message length.");
        var bytes = new byte[length];
        await ReadExactlyAsync(stream, bytes, cancellationToken);
        return StrictUtf8.GetString(bytes);
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0) throw new EndOfStreamException("The deeplink sender disconnected.");
            read += count;
        }
    }

    private static bool TryForward(string pipeName, string uri)
    {
        var bytes = StrictUtf8.GetBytes(uri);
        if (bytes.Length is <= 0 or > MaximumMessageBytes) return false;

        // On Windows, .NET's PipeOptions.CurrentUserOnly compares the pipe owner against TokenOwner
        // (BUILTIN\Administrators in an elevated UAC token) instead of TokenUser, rejecting a normal
        // desktop launch whenever the running instance was started elevated (e.g. from an elevated
        // store installer). Connect without CurrentUserOnly and verify the pipe owner against our
        // TokenUser SID directly so same-user isolation holds across elevation levels.
        var windowsUserSid = OperatingSystem.IsWindows() ? CurrentWindowsUserSid.Value : null;
        var clientOptions = windowsUserSid is not null ? PipeOptions.None : PipeOptions.CurrentUserOnly;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, clientOptions);
                pipe.Connect(250);
                if (OperatingSystem.IsWindows())
                {
                    if (windowsUserSid is not null && !IsWindowsPipeOwnedByUser(pipe.SafePipeHandle, windowsUserSid))
                    {
                        System.Diagnostics.Trace.TraceWarning("Axmol Hub deeplink pipe owner does not match the current user.");
                        return false;
                    }

                    // Transfer this launch's foreground activation permission so the running instance
                    // can restore and raise its window above other applications.
                    AllowSetForegroundWindow(AsfwAny);
                }

                Span<byte> header = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
                pipe.Write(header);
                pipe.Write(bytes);
                pipe.Flush();
                return pipe.ReadByte() == 1;
            }
            catch (UnauthorizedAccessException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Axmol Hub deeplink pipe access denied: " + ex.Message);
                return false;
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
            catch (TimeoutException)
            {
                Thread.Sleep(100);
            }
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateWindowsServerPipe(string pipeName)
    {
        if (CurrentWindowsUserSid.Value is not { Length: > 0 } userSid)
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        // Pin the pipe's Owner and DACL to TokenUser (not TokenOwner, which is BUILTIN\Administrators
        // when elevated) and lower its mandatory integrity label to Medium so non-elevated relaunches
        // from Explorer or browsers can wake an elevated instance of the same user, while other users
        // and Low-IL sandboxes remain blocked.
        var pipePath = @"\\.\pipe\" + pipeName;
        var handle = TryCreateWindowsNamedPipe(pipePath, $"O:{userSid}D:(A;;GA;;;{userSid})S:(ML;;NW;;;ME)", out var error);
        if (handle is null && error == ErrorPrivilegeNotHeld)
        {
            // Process itself is running below Medium IL (e.g. a sandboxed test): omit the Medium SACL.
            handle = TryCreateWindowsNamedPipe(pipePath, $"O:{userSid}D:(A;;GA;;;{userSid})", out error);
        }

        if (handle is null)
            throw new IOException($"Could not create deeplink named pipe (Win32 error {error}).", new Win32Exception(error));

        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
    }

    [SupportedOSPlatform("windows")]
    private static SafePipeHandle? TryCreateWindowsNamedPipe(string pipePath, string sddl, out int error)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var securityDescriptor, out _))
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = securityDescriptor,
                InheritHandle = false,
            };
            var raw = CreateNamedPipeW(pipePath, WindowsPipeOpenMode, WindowsPipeMode, 1, 0, 0, 0, ref attributes);
            if (raw == 0 || raw == -1)
            {
                error = Marshal.GetLastWin32Error();
                return null;
            }

            error = 0;
            return new SafePipeHandle(raw, ownsHandle: true);
        }
        finally
        {
            LocalFree(securityDescriptor);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsPipeOwnedByUser(SafePipeHandle pipeHandle, string expectedUserSid)
    {
        // SE_KERNEL_OBJECT = 6, OWNER_SECURITY_INFORMATION = 1
        if (GetSecurityInfo(pipeHandle, 6, 1, out var ownerSid, 0, 0, 0, out var securityDescriptor) != 0)
            return false;

        try
        {
            return string.Equals(SidToString(ownerSid), expectedUserSid, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (securityDescriptor != 0) LocalFree(securityDescriptor);
        }
    }

    private static string? QueryCurrentWindowsUserSid()
    {
        // TOKEN_QUERY = 0x0008, TokenUser = 1
        if (!OperatingSystem.IsWindows() || !OpenProcessToken(GetCurrentProcess(), 0x0008, out var token))
            return null;
        try
        {
            GetTokenInformation(token, 1, 0, 0, out var length);
            if (length == 0) return null;
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetTokenInformation(token, 1, buffer, length, out _)) return null;
                return SidToString(Marshal.ReadIntPtr(buffer));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? SidToString(nint sid)
    {
        if (sid == 0 || !ConvertSidToStringSidW(sid, out var stringSidPtr)) return null;
        try
        {
            return Marshal.PtrToStringUni(stringSidPtr);
        }
        finally
        {
            LocalFree(stringSidPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        nint tokenHandle, int tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSdRevision, out nint securityDescriptor, out uint securityDescriptorSize);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(
        SafePipeHandle handle,
        int objectType,
        uint securityInfo,
        out nint ownerSid,
        nint groupSid,
        nint dacl,
        nint sacl,
        out nint securityDescriptor);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateNamedPipeW(
        string name,
        uint openMode,
        uint pipeMode,
        uint maxInstances,
        uint outBufferSize,
        uint inBufferSize,
        uint defaultTimeOut,
        ref SecurityAttributes securityAttributes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
