using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxmolHub.Core;

namespace AxmolHub.Agent;

/// <summary>Native generic-password operations, injectable without accessing a user's keychain.</summary>
public interface IMacKeychainApi
{
    (int Status, string? Value) Read(string service, string account);
    int Add(string service, string account, string value);
    int Update(string service, string account, string value);
    int Delete(string service, string account);
}

/// <summary>
/// Secrets in the current user's login keychain, held in <b>one</b> generic-password item per service.
///
/// <para><b>Why one item rather than one per credential.</b> macOS grants access per <i>item</i> and per
/// application identity: a new item is a new password sheet, and "Always Allow" covers only the item it was
/// clicked for. One item per credential therefore asked once per provider — and once more per extra account of
/// the same provider — on every launch whose signature macOS had not seen before. A single bundle costs one
/// sheet per launch instead. The caller supplies a stable shared service, or a read-only path-derived
/// service for migration; this store never derives identity from a file location.</para>
///
/// <para>The bundle is a JSON object of credential id → secret under <see cref="Account"/>: API keys and OpenAI
/// token bundles together, a few kilobytes, well inside what a generic password carries.</para>
///
/// <para><b>Legacy items are folded in on read.</b> An earlier build stored every secret under its own account
/// (the credential id). <see cref="Read"/> looks there only when the bundle has no entry for that id, moves what
/// it finds into the bundle and deletes the old item, so an old install upgrades as its credentials are used
/// rather than paying one sheet per stored key before anything is asked of it.</para>
///
/// <para><b>Reads are memoized per instance.</b> A one-shot "Allow" grant means rehydrating six credentials
/// would raise six sheets even though all six now live in one item. The bundle is fetched once and kept in
/// memory. Nothing is cached unless it actually arrived, so a locked keychain can be retried once the user
/// unlocks it instead of staying failed for the life of the process.</para>
/// </summary>
public sealed class MacKeychainSecretStore : ISecretStore
{
    public const int NotFound = -25300;
    public const int Duplicate = -25299;

    /// <summary>The account holding every secret. Stable: renaming it would strand the bundle it names.</summary>
    public const string Account = "hub-secrets";

    private readonly IMacKeychainApi _api;
    private readonly bool _readOnly;
    private readonly object _gate = new();
    private Dictionary<string, string>? _entries;
    private string? _problem;
    private readonly string _bundleMutex;

    public string Service { get; }

    public MacKeychainSecretStore(string service, IMacKeychainApi? api = null, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        Service = service;
        _bundleMutex = "AxmolHubKeychain-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(service)));
        _api = api ?? new NativeMacKeychainApi();
        _readOnly = readOnly;
    }

    public SecretStoreDescriptor Descriptor => new(SecretStoreKind.Keychain, Service, _problem);

    public void InvalidateCache() { lock (_gate) _entries = null; }

    public string? Read(string id) => Read(id, persisted: false);
    public string? ReadPersisted(string id) => Read(id, persisted: true);

    private string? Read(string id, bool persisted)
    {
        lock (_gate)
        {
            // Another process can replace the bundle while we wait for the credential lock.
            if (persisted) _entries = null;
            var entries = Entries();
            if (persisted && _problem is not null) throw new SecretStoreException(SecretStoreFailure.CorruptBundle, _problem);
            if (!entries.TryGetValue(id, out var value))
            {
                value = ReadLegacy(id, strict: persisted);
                if (value is null) return null;
                if (!_readOnly && !persisted && _problem is null) return Adopt(id);
            }
            return value;
        }
    }

    public void Write(string id, string value)
    {
        if (_readOnly) throw new InvalidOperationException("The legacy Keychain migration source is read-only.");
        WithBundle(entries =>
        {
            if (entries.TryGetValue(id, out var stored) && stored == value) return;
            entries[id] = value;
            Store(entries);
            // Best effort: the bundle already answers for this id. Removing a credential is the operation that
            // has to guarantee the old item is gone, and it says so by throwing — see Delete.
            LegacyDelete(id, required: false);
        }, allowCorrupt: true);
    }

    public void Delete(string id)
    {
        if (_readOnly) throw new InvalidOperationException("The legacy Keychain migration source is read-only.");
        WithBundle(entries =>
        {
            // Strict, and before the bundle is touched: if the old item cannot be removed the credential is not
            // removed either, so a failure never leaves a secret behind that the next read would resurrect.
            LegacyDelete(id);
            if (!entries.Remove(id)) return;
            if (entries.Count == 0) DeleteBundle(); else Store(entries);
        });
    }

