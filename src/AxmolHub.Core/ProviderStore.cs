using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>
/// Persists the user's provider list to <c>user-profile/ai/providers.json</c>.
///
/// <para><b>What is no longer here: the key.</b> This store used to split API keys out to an
/// <see cref="ISecretStore"/>, keyed by provider id, so the JSON never held a credential. Keeping that split is
/// still the rule — it has simply moved one level down, to <see cref="CredentialStore"/>, because a provider can
/// now have several credentials and a key is no longer a property of the provider. A provider record here is
/// pure configuration: endpoint, model, auth methods.</para>
///
/// <para><b>The one compatibility job left.</b> An install written before multi-account carries an
/// <c>ApiKey</c> property in this file. It is not read back (the property no longer exists on
/// <see cref="ModelProvider"/>) and it is not needed: those secrets live in the OS credential store under the
/// provider id, and <see cref="CredentialStore.MigrateFromProviders"/> synthesizes a credential with that same
/// id so the existing secret resolves untouched. The stale field is dropped from the file on the next save,
/// which is the desired outcome — leaving a secret-shaped field in a config file invites someone to fill it in.</para>
/// </summary>
public sealed class ProviderStore(string root)
{
    private string ProviderPath => Path.Combine(root, "ai", "providers.json");
    internal string? RecoveredFrom { get; private set; }

    // An authentication dialog can outlive the provider in another window.
    internal bool IsConfigured(string id)
    {
        using var gate = SelectionMutex();
        Acquire(gate);
        try { return ReadList()?.Any(p => p.Id == id) == true; }
        finally { gate.ReleaseMutex(); }
    }

    private List<ModelProvider>? ReadList()
    {
        try
        {
            using var file = File.OpenRead(ProviderPath);
            var providers = JsonSerializer.Deserialize<List<ModelProvider>>(file, StateStore.ReadOptions)
                ?? throw new JsonException("Empty provider configuration.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var provider in providers)
            {
                if (string.IsNullOrWhiteSpace(provider?.Id) || !ids.Add(provider.Id))
                    throw new JsonException("Missing or duplicate provider id.");
                if (provider.Models is null || provider.Models.Any(m => m?.Name is null))
                    throw new JsonException("Invalid provider model list.");
            }
            return providers;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Called with the selection and credential metadata mutexes held through local removal.
    internal bool HasSameSelection(string id, string? selected)
        => ReadList()?.Any(p => p.Id == id && p.SelectedCredentialId == selected) == true;

    // Caller still holds SelectionMutex. Do not save unrelated providers from its stale snapshot.
    internal void Remove(string id)
    {
        var latest = ReadList() ?? [];
        if (latest.RemoveAll(p => p.Id == id) > 0) StateStore.WriteJson(ProviderPath, latest);
        _selectionBaseline?.Remove(id);
    }

    private Dictionary<string, string?>? _selectionBaseline;

    internal Mutex SelectionMutex()
    {
        var path = Path.GetFullPath(ProviderPath);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)));
        return new Mutex(false, "AxmolHubProviders-" + hash);
    }

    internal static void Acquire(Mutex gate)
    {
        try { if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Provider metadata is busy."); }
        catch (AbandonedMutexException) { }
    }

    /// <summary>Loads the provider list. A missing file is an empty list, not an error.</summary>
    public List<ModelProvider> Load() => Load(seedDefault: false);

    internal List<ModelProvider> Load(bool seedDefault)
    {
        List<ModelProvider> providers;
        try
        {
            using var gate = SelectionMutex();
            Acquire(gate);
            try
            {
                List<ModelProvider>? saved;
                try { saved = ReadList(); }
                catch (JsonException)
                {
                    // Back up the original bytes before replacing a malformed configuration. Never
                    // recover on read/permission errors, or interpret corruption as a first launch.
                    var backup = ProviderPath + "." + Guid.NewGuid().ToString("N") + ".bak";
                    File.Copy(ProviderPath, backup);
                    StateStore.WriteJson(ProviderPath, Array.Empty<ModelProvider>());
                    RecoveredFrom = backup;
                    saved = [];
                }
                providers = saved ?? [];
                if (saved is null && seedDefault && AiProviderManifest.DefaultProviderId() is { } id && AiProviderManifest.CreateBuiltIn(id) is { } preset)
                {
                    providers.Add(preset);
                    StateStore.WriteJson(ProviderPath, providers);
                }
                _selectionBaseline = providers.ToDictionary(p => p.Id, p => p.SelectedCredentialId);
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            // An unreadable file is not an empty configuration. Do not seed over it.
            System.Diagnostics.Trace.TraceWarning("Provider configuration could not be loaded: {0}", ex.Message);
            return [];
        }

        // Every provider is normalized on the way out, never on the way in: the serializer cannot enforce
        // "exactly one model is in use", and a file edited by hand (or written by an older build) must not
        // be able to produce a provider that sends an empty model name.
        foreach (var provider in providers) provider.Normalize();
        return providers;
    }

    /// <summary>Persists the provider list. No credential is written here by construction (see the class note).</summary>
    public void Save(IReadOnlyList<ModelProvider> providers)
    {
        using var gate = SelectionMutex();
        Acquire(gate);
        try
        {
            var latest = ReadList() ?? [];
            var remote = latest.ToDictionary(p => p.Id, p => p.SelectedCredentialId);
            var baseline = _selectionBaseline ?? remote;
            var restore = new List<(ModelProvider Provider, string? Selection)>();
            foreach (var provider in providers)
            {
                if (!baseline.TryGetValue(provider.Id, out var before) || !remote.TryGetValue(provider.Id, out var other)) continue;
                var local = provider.SelectedCredentialId;
                if (local != before && other != before && local != other)
                    throw new InvalidOperationException("The selected credential changed in another process. Reload before retrying.");
                if (local == before && other != before)
                {
                    restore.Add((provider, local));
                    provider.SelectedCredentialId = other;
                }
            }
            // A stale settings save must neither resurrect a deleted provider nor drop an unseen addition.
            var merged = providers.Where(p => !baseline.ContainsKey(p.Id) || remote.ContainsKey(p.Id))
                .Concat(latest.Where(p => !baseline.ContainsKey(p.Id) && providers.All(local => local.Id != p.Id))).ToList();
            try { StateStore.WriteJson(ProviderPath, merged); }
            finally { foreach (var (provider, selection) in restore) provider.SelectedCredentialId = selection; }
            _selectionBaseline = providers.ToDictionary(p => p.Id, p => p.SelectedCredentialId);
        }
        finally { gate.ReleaseMutex(); }
    }
}