    // Keychain replaces a whole item. Merge against its current contents while excluding every writer
    // to this service, including another Hub process or legacy credential adoption.
    private void WithBundle(Action<Dictionary<string, string>> update, bool allowCorrupt = false)
    {
        lock (_gate)
        {
            using var mutex = new Mutex(false, _bundleMutex);
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Keychain is busy."); }
            catch (AbandonedMutexException) { }
            try
            {
                _entries = null;
                var entries = new Dictionary<string, string>(Entries());
                if (!allowCorrupt && _problem is not null) throw new SecretStoreException(SecretStoreFailure.CorruptBundle, _problem);
                update(entries);
                _entries = entries;
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    /// <summary>The bundle, fetched once per instance; a failed fetch is not remembered.</summary>
    private Dictionary<string, string> Entries()
    {
        if (_entries is not null) return _entries;
        var (status, document) = _api.Read(Service, Account);
        if (status == NotFound) { _problem = null; return _entries = []; }
        Check(status);
        _entries = Parse(document, out var corrupt);
        if (corrupt) _problem = "The Keychain secret bundle is damaged. Saving a new credential replaces it; previously stored keys must be entered again.";
        return _entries;
    }

    /// <summary>A damaged bundle reads as empty. Only an explicit credential write may replace it.</summary>
    private static Dictionary<string, string> Parse(string? document, out bool corrupt)
    {
        corrupt = false;
        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(document ?? "");
            if (entries is null || entries.Values.Any(v => v is null)) throw new JsonException();
            return entries;
        }
        catch (JsonException) { corrupt = true; return []; }
    }

    private string? ReadLegacy(string id, bool strict = false)
    {
        if (id == Account) return null; // The shared bundle itself is never a legacy credential.
        var (status, value) = _api.Read(Service, id);
        if (status == NotFound) return null;
        if (status != 0) Check(status);
        if (strict && value is null) throw new SecretStoreException(SecretStoreFailure.KeyUnusable, "Unreadable legacy Keychain entry.");
        return value;
    }

    private string? Adopt(string id)
    {
        string? value = null;
        WithBundle(entries =>
        {
            if (entries.TryGetValue(id, out value) || (value = ReadLegacy(id)) is null) return;
            entries[id] = value;
            Store(entries);
            LegacyDelete(id, required: false);
        });
        return value;
    }

    private void Store(Dictionary<string, string> entries)
    {
        var document = JsonSerializer.Serialize(entries);
        var status = _api.Update(Service, Account, document);
        if (status == NotFound) status = _api.Add(Service, Account, document);
        if (status == Duplicate) status = _api.Update(Service, Account, document);
        Check(status);
    }

    private void DeleteBundle()
    {
        var status = _api.Delete(Service, Account);
        if (status != NotFound) Check(status);
    }

    private void LegacyDelete(string id, bool required = true)
    {
        if (id == Account) return;
        var status = _api.Delete(Service, id);
        if (required && status != NotFound) Check(status);
    }

    private void Check(int status)
    {
        if (status == 0) { _problem = null; return; }
        _problem = $"Keychain operation failed (OSStatus {status}). Unlock the login keychain and allow Axmol Hub access, then retry.";
        throw new SecretStoreException(SecretStoreFailure.KeyUnusable, _problem);
    }
}

/// <summary>Core Foundation objects are released on every exit, including failed Security calls.</summary>
internal sealed class NativeMacKeychainApi : IMacKeychainApi
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly IntPtr SecurityHandle = NativeLibrary.Load(Security);
    private static readonly IntPtr CFHandle = NativeLibrary.Load(CF);
    private static IntPtr Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(SecurityHandle, name));
    private static IntPtr True => Marshal.ReadIntPtr(NativeLibrary.GetExport(CFHandle, "kCFBooleanTrue"));
    [DllImport(CF)] private static extern IntPtr CFDictionaryCreateMutable(IntPtr allocator, nint capacity, IntPtr keys, IntPtr values);
    [DllImport(CF)] private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);
    [DllImport(CF)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string value, uint encoding);
    [DllImport(CF)] private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint count);
    [DllImport(CF)] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport(CF)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport(CF)] private static extern void CFRelease(IntPtr value);
    [DllImport(Security)] private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);
    [DllImport(Security)] private static extern int SecItemAdd(IntPtr attributes, IntPtr result);
    [DllImport(Security)] private static extern int SecItemUpdate(IntPtr query, IntPtr attributes);
    [DllImport(Security)] private static extern int SecItemDelete(IntPtr query);

    private sealed class Attributes : IDisposable
    {
        private readonly List<IntPtr> _owned = [];
        public IntPtr Handle { get; } = CFDictionaryCreateMutable(IntPtr.Zero, 0,
            NativeLibrary.GetExport(CFHandle, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(CFHandle, "kCFTypeDictionaryValueCallBacks"));
        public Attributes(string? service = null, string? account = null)
        {
            if (service is null) return;
            Set("kSecClass", Constant("kSecClassGenericPassword"));
            Text("kSecAttrService", service);
            Text("kSecAttrAccount", account!);
        }
        public void Set(string key, IntPtr value) => CFDictionarySetValue(Handle, Constant(key), value);
        public void Text(string key, string value)
        {
            var pointer = CFStringCreateWithCString(IntPtr.Zero, value, 0x08000100);
            _owned.Add(pointer); Set(key, pointer);
        }
        public void Data(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                var pointer = CFDataCreate(IntPtr.Zero, bytes, bytes.Length);
                _owned.Add(pointer); Set("kSecValueData", pointer);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public void Dispose()
        {
            CFRelease(Handle);
            foreach (var pointer in _owned) CFRelease(pointer);
        }
    }
    public (int Status, string? Value) Read(string service, string account)
    {
        using var query = new Attributes(service, account);
        query.Set("kSecReturnData", True);
        query.Set("kSecMatchLimit", Constant("kSecMatchLimitOne"));
        var status = SecItemCopyMatching(query.Handle, out var result);
        try
        {
            if (status != 0 || result == IntPtr.Zero) return (status, null);
            var bytes = new byte[checked((int)CFDataGetLength(result))];
            try
            {
                Marshal.Copy(CFDataGetBytePtr(result), bytes, 0, bytes.Length);
                return (status, Encoding.UTF8.GetString(bytes));
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { if (result != IntPtr.Zero) CFRelease(result); }
    }
    public int Add(string service, string account, string value)
    {
        using var attributes = new Attributes(service, account);
        attributes.Data(value);
        return SecItemAdd(attributes.Handle, IntPtr.Zero);
    }
    public int Update(string service, string account, string value)
    {
        using var query = new Attributes(service, account);
        using var attributes = new Attributes();
        attributes.Data(value);
        return SecItemUpdate(query.Handle, attributes.Handle);
    }
    public int Delete(string service, string account)
    {
        using var query = new Attributes(service, account);
        return SecItemDelete(query.Handle);
    }
}
