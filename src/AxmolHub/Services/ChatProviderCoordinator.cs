using static AxmolHub.ChatSessionCoordinator;
using static AxmolHub.ChatExecutionCoordinator;
using AxmolHub.Agent;
using AxmolHub.Agent.Acp;
using AxmolHub.Core;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

internal enum ProviderRemoval { Removed, RemovedLocally, RemovedWithStoredCredentials, Cancelled, Missing, CredentialsChanged }

/// <summary>Owns credentials, provider configuration and the model catalog, including learned capabilities.</summary>
internal sealed partial class ChatProviderCoordinator
{
    internal ChatSessionCoordinator Sessions { private get; set; } = null!;
    internal ChatExecutionCoordinator Execution { private get; set; } = null!;

    internal ChatProviderCoordinator(HubStorageLayout layout)
    {
        _authRoot = layout.AuthRoot;
        try
        {
            _secrets = SecretStoreFactory.Create(layout);
        }
        catch (PlatformNotSupportedException)
        {
            _secrets = null;
        }

        if (_secrets is not null) SecretStoreFactory.PrepareAuthentication(layout, _secrets);

        ProviderSettingsMigration.Import(layout);
        _providers = new ProviderStore(layout.AuthRoot);
        _credentials = new CredentialStore(layout.AuthRoot, _secrets ?? new NoSecretStore());
        _webSearchCredentials = new WebSearchCredentials(_secrets);
        _modelLists = new ModelListStore(layout.AuthRoot);
        _customModelDefaults = new CustomModelDefaultsStore(layout.AuthRoot);
    }

    // This public feed never shares the HTTP client or request headers of a configured provider.
    private static readonly HttpClient PublicDefaultsHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });
    private readonly CustomModelDefaultsStore _customModelDefaults;
    private readonly string _authRoot;
    private readonly ProviderStore _providers;
    private readonly CredentialStore _credentials;
    private readonly WebSearchCredentials _webSearchCredentials;
    internal HttpClient? ModelListTransportOverride => _modelListHttp;
    private readonly ModelListStore _modelLists;
    private readonly ISecretStore? _secrets;
    private readonly List<ModelProvider> _providerList = [];
    private readonly List<ProviderCredential> _credentialList = [];
    private string? _selectedProviderId;
    private string? _selectedModelName;
    internal bool CanStoreSecrets => _secrets is not null;
    internal ISecretStore? SecretStore => _secrets;
    internal SecretStoreDescriptor SecretBackend => _secrets?.Descriptor ?? SecretStoreDescriptor.None;
    internal string? RecoveredProviderFile => _providers.RecoveredFrom;
    internal IReadOnlyList<ModelProvider> Providers => _providerList;
    internal IReadOnlyList<ChatModelOption> AvailableChatModels
        => _providerList
            .Where(provider => provider.Enabled && provider.IsCallReady)
            .SelectMany(provider => provider.Models
                .Where(model => model.Enabled)
                .OrderByDescending(model => model.InUse)
                .Select(model => new ChatModelOption(provider, model.Name)))
            .ToList();
    internal ChatModelOption? SelectedChatModel
        => Sessions.Active is { } viewed ? ModelFor(viewed.Id) : FindChatModel(_selectedProviderId, _selectedModelName) ?? AvailableChatModels.FirstOrDefault();

    internal ChatModelOption? ModelFor(string conversationId)
    {
        var conversation = Sessions.Registry.Peek(conversationId) ?? Sessions.Registry.Load(conversationId);
        if (conversation is null) return null;

        if (string.IsNullOrWhiteSpace(conversation.ModelName))
        {
            var active = _providerList.FirstOrDefault(provider => provider.Id == conversation.ProviderId)
                ?.ActiveModel?.Name;
            return FindChatModel(conversation.ProviderId, active)
                   ?? AvailableChatModels.FirstOrDefault(choice => choice.Provider.Id == conversation.ProviderId);
        }

        var named = FindChatModel(conversation.ProviderId, conversation.ModelName);
        return named ?? (ChatRouting.Normalize(conversation.Routing) == ChatRouting.Auto
            ? AvailableChatModels.FirstOrDefault(choice => choice.Provider.Id == conversation.ProviderId)
            : null);
    }

    internal string? UnresolvableSessionModel(string conversationId)
        => ModelFor(conversationId) is null
           && (Sessions.Registry.Peek(conversationId) ?? Sessions.Registry.Load(conversationId)) is { } conversation
           && ChatRouting.Normalize(conversation.Routing) != ChatRouting.Auto
           && !string.IsNullOrWhiteSpace(conversation.ModelName)
            ? conversation.ModelName
            : null;
    internal ChatModelOption? ResolvedModel(string conversationId, out string? refusalKey)
    {
        var choice = ModelFor(conversationId);
        if (choice is not null)
        {
            refusalKey = null;
            return choice;
        }

        refusalKey = "NoAvailableChatModels";
        if (UnresolvableSessionModel(conversationId) is { } gone)
            Execution.Audit(conversationId,
                $"Model unavailable: this session names {gone}, which the provider does not offer any more — "
                + "refusing rather than answering on another model");
        return null;
    }

    internal ModelProvider? ActiveProvider => SelectedChatModel?.Provider;

    internal bool SelectChatModel(string providerId, string modelName)
    {
        var choice = FindChatModel(providerId, modelName);
        if (choice is null) return false;

        var reasoningEffort = Sessions.SelectModelReasoningEffort(choice);
        var previousSpeedTier = Execution.ActiveSpeedTierRaw;
        var speedTierUnsupported = previousSpeedTier != ChatSpeedTiers.Default
            && !SpeedTierPolicy.IsSupported(choice.Provider, choice.ModelName, previousSpeedTier);
        _selectedProviderId = choice.Provider.Id;
        _selectedModelName = choice.ModelName;
        if (Sessions.Active is not null)
        {
            Sessions.Registry.TryUpdate(Sessions.Active.Id, conversation =>
            {
                // A notice row goes down only for a real change: re-picking the model this session is already on is
                // not a fact about the transcript, and a session restored to its own model when it opens is not a
                // switch either. Where it lands is where this history stopped being one model's, which is the
                // place a reader would otherwise have to guess at — and the answer to why the turns above it
                // sound like a different assistant.
                var switched = !string.Equals(conversation.ProviderId, choice.Provider.Id, StringComparison.Ordinal)
                               || !string.Equals(conversation.ModelName, choice.ModelName,
                                   StringComparison.OrdinalIgnoreCase);
                conversation.ProviderId = choice.Provider.Id;
                conversation.ModelName = choice.ModelName;
                conversation.ReasoningEffort = reasoningEffort;
                if (speedTierUnsupported)
                    conversation.SpeedTier = ChatSpeedTiers.Default;
                if (switched)
                    conversation.Append(ChatTurn.Notice(string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        HubStrings.Get("ModelChangedFormat"), choice.ToString())));
            });
        }
        else if (speedTierUnsupported)
        {
            Sessions.SelectedSpeedTier = ChatSpeedTiers.Default;
        }

        if (speedTierUnsupported)
            Execution.RaiseSpeedTierFallback(previousSpeedTier, choice.ModelName, isModelSwitch: true);

        Execution.Changed?.Invoke();
        return true;
    }

    internal ChatModelOption? FindChatModel(string? providerId, string? modelName)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelName)) return null;
        foreach (var provider in _providerList)
        {
            if (!provider.Enabled || !provider.IsCallReady || provider.Id != providerId) continue;
            ChatModelOption? fallback = null;
            foreach (var model in provider.Models)
            {
                if (!model.Enabled || !string.Equals(model.Name, modelName, StringComparison.OrdinalIgnoreCase)) continue;
                var option = new ChatModelOption(provider, model.Name);
                if (model.InUse) return option;
                fallback ??= option;
            }
            if (fallback is not null) return fallback;
        }
        return null;
    }
    internal void LoadProviders()
    {
        _providerList.Clear();
        _providerList.AddRange(_providers.Load(seedDefault: true));

        // Built-in defaults (base URL, model, affiliate flag, description, auth methods) come from
        // the manifest rather than the saved provider. Re-deriving them here means editing
        // ai-providers.json updates existing installs instead of only new ones.
        var cachedModelLists = _modelLists.Load()
            .GroupBy(entry => entry.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        foreach (var provider in _providerList)
        {
            var builtIn = provider.IsCustom ? null : AiProviderManifest.CreateBuiltIn(provider.Id);
            if (builtIn is not null)
            {
                provider.Name = provider.Name.Length == 0 ? builtIn.Name : provider.Name;
                // Presets follow the manifest unless it explicitly allows a user URL override.
                provider.EditablePresetBaseUrl = builtIn.EditablePresetBaseUrl;
                if (provider.EditablePresetBaseUrl is null || provider.BaseUrlOverride is not { } url || !IsHttpUrl(url))
                    provider.BaseUrlOverride = null;
                provider.BaseUrl = provider.BaseUrlOverride?.Trim() ?? builtIn.BaseUrl;
                provider.Model = provider.Model.Length == 0 ? builtIn.Model : provider.Model;
                provider.Affiliate = builtIn.Affiliate;
                provider.ReferralUrl ??= builtIn.ReferralUrl;
                provider.ApiKeyUrl = builtIn.ApiKeyUrl;
                // The blurb and auth methods are never persisted, so they can simply be refreshed from the
                // manifest each load. Auth methods in particular must follow the manifest: a provider that
                // gains OAuth support in a later release should offer it without a reinstall.
                provider.Description = builtIn.Description;
                provider.DescriptionZh = builtIn.DescriptionZh;
                provider.DefaultEnabledModels = [.. builtIn.DefaultEnabledModels];
                provider.EnableAllModelsByDefault = builtIn.EnableAllModelsByDefault;
                provider.AuthMethods = [.. builtIn.AuthMethods];
                provider.OAuth = builtIn.OAuth;
                provider.Acp = builtIn.Acp;
                // Same reasoning as the two lines above: the probe is a manifest fact, refreshed every load.
                provider.KeyValidation = builtIn.KeyValidation;
                provider.Balance = builtIn.Balance;
                provider.CapabilitySource = builtIn.CapabilitySource;
                provider.ExtraHeaders = builtIn.ExtraHeaders;
                provider.RequestSemantics = builtIn.RequestSemantics;
                provider.WebToolsBackend = provider.WebToolsBackend.Length == 0
                    ? builtIn.WebToolsBackend : provider.WebToolsBackend;
                provider.ServerTools = [.. builtIn.ServerTools ?? []];
                provider.Protocol = builtIn.Protocol;
                provider.DeclaredProtocols = builtIn.DeclaredProtocols;
                // Older saves persisted the shipped window alongside user settings. Refresh those defaults
                // without touching other saved values or per-model overrides.
                if (provider.MaxContextTokens is null || (provider.Id, provider.MaxContextTokens) is
                    ("orcarouter", 128_000 or 256_000) or ("github-copilot", 264_000 or 256_000) or
                    ("google-gemini" or "antigravity-cli-acp" or "xiaomi" or "xiaomi-token-plan-cn", 1_048_576))
                    provider.MaxContextTokens = builtIn.MaxContextTokens;
            }

            cachedModelLists.TryGetValue(provider.Id, out var modelCache);
            provider.ReasoningModels = MergeReasoningModels(
                builtIn?.ReasoningModels,
                modelCache?.ReasoningModels);
            provider.ModelCapabilities = ReportedCapabilities(modelCache?.Capabilities);
            provider.AcpCatalogProbe = provider.IsAcp ? ProbeAcpCatalogAsync : null;
            // A prompt the server refused for missing credentials outlives a restart: the probe's session/new
            // answers from the local session file either way, so it cannot tell and must not paint the provider
            // as signed in. The remembered refusal stands until a sign-in or a prompt that succeeds clears it.
            if (provider.IsAcp && provider.AcpPromptAuthFailed)
                provider.AcpStatus = new AcpProbeStatus(AcpProbeStates.AuthRequired, AuthFailedOnPrompt: true);
        }

        LoadCredentials();
        Execution.Changed?.Invoke();
    }

    private void LoadCredentials()
    {
        _credentialList.Clear();
        var loaded = _credentials.Load();
        _credentialList.AddRange(loaded);
        // Persist mappings recovered from older valid token bundles before they can be cleared.
        if (_credentialList.Any(c => c.OpenAiRegistration is not null))
            _credentials.Save(_credentialList, writeSecrets: false);

        // Migration: no credential file, but the provider list has a legacy key stored under the provider id.
        // Writing the migrated list immediately is deliberate — it makes the upgrade a one-time event rather
        // than a condition re-evaluated on every launch.
        if (_credentialList.Count == 0)
        {
            var legacy = CredentialStore.MigrateFromProviders(_providerList);
            if (legacy.Count > 0)
            {
                _credentialList.AddRange(legacy);
                _credentials.Save(_credentialList, writeSecrets: false);
            }
        }

        foreach (var provider in _providerList)
        {
            // Keep every saved credential intact even when an older installation stored several; the oldest is the
            // one this provider answers with, and removing it leaves the provider signed out rather than
            // silently adopting a sibling row.
            var owned = _credentialList.Where(credential => credential.ProviderId == provider.Id).ToList();
            provider.Credential = provider.SelectedCredentialId is { } selected
                ? owned.FirstOrDefault(credential => credential.Id == selected)
                : owned.OrderBy(credential => credential.CreatedAt).FirstOrDefault();
            BindOpenAiTokens(provider);
            BindGoogleTokens(provider);
        }
    }

    internal ProviderCredential? CredentialFor(string providerId)
        => _providerList.FirstOrDefault(provider => provider.Id == providerId)?.Credential;
    internal IReadOnlyList<ProviderCredential> Credentials => _credentialList;
    internal bool HasPlanCredentials(string providerId)
        => _credentialList.Any(credential => credential.ProviderId == providerId
            && credential.Secret is not null && IsPlanCredential(credential));

    internal ProviderCredential? AddCredential(string providerId, string label, string? secret, string source)
    {
        if (_providerList.FirstOrDefault(candidate => candidate.Id == providerId) is not { } provider) return null;
        if (!string.IsNullOrEmpty(secret) && !CanStoreSecrets) return null;
        if (provider.RequiresCredential && string.IsNullOrEmpty(secret)) return null;
        // One credential per provider, so a key replaces whatever it already held — including a ChatGPT plan
        // registration, whose fields are cleared here rather than left behind on a record that now speaks apiKey.
        return UpsertCredential(provider, secret, source, authKind: "apiKey", accountId: null, scope: null,
            explicitLabel: label.Trim(), clearPlanState: true);
    }

    internal ProviderCredential? AddOAuthCredential(string providerId, string? accountId, string? scope, string secret, string authKind = "apiKey")
    {
        if (!CanStoreSecrets) return null;
        // A sign-in that came back without a key did not authenticate anything. Storing the record anyway would
        // overwrite a working secret on re-auth and mark the provider as ready while the client factory still
        // refuses it — the state this guard exists to keep out.
        if (string.IsNullOrEmpty(secret)) return null;
        if (_providerList.FirstOrDefault(candidate => candidate.Id == providerId) is not { } provider) return null;
        var label = accountId is { Length: > 0 } ? AccountLabel(providerId, accountId) : "";
        return UpsertCredential(provider, secret, CredentialSources.OAuth, authKind, accountId, scope,
            explicitLabel: label, clearPlanState: false);
    }

    private ProviderCredential? UpsertCredential(
        ModelProvider provider,
        string? secret,
        string source,
        string authKind,
        string? accountId,
        string? scope,
        string explicitLabel,
        bool clearPlanState)
    {
        using var metadata = _credentials.LockMetadata();
        if (!_providers.IsConfigured(provider.Id)) return null;

        var existing = CredentialFor(provider.Id);
        if (existing is not null)
        {
            lock (existing)
            {
                if (!string.IsNullOrEmpty(secret))
                {
                    _secrets!.Write(existing.Id, secret);
                    existing.Secret = secret;
                }
                existing.AuthKind = authKind;
                existing.AccountId = accountId;
                existing.Scope = scope;
                if (clearPlanState)
                {
                    existing.OpenAiRegistration = null;
                    existing.PlanUsagePaused = false;
                }
                existing.Source = source;
                if (explicitLabel.Length > 0) existing.Label = explicitLabel;
                BindOpenAiTokens(provider);
                BindGoogleTokens(provider);
                SaveCredentials(writeSecrets: false);
            }
            Execution.Changed?.Invoke();
            return existing;
        }

        var credential = new ProviderCredential
        {
            Id = "cred-" + Guid.NewGuid().ToString("N")[..12],
            ProviderId = provider.Id,
            Label = explicitLabel.Length > 0 ? explicitLabel : DefaultCredentialLabel(provider.Id),
            Source = source,
            AuthKind = authKind,
            AccountId = accountId,
            Scope = scope,
            Secret = string.IsNullOrEmpty(secret) ? null : secret,
        };

        if (credential.Secret is { Length: > 0 }) _secrets!.Write(credential.Id, credential.Secret);
        _credentialList.Add(credential);
        SaveCredentials(writeSecrets: false);
        provider.Credential = credential;
        provider.SelectedCredentialId = credential.Id;
        BindOpenAiTokens(provider);
        BindGoogleTokens(provider);
        _providers.Save(_providerList);
        InvalidateProviderBalance(provider.Id);
        Execution.Changed?.Invoke();
        return credential;
    }

    private void BindOpenAiTokens(ModelProvider provider)
    {
        if (provider.Id == "openai")
        {
            var mode = provider.IsOpenAiPlan ? "plan:" + provider.Credential!.Id
                : provider.IsOpenAiOAuth ? "openaiOAuth" : "apiKey";
            var cached = _modelLists.Load().FirstOrDefault(entry => entry.Id == ModelCacheId(provider.Id));
            if (provider.ModelAuthKind != mode)
            {
                provider.Models.Clear();
                provider.Model = "";
                provider.ModelAuthKind = mode;
                var reported = cached?.Models ?? [];
                var defaults = PresetDefaultModelIds(provider, reported);
                provider.Models.AddRange(reported.Where(defaults.Contains).Select(name => new ProviderModel { Name = name }));
                provider.Normalize();
                _providers.Save(_providerList);
            }
            var preset = AiProviderManifest.CreateBuiltIn(provider.Id);
            provider.ReasoningModels = MergeReasoningModels(preset?.ReasoningModels, cached?.ReasoningModels);
            provider.ModelCapabilities = ReportedCapabilities(cached?.Capabilities);
        }
        provider.OpenAiTokenProvider = provider.IsOpenAiPlan && provider.Credential is { } credential && _secrets is not null
            ? new OpenAiDynamicTokenSession(provider, credential, _secrets, OpenAiDynamicTokenExchange.Create(), _authRoot).GetAsync
            : null;
    }

    private void BindGoogleTokens(ModelProvider provider)
    {
        provider.GoogleTokenProvider = provider.IsGoogleOAuth && provider.Credential is { } credential && _secrets is not null
            ? new GoogleOAuthTokenSession(provider, credential, _secrets, _oauthHttp).GetAsync
            : null;
    }

    private string ModelCacheId(string providerId)
        => _providerList.FirstOrDefault(provider => provider.Id == providerId) is { } provider
            ? provider.IsOpenAiPlan ? providerId + ":plan:" + provider.Credential!.Id
                : provider.IsOpenAiOAuth ? providerId + ":openaiOAuth" : providerId
            : providerId;
    private string AccountLabel(string providerId, string accountId)
    {
        var name = _providerList.FirstOrDefault(provider => provider.Id == providerId)?.Name ?? providerId;
        // The id can be long; the tail is the distinctive part of a numeric account id, so keep that.
        var shown = accountId.Length <= 12 ? accountId : "…" + accountId[^12..];
        return name + " · " + shown;
    }

    private string DefaultCredentialLabel(string providerId)
        => _providerList.FirstOrDefault(provider => provider.Id == providerId)?.Name ?? providerId;
    private static bool IsPlanCredential(ProviderCredential credential)
    {
        if (credential.ProviderId != "openai" || credential.AuthKind != "openaiOAuth") return false;
        if (credential.OpenAiRegistration is not null) return true; // A stale process must not delete a renewed session.
        if (credential.Secret is null) return true; // A missing secret cannot prove this is not a plan account.
        try { return OpenAiTokens.Decode(credential.Secret).IsDynamicRegistration; }
        catch (InvalidOperationException) { return true; } // Never delete an unreadable OAuth credential without its lock.
    }

    internal bool RemoveCredential(string credentialId)
    {
        var credential = _credentialList.FirstOrDefault(candidate => candidate.Id == credentialId);
        if (credential is null || IsPlanCredential(credential)) return false;

        GoogleOAuthTokens? googleTokensToRevoke = null;
        lock (credential)
        {
            if (string.Equals(credential.AuthKind, GoogleOAuthTokens.AuthKind, StringComparison.Ordinal))
                GoogleOAuthTokens.TryDecode(credential.Secret, out googleTokensToRevoke);
            _credentials.DeleteSecret(credential.Id);
            _credentialList.Remove(credential);
            credential.Secret = null;
            if (_providerList.FirstOrDefault(provider => provider.Id == credential.ProviderId) is { } provider
                && ReferenceEquals(provider.Credential, credential))
            {
                provider.Credential = null;
                // An empty selection deliberately prevents old saved accounts from being auto-selected on restart.
                provider.SelectedCredentialId = "";
                provider.OpenAiTokenProvider = null;
                provider.GoogleTokenProvider = null;
                _providers.Save(_providerList);
            }
        }

        _credentials.Save(_credentialList, writeSecrets: false);
        Execution.Changed?.Invoke();
        if (googleTokensToRevoke is not null)
            _ = TryRevokeGoogleAsync(googleTokensToRevoke, CancellationToken.None);
        return true;
    }

    private (ModelProvider? Provider, ProviderModel? Model) FindProviderModel(
        string providerId,
        string name,
        bool enabledOnly = false)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return (null, null);
        var trimmed = name.Trim();
        var model = provider.Models.FirstOrDefault(candidate =>
            (!enabledOnly || candidate.Enabled)
            && string.Equals(candidate.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        return (provider, model);
    }

    internal ProviderModel? AddModel(string providerId, string name)
        => AddModel(providerId, name, acceptEnabled: false);

    private ProviderModel? AddModel(string providerId, string name, bool acceptEnabled)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return null;
        var (provider, model) = FindProviderModel(providerId, trimmed);
        if (provider is null) return null;

        if (model is not null)
        {
            if (model.Enabled) return acceptEnabled ? model : null;
            return SetModelEnabled(providerId, model.Name, true) ? model : null;
        }

        model = new ProviderModel { Name = trimmed };
        provider.Models.Add(model);
        provider.Normalize();
        SaveProviders();
        return model;
    }

    internal bool RemoveModel(string providerId, string name)
    {
        var (provider, model) = FindProviderModel(providerId, name, enabledOnly: true);
        if (provider is null || model is null) return false;

        RemoveModels(provider, [model]);
        return true;
    }

    internal int RemoveAllModels(string providerId)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return 0;

        var models = provider.Models.Where(model => model.Enabled).ToList();
        if (models.Count > 0) RemoveModels(provider, models);
        return models.Count;
    }

    private void RemoveModels(ModelProvider provider, IReadOnlyList<ProviderModel> models)
    {
        var reported = CachedModels(provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models)
        {
            // Removing a reported model opts it out of defaults on future refreshes. A name never supplied
            // by the catalog can be removed outright, since a refresh could not put it back.
            if (reported.Contains(model.Name)) model.Enabled = false;
            else provider.Models.Remove(model);
        }
        provider.Normalize();
        SaveProviders();
    }

    internal bool SetModelEnabled(string providerId, string name, bool enabled)
    {
        var (provider, model) = FindProviderModel(providerId, name);
        if (provider is null || model is null) return false;

        if (model.Enabled == enabled) return true;

        model.Enabled = enabled;
        if (enabled && !provider.Models.Any(candidate => candidate.InUse && candidate.Enabled))
        {
            model.InUse = true;
        }
        else if (!enabled && model.InUse)
        {
            model.InUse = false;
            if (provider.Models.FirstOrDefault(candidate => candidate.Enabled) is { } next)
                next.InUse = true;
        }

        provider.Normalize();
        SaveProviders();
        return true;
    }

    internal bool SetProviderEnabled(string providerId, bool enabled)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return false;

        if (provider.Enabled == enabled) return true;

        provider.Enabled = enabled;
        SaveProviders();
        return true;
    }

    internal bool SetPreferredAuthMethod(string providerId, string? method)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return false;

        if (provider.PreferredAuthMethod == method) return true;

        provider.PreferredAuthMethod = method;
        SaveProviders();
        return true;
    }

    internal bool SetModelContextTokens(string providerId, string name, int? tokens)
    {
        var (_, model) = FindProviderModel(providerId, name);
        if (model is null) return false;

        var corrected = tokens is > 0 ? tokens : null;
        if (model.MaxContextTokens == corrected) return true;

        model.MaxContextTokens = corrected;
        SaveProviders();
        Execution.Changed?.Invoke();
        return true;
    }

    internal bool SetModelReasoningEfforts(string providerId, string name, IReadOnlyList<string>? efforts)
    {
        var (_, model) = FindProviderModel(providerId, name);
        if (model is null) return false;
        if (efforts is not null && (efforts.Count == 0 || efforts.Any(level => !ChatReasoningEfforts.IsTier(level))))
            return false;
        model.ReasoningEfforts = efforts?.ToList();
        _providers.Save(_providerList);
        Sessions.RefreshReasoningConfiguration(providerId, name);
        Execution.Changed?.Invoke();
        return true;
    }

    internal (int Tokens, int OutputReserve, CapabilitySource Source) ContextWindowFor(string providerId, string name)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        var window = ContextBudget.For(provider, name);
        return (window.Tokens, window.OutputReserve, window.Source);
    }

    internal bool EnableCatalogModel(string providerId, string name)
    {
        var trimmed = name.Trim();
        var reported = CachedModels(providerId).FirstOrDefault(candidate =>
            string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase));
        return reported is not null && AddModel(providerId, reported, acceptEnabled: true) is not null;
    }

    internal IReadOnlyList<ModelProvider> AvailablePresets()
        => AiProviderManifest.Load()
            .Where(entry => !entry.Hidden && _providerList.All(provider => provider.Id != entry.Id))
            .Select(entry => AiProviderManifest.CreateBuiltIn(entry.Id))
            .OfType<ModelProvider>()
            .ToList();
    internal ModelProvider? AddPreset(string presetId)
    {
        if (_providerList.Any(provider => provider.Id == presetId)) return null;
        if (AiProviderManifest.CreateBuiltIn(presetId) is not { } provider) return null;

        provider.AcpCatalogProbe = provider.IsAcp ? ProbeAcpCatalogAsync : null;
        PersistNewProvider(provider);
        Execution.Changed?.Invoke();
        return provider;
    }

    private void PersistNewProvider(ModelProvider provider)
    {
        _providers.Save([.. _providerList, provider]);
        _providerList.Add(provider);
    }

    internal void SaveProviders()
    {
        _providers.Save(_providerList);
        Execution.Changed?.Invoke();
    }

    internal void MarkProviderUsed(string providerId, DateTimeOffset? at = null)
    {
        var provider = _providerList.FirstOrDefault(p => p.Id == providerId);
        if (provider is null) return;
        var now = at ?? DateTimeOffset.UtcNow;
        if (provider.LastUsedAt is { } previous && now - previous < TimeSpan.FromSeconds(60)) return;
        provider.LastUsedAt = now;
        try
        {
            SaveProviders();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not persist provider last-used timestamp: {0}", ex.Message);
        }
    }

    internal IReadOnlyDictionary<string, DateTimeOffset> ProviderLastUsedTimes()
    {
        var times = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var provider in _providerList)
        {
            if (provider.LastUsedAt is { } recorded)
                times[provider.Id] = recorded;
        }
        foreach (var summary in Sessions.Conversations.Concat(Sessions.ArchivedConversations))
        {
            if (summary.MessageCount <= 0 || string.IsNullOrEmpty(summary.ProviderId)) continue;
            var usedAt = summary.EngagedAt ?? summary.UpdatedAt;
            if (!times.TryGetValue(summary.ProviderId, out var current) || usedAt > current)
                times[summary.ProviderId] = usedAt;
        }
        return times;
    }

    internal void RetrySecretReads()
    {
        if (_secrets is null) return;
        _secrets.InvalidateCache();
        foreach (var credential in _credentialList)
        {
            lock (credential)
            {
                if (credential.Secret is null) credential.Secret = _secrets.Read(credential.Id);
            }
        }
        foreach (var provider in _providerList)
        {
            BindOpenAiTokens(provider);
            BindGoogleTokens(provider);
        }
        Execution.Changed?.Invoke();
    }

    internal void SaveCredentials(bool writeSecrets = true)
    {
        _credentials.Save(_credentialList, writeSecrets);
        Execution.Changed?.Invoke();
    }

    internal ProviderCredential? SetApiKey(string providerId, string key)
        => string.IsNullOrWhiteSpace(key) ? null : AddCredential(providerId, "", key, CredentialSources.ApiKey);
    internal async Task<ProviderCredential> SavePlanCredentialAsync(ModelProvider provider, ProviderCredential? selected,
        OpenAiTokens? previous, string? observedSecret, OpenAiTokens tokens, CancellationToken cancellationToken)
    {
        if (_secrets is null) throw new InvalidOperationException("Secret storage is unavailable.");
        await using var credentialLock = previous is not null && selected is not null
            ? await OpenAiDynamicTokenSession.LockCredentialAsync(_authRoot, selected.Id, cancellationToken)
            : null;
        using var metadata = _credentials.LockMetadata();
        // A retained registration may have been removed while the browser was open. A missing token
        // alone cannot distinguish that case from the signed-out state in which this login started.
        if (!_providerList.Contains(provider) || !_providers.IsConfigured(provider.Id) || !ReferenceEquals(provider.Credential, selected)
            || (previous is not null && (selected?.Secret != observedSecret
                || !_credentials.MatchesProvider(provider.Id, _credentialList)
                || _secrets.ReadPersisted(selected!.Id) != observedSecret)))
            throw new InvalidOperationException("The provider credential changed during sign-in. Retry the request.");
        if (previous is not null && (previous.ClientId != tokens.ClientId || previous.HostId != tokens.HostId
            || previous.Issuer != tokens.Issuer || previous.Subject != tokens.Subject))
            throw new InvalidOperationException("The signed-in OpenAI account does not match the saved registration.");
        // A legacy credential cannot be converted, but a successful sign-in replaces it in place: a second row
        // would leave behind an account that can only ever ask the user to sign in again. An API-key row is
        // left alone (signing in with ChatGPT must not destroy it), and "add another account" also adds a row.
        var replacing = selected is not null && (previous is not null || (selected.AuthKind == "openaiOAuth" && !provider.IsOpenAiPlan));
        var credential = replacing ? selected! : new ProviderCredential
        {
            Id = Guid.NewGuid().ToString("N"), ProviderId = provider.Id, Source = CredentialSources.OAuth,
            AuthKind = "openaiOAuth", Label = tokens.Email ?? "ChatGPT",
        };
        var encoded = tokens.Encode();
        var oldSecret = credential.Secret;
        var oldScope = credential.Scope;
        var oldAccount = credential.AccountId;
        var oldRegistration = credential.OpenAiRegistration;
        var added = !_credentialList.Contains(credential);
        var metadataSaved = false;
        try
        {
            credential.Scope = tokens.Scope;
            credential.AccountId = tokens.Subject;
            credential.OpenAiRegistration = OpenAiRegistration.FromTokens(tokens);
            if (added) _credentialList.Add(credential);
            // Make the non-secret identity durable first. A crash cannot strand an unreferenced new token.
            _credentials.Save(_credentialList, writeSecrets: false);
            metadataSaved = true;
            _secrets.Write(credential.Id, encoded);
            credential.Secret = encoded;
        }
        catch
        {
            credential.Secret = oldSecret;
            // If metadata was saved, keep its valid registration so the account remains recoverable.
            if (!metadataSaved)
            {
                credential.Scope = oldScope;
                credential.AccountId = oldAccount;
                credential.OpenAiRegistration = oldRegistration;
                if (added) _credentialList.Remove(credential);
            }
            throw;
        }
        provider.Credential = credential;
        provider.SelectedCredentialId = credential.Id;
        provider.PreferredAuthMethod = ProviderAuthMethods.OAuth;
        BindOpenAiTokens(provider);
        _providers.Save(_providerList);
        Execution.Changed?.Invoke();
        return credential;
    }

    internal async Task<OAuthSignInOutcome?> SignInWithOAuthAsync(
        string providerId,
        Action<string>? onManualUrl = null,
        CancellationToken cancellationToken = default,
        IProgress<DeviceCodeChallenge>? deviceProgress = null,
        Action<IOpenAiLoginAttempt>? openAiProgress = null)
    {
        if (!CanStoreSecrets) return null;

        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider?.OAuth is not { IsUsableFlow: true } oauth) return null;

        using var ownedHttp = _oauthHttp is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) } : null;
        var http = _oauthHttp ?? ownedHttp!;
        void OpenOrReport(string url)
        {
            // Try the browser first; when that fails the URL is handed to the caller instead of being
            // swallowed, because a sign-in with no browser and no link is a dead end.
            if (!BrowserOpener(url)) onManualUrl?.Invoke(url);
        }

        try
        {
            // No ConfigureAwait(false): the continuation calls AddOAuthCredential → SaveCredentials → Changed,
            // which ChatPanel.Reload consumes by mutating Avalonia controls. Keep it on the captured UI context
            // (same rule as RefreshModelsAsync), or the sign-in would touch the visual tree from a worker thread.
            //
            // The manifest chooses the protocol rather than a provider-id branch. Browser key sign-ins
            // share the loopback exchange; device codes and renewable ChatGPT sessions keep their own flows.
            if (oauth.EffectiveFlow == ProviderOAuthFlows.OpenAi)
            {
                var selected = provider.Credential;
                var observedSecret = selected?.Secret;
                // A provider owns one credential, so this sign-in resumes the registration the current one carries
                // instead of registering another host; a first sign-in has nothing to resume and starts clean.
                var previous = !provider.IsOpenAiPlan ? null
                    : selected?.HasSecret == true ? OpenAiTokens.Decode(observedSecret!)
                    : selected?.OpenAiRegistration?.AuthorizationContext();
                var hostId = previous?.HostId ?? new OpenAiHostIdStore(_authRoot).GetOrCreate();
                var tokens = await new OpenAiDynamicLogin(OpenAiDynamicTokenExchange.Create()).SignInAsync(
                    hostId, previous, attempt => openAiProgress?.Invoke(attempt), url => { BrowserOpener(url); }, cancellationToken);
                if (!_providerList.Contains(provider) || !ReferenceEquals(provider.Credential, selected))
                    return new OAuthSignInOutcome(Error: "The provider credential changed during sign-in. Retry the request.");
                var saved = await SavePlanCredentialAsync(provider, selected, previous, observedSecret, tokens, cancellationToken);
                return new OAuthSignInOutcome(Credential: saved);
            }
            if (oauth.EffectiveFlow == ProviderOAuthFlows.GooglePkce)
            {
                var selected = provider.Credential;
                var observedSecret = selected?.Secret;
                var observedAuthKind = selected?.AuthKind;
                var timeout = OAuthTimeout == BrowserKeyOAuthFlow.DefaultTimeout
                    ? GoogleOAuthLogin.DefaultTimeout
                    : OAuthTimeout;
                var tokens = await new GoogleOAuthLogin(http, OpenOrReport, timeout)
                    .SignInAsync(oauth, cancellationToken);
                if (!_providerList.Contains(provider)
                    || !ReferenceEquals(provider.Credential, selected)
                    || selected?.Secret != observedSecret
                    || selected?.AuthKind != observedAuthKind)
                    return new OAuthSignInOutcome(Error: "The provider credential changed during sign-in. Retry the request.");
                var googleCredential = AddOAuthCredential(
                    providerId,
                    tokens.Email ?? tokens.Subject,
                    tokens.Scope,
                    tokens.Encode(),
                    authKind: GoogleOAuthTokens.AuthKind);
                return googleCredential is null
                    ? new OAuthSignInOutcome(Error: "The credential could not be stored.")
                    : new OAuthSignInOutcome(Credential: googleCredential);
            }
            var result = oauth.EffectiveFlow == ProviderOAuthFlows.DeviceCode
                ? await new DeviceCodeOAuthFlow(http, OpenOrReport, DeviceCodeWait)
                    .SignInAsync(oauth, deviceProgress, cancellationToken)
                : await new BrowserKeyOAuthFlow(http, OpenOrReport, OAuthTimeout).SignInAsync(oauth, cancellationToken);
            var credential = AddOAuthCredential(providerId, result.AccountId, result.Scope, result.Key);
            return credential is null
                ? new OAuthSignInOutcome(Error: "The credential could not be stored.")
                : new OAuthSignInOutcome(Credential: credential);
        }
        catch (OperationCanceledException)
        {
            return new OAuthSignInOutcome(Cancelled: true);
        }
        catch (TimeoutException)
        {
            return new OAuthSignInOutcome(Cancelled: true);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("granted scope '", StringComparison.OrdinalIgnoreCase))
        {
            // The scope check is the one failure the user can actually act on (re-run the flow and grant less),
            // so it is distinguished from a generic transport error.
            return new OAuthSignInOutcome(ScopeRejected: GrantedScopeOf(exception.Message));
        }
        catch (Exception exception)
        {
            return new OAuthSignInOutcome(Error: exception.Message);
        }
    }

    internal Func<string, bool> BrowserOpener { get; set; } = UrlLauncher.TryOpen;
    internal HttpClient? OAuthHttp
    {
        get => _oauthHttp;
        set => _oauthHttp = value;
    }

    internal async Task<KeyCheckOutcome> CheckApiKeyAsync(
        string providerId,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider?.KeyValidation is not { IsKnown: true } validation) return KeyCheckOutcome.Unsupported;
        if (!AiProviderEntry.IsUsableBaseUrl(provider.BaseUrl)) return KeyCheckOutcome.Unreachable;
        if (!CanStoreSecrets) return KeyCheckOutcome.Unsupported;

        try
        {
            // Not disposed when injected: the caller owns it and may reuse it for several probes. Disposing
            // here would make the second key check fail with ObjectDisposedException, which this method
            // reports as Unreachable — "could not ask" — for a reason that has nothing to do with the network.
            using var owned = _oauthHttp is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) } : null;
            var isGemini = validation.Type == AiProviderKeyValidation.GeminiModels;
            using var request = isGemini
                ? GeminiModelsSource.CreateRequest(provider, apiKey)
                : new HttpRequestMessage(HttpMethod.Get, provider.BaseUrl.TrimEnd('/') + validation.Path);
            if (!isGemini)
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                // Include the same static headers as inference, such as Anthropic's API version.
                ProviderStaticHeaders.ApplyTo(request, provider.Headers);
            }

            using var response = await (_oauthHttp ?? owned!).SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return KeyCheckOutcome.Accepted;

            // A missing route or service failure is not a verdict about the key.
            var rejected = isGemini
                ? await GeminiModelsSource.IsKeyRejectedAsync(response, cancellationToken).ConfigureAwait(false)
                : response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
            return rejected ? KeyCheckOutcome.Rejected : KeyCheckOutcome.Unreachable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return KeyCheckOutcome.Unreachable;
        }
        catch (Exception)
        {
            return KeyCheckOutcome.Unreachable;
        }
    }

    internal async Task<ModelFetchResult> RefreshModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return LogFailure(ModelFetchResult.Unreachable("No such provider."));

        var catalogCredential = provider.Credential;
        var catalogBaseUrl = provider.BaseUrl;
        var catalogAcpCommand = provider.EffectiveAcpCommand;
        var catalogAcp = provider.Acp?.Clone();
        var catalogMode = ModelCacheId(providerId);
        var catalogAccount = catalogCredential?.AccountId;

        // The injected client is *not* disposed. It is owned by whoever set ModelListHttp — the self-check reuses
        // one handler across a dozen fetches, and disposing it here would make every fetch after the first
        // fail with ObjectDisposedException, which surfaces as "the endpoint is unavailable" and reads like a
        // product bug. A client built here is ours, so only that one is disposed.
        HttpMessageHandler? ownedHandler = null;
        if (_modelListHttp is null)
        {
            var baseHandler = new HttpClientHandler { AllowAutoRedirect = false };
            ownedHandler = provider.IsGoogleOAuth && provider.GoogleTokenProvider is { } googleTokens
                ? new GoogleOAuthHttpHandler(googleTokens, baseHandler, disposeInnerHandler: true)
                : baseHandler;
        }
        using var owned = ownedHandler is null ? null : new HttpClient(ownedHandler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(20) };
        var client = _modelListHttp ?? owned!;
        // No ConfigureAwait(false) here: the continuation below ends in SaveProviders() → Changed, which is
        // consumed by ChatPanel.Reload — code that mutates Avalonia controls. It must resume on the captured
        // UI context; resuming on the thread pool would touch the visual tree from a worker thread and hang
        // the whole UI (a CPU-bound cross-thread re-entrancy, not a network wait).
        if (provider.NeedsOpenAiRelogin)
            return LogFailure(ModelFetchResult.Unreachable("This legacy ChatGPT credential requires signing in again."));
        var result = provider.IsOpenAiPlan
            ? await OpenAiPlanModels.FetchAsync(client, provider, cancellationToken)
            : await ModelList.FetchAsync(client, provider, cancellationToken);
        // An injected catalog transport keeps checks offline; those use the bundled or locally cached defaults.
        CustomModelDefaults? customDefaults = null;
        if (provider.IsCustom && !provider.IsAcp && result.Reachable && result.Models.Count > 0)
        {
            try { customDefaults = await _customModelDefaults.LoadAsync(owned is null ? null : PublicDefaultsHttp, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return ModelFetchResult.Unreachable("The model list request was cancelled."); }
        }
        if (!_providerList.Contains(provider) || !ReferenceEquals(provider.Credential, catalogCredential)
            || ModelCacheId(providerId) != catalogMode || provider.Credential?.AccountId != catalogAccount
            || provider.BaseUrl != catalogBaseUrl
            || !string.Equals(provider.EffectiveAcpCommand, catalogAcpCommand, StringComparison.Ordinal)
            || !AiProviderAcp.ConfigEquals(provider.Acp, catalogAcp))
            return LogFailure(ModelFetchResult.Unreachable("The provider settings changed during the catalog request. Retry the request."));
        if (!result.Reachable) return LogFailure(result);

        // Split against the *previous* fetch, not against nothing. "Not in this response" alone cannot tell a
        // retired model from a hand-written one — both are simply absent — and guessing wrong in either
        // direction is bad: dropping a name the user typed deletes work they did on purpose, and keeping one
        // the provider retired offers a name that will 404 on first use and blames their key.
        var cachedEntry = _modelLists.Load().FirstOrDefault(entry => entry.Id == ModelCacheId(providerId));
        var reported = cachedEntry?.Models ?? [];
        var kept = UnlistedModelsToKeep(provider, result.Models, reported).ToList();

        // An empty list is a real answer (rule 3 in ModelList): adopt it, so a provider that retired
        // everything shows nothing rather than showing what it used to serve.
        var previousModels = provider.Models.ToDictionary(model => model.Name, StringComparer.OrdinalIgnoreCase);
        var defaults = provider.IsCustom && !provider.IsAcp
            ? customDefaults?.SelectNew(result.Models,
                result.Models.Where(previousModels.ContainsKey).Concat(kept.Select(model => model.Name))) ?? []
            : PresetDefaultModelIds(provider, result.Models);
        provider.Models = result.Models
            .Where(name => previousModels.ContainsKey(name) || defaults.Contains(name))
            .Select(name => previousModels.GetValueOrDefault(name) ?? new ProviderModel { Name = name })
            .ToList();

        // Keep hand-written names the endpoint has never reported, and keep explicit opt-outs even if
        // the endpoint no longer lists their exact ID: a different alias can still name the same model.
        provider.Models.AddRange(kept);

        provider.Normalize();
        var declared = AiProviderManifest.CreateBuiltIn(providerId);
        var knownModels = result.Models.Concat(provider.Models.Select(model => model.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mergedReasoning = MergeRuntimeReasoning(cachedEntry?.ReasoningModels, result.ReasoningModels, knownModels);
        provider.ReasoningModels = MergeReasoningModels(declared?.ReasoningModels, mergedReasoning);
        provider.ModelCapabilities = ReportedCapabilities(result.Capabilities);
        _modelLists.Save(ModelCacheId(providerId), result.Models, mergedReasoning, result.Capabilities);
        SaveProviders();
        return result;

        ModelFetchResult LogFailure(ModelFetchResult failure)
        {
            if (cancellationToken.IsCancellationRequested || Execution.LogProvider?.Invoke() is not { } log)
                return failure;

            var secrets = SensitiveValues();
            var label = ModelCatalogFailure.Clean(provider is null ? providerId : $"{provider.Name} ({providerId})", secrets);
            var detail = failure.Diagnostic is { } diagnostic
                ? SecretRedaction.Redact(diagnostic, secrets)
                : ModelCatalogFailure.Clean(failure.Problem!, secrets);
            try
            {
                log.Write($"Model list refresh failed for {label}: {detail}", HubLog.Level.Error);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A log write failure must not replace the model refresh result shown to the user.
            }
            return failure;
        }
    }

    private static HashSet<string> PresetDefaultModelIds(ModelProvider provider, IReadOnlyList<string> reported)
    {
        if (provider.EnableAllModelsByDefault)
            return new(reported, StringComparer.OrdinalIgnoreCase);
        if (provider.DefaultEnabledModels.Count > 0)
            return new(provider.DefaultEnabledModels, StringComparer.OrdinalIgnoreCase);
        // ACP presets without a curated default list auto-enable only the CLI's active/first model on first
        // refresh, keeping the rest of the catalog opt-in without cluttering the chat model picker.
        if (provider.IsAcp && reported.Count > 0)
            return new([reported[0]], StringComparer.OrdinalIgnoreCase);
        return new(StringComparer.OrdinalIgnoreCase);
    }

    internal IReadOnlyList<string> CachedModels(string providerId)
        => _modelLists.Load().FirstOrDefault(entry => entry.Id == ModelCacheId(providerId))?.Models ?? [];

    private Task<ModelCapabilityBatch> ProbeAcpCatalogAsync(ModelProvider provider, CancellationToken cancellationToken)
        => Execution.ProbeAcpAsync(provider, cancellationToken, forceRefresh: true);

    internal async Task<AcpProbeStatus?> ProbeAcpAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null || !provider.IsAcp) return null;

        var commandBefore = provider.EffectiveAcpCommand;
        await Execution.ProbeAcpAsync(provider, cancellationToken, forceRefresh: false);
        if (cancellationToken.IsCancellationRequested
            || !_providerList.Contains(provider)
            || !string.Equals(provider.EffectiveAcpCommand, commandBefore, StringComparison.Ordinal))
        {
            return null;
        }

        Execution.Changed?.Invoke();
        return provider.AcpStatus;
    }

    internal async Task<(bool Ok, string? Error)> AuthenticateAcpAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null || !provider.IsAcp)
            return (false, "No ACP provider matches this id.");
        await Execution.EvictAcpProviderAsync(providerId);
        var result = await AcpProcessHost.AuthenticateAsync(provider, cancellationToken);
        InvalidateProviderBalance(providerId);
        if (result.Ok) SaveProviders();
        else Execution.Changed?.Invoke();
        return result;
    }

    internal async Task<(bool Ok, string? Error)> LogoutAcpAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null || !provider.IsAcp)
            return (false, "No ACP provider matches this id.");
        await Execution.EvictAcpProviderAsync(providerId);
        var result = await AcpProcessHost.LogoutAsync(provider, cancellationToken);
        InvalidateProviderBalance(providerId);
        if (result.Ok) SaveProviders();
        else Execution.Changed?.Invoke();
        return result;
    }
    internal HttpClient? ModelListHttp
    {
        get => _modelListHttp;
        set => _modelListHttp = value;
    }

    private HttpClient? _modelListHttp;
    internal HttpClient? WebFetchHttp
    {
        get => _webFetchHttp;
        set => _webFetchHttp = value;
    }

    private HttpClient? _webFetchHttp;
    internal HttpClient? DeepSeekWebApiHttp { get; set; }
    internal TimeSpan OAuthTimeout { get; set; } = BrowserKeyOAuthFlow.DefaultTimeout;
    internal TimeSpan DeviceCodeWait { get; set; } = DeviceCodeOAuthFlow.DefaultWait;

    private HttpClient? _oauthHttp;
    /// <summary>
    /// Adds a custom endpoint. <paramref name = "problem"/> carries the text key of whatever stopped it, and is
    /// <c>null</c> on success: the caller shows it verbatim instead of guessing, which is how an empty model box
    /// once got reported as a rejected URL. The model may be empty — the endpoint's own catalog fills it in
    /// later, and a gateway that lists nothing can stay model-less without blocking the provider.
    /// </summary>
    internal ModelProvider? AddProvider(
        string name,
        string baseUrl,
        string model,
        string? apiKey,
        out string? problem,
        string? protocol = null,
        IReadOnlyDictionary<string, string>? customHeaders = null,
        AiProviderAcp? acp = null)
    {
        if (protocol is not null && !ModelProtocols.IsKnown(protocol))
        {
            problem = "ProviderWireApiInvalid";
            return null;
        }

        var isAcp = string.Equals(protocol, ModelProtocols.Acp, StringComparison.OrdinalIgnoreCase);
        var trimmedModel = model.Trim();
        var provider = new ModelProvider
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..12],
            Name = name.Trim(),
            IsCustom = true,
            BaseUrl = isAcp ? "" : baseUrl.Trim(),
            Protocol = protocol,
            Acp = isAcp ? AiProviderAcp.Normalize(acp) : null,
            AcpCatalogProbe = isAcp ? ProbeAcpCatalogAsync : null,
            CustomHeaders = isAcp || customHeaders is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : customHeaders.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            // No model, no row: a blank ProviderModel would render as an empty row in the list and read as a
            // model whose name is "".
            Models = trimmedModel.Length == 0 ? [] : [new ProviderModel { Name = trimmedModel, InUse = true }],
            // Whether the user's own endpoint demands a key is unknowable, so a custom provider is never
            // gated on one — declaring the key method says only that a key can be pasted here, which is what
            // keeps the 「鉴权」 entrance while leaving the provider usable keyless (a local server). Browser
            // sign-in is deliberately absent: there is no server to sign in to, so the picker would otherwise
            // invent a button that cannot work.
            AuthMethods = [isAcp ? ProviderAuthMethods.None : ProviderAuthMethods.ApiKey],
        };

        if ((problem = Validate(provider)) is not null) return null;
        problem = null;

        PersistNewProvider(provider);
        Execution.Changed?.Invoke();

        // The key becomes a credential, exactly as it would for a built-in provider. A custom endpoint that
        // wants no key simply gets none — that is the keyless case, not an error.
        if (!isAcp && !string.IsNullOrEmpty(apiKey))
        {
            var credential = AddCredential(provider.Id, "Default", apiKey, CredentialSources.ApiKey);
            // A platform without a secret store cannot persist a key; roll the provider back rather than
            // leaving a half-added entry behind.
            if (credential is null)
            {
                _providerList.Remove(provider);
                SaveProviders();
                problem = "ApiKeyPlatformUnsupported";
                return null;
            }
        }

        return provider;
    }

    /// <inheritdoc cref = "AddProvider"/>
    internal bool UpdateProvider(
        string providerId,
        string name,
        string baseUrl,
        string model,
        string? apiKey,
        out string? problem,
        string? protocol = null,
        IReadOnlyDictionary<string, string>? customHeaders = null,
        string? acpCommandOverride = null,
        AiProviderAcp? acp = null)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null)
        {
            // No field is to blame: the row being edited no longer exists.
            problem = null;
            return false;
        }

        if (provider.IsCustom && protocol is not null && !ModelProtocols.IsKnown(protocol))
        {
            problem = "ProviderWireApiInvalid";
            return false;
        }

        var wasAcp = provider.IsAcp;
        var oldAcp = provider.Acp;
        var targetProtocol = provider.IsCustom ? protocol ?? provider.Protocol : provider.Protocol;
        var targetIsAcp = string.Equals(targetProtocol, ModelProtocols.Acp, StringComparison.OrdinalIgnoreCase);
        var normalizedAcp = provider.IsCustom
            ? (targetIsAcp ? AiProviderAcp.Normalize(acp ?? provider.Acp) : null)
            : provider.Acp;
        var normalizedAcpCommand = acpCommandOverride is null
            ? provider.AcpCommandOverride
            : string.IsNullOrWhiteSpace(acpCommandOverride) ? null : acpCommandOverride.Trim();
        var enteredUrl = baseUrl.Trim();
        var presetUrl = provider.EditablePresetBaseUrl;
        var urlOverride = presetUrl is not null && enteredUrl.Length > 0 && enteredUrl != presetUrl
            ? enteredUrl : null;
        var edited = new ModelProvider
        {
            Id = provider.Id,
            Name = provider.IsCustom ? name.Trim() : provider.Name,
            IsCustom = provider.IsCustom,
            BaseUrl = provider.IsCustom ? (targetIsAcp ? "" : enteredUrl) : urlOverride ?? presetUrl ?? provider.BaseUrl,
            BaseUrlOverride = urlOverride,
            Protocol = targetProtocol,
            Acp = normalizedAcp,
            AcpCommandOverride = targetIsAcp ? normalizedAcpCommand : null,
            CustomHeaders = provider.IsCustom
                ? (targetIsAcp
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : customHeaders is not null
                        ? customHeaders.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                        : provider.CustomHeaders)
                : provider.CustomHeaders,
        };
        if ((problem = Validate(edited)) is not null) return false;
        problem = null;

        // Rotate through the existing credential path before changing configuration, so a refused key
        // cannot leave a half-applied endpoint edit. A blank key deliberately leaves the credential alone.
        if (!edited.IsAcp && !string.IsNullOrEmpty(apiKey)
            && AddCredential(providerId, "", apiKey, CredentialSources.ApiKey) is null)
        {
            problem = "ApiKeyPlatformUnsupported";
            return false;
        }

        var acpChanged = wasAcp != edited.IsAcp
            || provider.AcpCommandOverride != edited.AcpCommandOverride
            || !AiProviderAcp.ConfigEquals(oldAcp, edited.Acp);

        provider.Name = edited.Name;
        provider.BaseUrl = edited.BaseUrl;
        provider.BaseUrlOverride = edited.BaseUrlOverride;
        provider.Protocol = edited.Protocol;
        provider.Acp = edited.Acp;
        provider.AcpCatalogProbe = edited.IsAcp ? ProbeAcpCatalogAsync : null;
        if (provider.IsCustom)
            provider.AuthMethods = [edited.IsAcp ? ProviderAuthMethods.None : ProviderAuthMethods.ApiKey];
        if (acpChanged)
        {
            provider.AcpStatus = null;
            provider.AcpPromptAuthFailed = false;
            InvalidateProviderBalance(providerId);
        }
        provider.AcpCommandOverride = edited.AcpCommandOverride;
        provider.CustomHeaders = edited.CustomHeaders;

        // Endpoint-only edits must not touch the model list or its activation flags. Legacy callers can
        // still rename the active model without using Model's inserting setter.
        var renamed = model.Trim();
        if (!string.Equals(renamed, provider.Model, StringComparison.Ordinal))
        {
            if (provider.ActiveModel is { } current)
            {
                // A rename onto an existing name keeps that row rather than creating a duplicate.
                if (provider.Models.Any(candidate => !ReferenceEquals(candidate, current)
                        && string.Equals(candidate.Name, renamed, StringComparison.OrdinalIgnoreCase)))
                    provider.Models.Remove(current);
                else
                    current.Name = renamed;
            }
            else if (renamed.Length > 0)
            {
                provider.Models.Add(new ProviderModel { Name = renamed, InUse = true });
            }
            provider.Normalize();
        }

        SaveProviders();
        if (!wasAcp && provider.IsAcp && provider.Credential is not null)
            DisconnectProvider(providerId);
        if (acpChanged && (wasAcp || provider.IsAcp))
            _ = Execution.EvictAcpProviderAsync(provider.Id);
        return true;
    }

    internal async Task<ProviderRemoval> RemoveProviderAsync(string providerId, Func<Task<bool>>? confirm, Action? onRemoved)
    {
        var provider = _providerList.FirstOrDefault(p => p.Id == providerId);
        if (provider is null) return ProviderRemoval.Missing;
        var selection = provider.SelectedCredentialId;
        var accounts = _credentialList.Where(c => c.ProviderId == providerId).OrderBy(c => c.Id, StringComparer.Ordinal)
            .Select(c => (Credential: c, c.Secret, Plan: IsPlanCredential(c))).ToArray();
        if (confirm is not null && !await confirm()) return ProviderRemoval.Cancelled;

        var locks = new List<FileStream>();
        var revoke = new List<OpenAiTokens>();
        var revokeGoogle = new List<GoogleOAuthTokens>();
        var erased = false;
        var removed = false;
        var retained = false;
        var revoked = true;
        try
        {
            foreach (var account in accounts.Where(a => a.Plan))
                locks.Add(await OpenAiDynamicTokenSession.LockCredentialAsync(_authRoot, account.Credential.Id, default));
            using var metadata = _credentials.LockMetadata();
            using var gate = _providers.SelectionMutex();
            ProviderStore.Acquire(gate);
            try
            {
                if (!_providerList.Contains(provider) || selection != provider.SelectedCredentialId || !_providers.HasSameSelection(providerId, selection)
                    || !_credentials.MatchesProvider(providerId, accounts.Select(a => a.Credential))
                    || accounts.Any(a => !_credentialList.Contains(a.Credential) || a.Plan != IsPlanCredential(a.Credential)))
                    return ProviderRemoval.CredentialsChanged;

                // Preflight all accounts before the first delete. File-backed stores can erase an individual
                // unreadable blob; a damaged shared bundle must stay untouched, including its other entries.
                var cleanup = new List<(ProviderCredential Credential, bool Erase, OpenAiTokens? Tokens, GoogleOAuthTokens? GoogleTokens)>();
                foreach (var (credential, observed, plan) in accounts)
                {
                    if (observed != credential.Secret) return ProviderRemoval.CredentialsChanged;
                    var (persisted, erase, readable) = _secrets is null ? (null, false, false) : _credentials.InspectForRemoval(credential.Id);
                    if (erase && persisted != observed) return ProviderRemoval.CredentialsChanged;
                    retained |= !erase;
                    var tokens = plan ? PlanTokensForSignOut(credential, persisted) : null;
                    if (plan && (!readable || (persisted is not null && tokens is null))) revoked = false;
                    GoogleOAuthTokens? googleTokens = null;
                    if (string.Equals(credential.AuthKind, GoogleOAuthTokens.AuthKind, StringComparison.Ordinal))
                        GoogleOAuthTokens.TryDecode(persisted, out googleTokens);
                    cleanup.Add((credential, erase, tokens, googleTokens));
                }

                // Non-secret cache writes can fail without costing the user an account. Keep metadata until
                // its secrets are gone and update each in-memory list only after its corresponding save.
                _modelLists.RemoveProvider(providerId);
                foreach (var (credential, erase, tokens, googleTokens) in cleanup)
                {
                    if (!erase) continue;
                    _credentials.DeleteSecret(credential.Id);
                    credential.Secret = null;
                    erased = true;
                    if (tokens is not null) revoke.Add(tokens);
                    if (googleTokens is not null) revokeGoogle.Add(googleTokens);
                }
                if (accounts.Length != 0)
                {
                    _credentials.Save(_credentialList.Where(c => c.ProviderId != providerId).ToList(), writeSecrets: false);
                    _credentialList.RemoveAll(c => c.ProviderId == providerId);
                    provider.Credential = null;
                    provider.OpenAiTokenProvider = null;
                    provider.GoogleTokenProvider = null;
                }
                _providers.Remove(providerId);
                _providerList.Remove(provider);
                removed = true;
            }
            finally { gate.ReleaseMutex(); }
        }
        finally
        {
            foreach (var gate in locks) gate.Dispose();
            try
            {
                if (removed || erased) Execution.Changed?.Invoke();
                if (removed)
                {
                    InvalidateProviderBalance(providerId);
                    onRemoved?.Invoke();
                }
                if (removed && provider.IsAcp) await Execution.EvictAcpProviderAsync(providerId);
            }
            finally
            {
                // Only revoke tokens actually erased, even if a later local write or notification failed.
                foreach (var tokens in revoke) revoked &= await TryRevokePlanAsync(tokens, default);
                foreach (var tokens in revokeGoogle) await TryRevokeGoogleAsync(tokens, default);
            }
        }
        return retained ? ProviderRemoval.RemovedWithStoredCredentials : revoked ? ProviderRemoval.Removed : ProviderRemoval.RemovedLocally;
    }

    internal Func<OpenAiTokens, CancellationToken, Task<bool>> RevokeOpenAiPlan { get; set; }
        = (tokens, cancellationToken) => OpenAiSessionRevocation.Create().RevokeAsync(tokens, cancellationToken);

    internal async Task<(bool Removed, bool Revoked)> DisconnectOpenAiPlanAsync(CancellationToken cancellationToken = default)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == "openai");
        if (provider?.IsOpenAiOAuth != true || provider.Credential is not { } credential || _secrets is null)
            return (false, false);
        await using var credentialLock = await OpenAiDynamicTokenSession.LockCredentialAsync(_authRoot, credential.Id, cancellationToken);
        if (!ReferenceEquals(provider.Credential, credential)) return (false, false);
        var tokens = PlanTokensForSignOut(credential, _secrets.ReadPersisted(credential.Id));
        if (tokens is not null) credential.OpenAiRegistration = OpenAiRegistration.FromTokens(tokens);
        // Durably retain the verified identity before deleting tokens, including after a crash or save conflict.
        if (credential.OpenAiRegistration is not null)
            _credentials.Save(_credentialList, writeSecrets: false);
        // Local deletion precedes network revocation so a crash cannot silently restore the session.
        _secrets.Delete(credential.Id);
        credential.Secret = null;
        provider.OpenAiTokenProvider = null;
        if (credential.OpenAiRegistration is null)
        {
            _credentialList.Remove(credential);
            provider.Credential = null;
            provider.SelectedCredentialId = "";
        }
        _credentials.Save(_credentialList, writeSecrets: false);
        _modelLists.Save("openai:plan:" + credential.Id, null);
        BindOpenAiTokens(provider);
        _providers.Save(_providerList);
        Execution.Changed?.Invoke();
        return (true, tokens is not null && await TryRevokePlanAsync(tokens, cancellationToken));
    }

    private static OpenAiTokens? PlanTokensForSignOut(ProviderCredential credential, string? persisted)
    {
        if (persisted is null) return null;
        OpenAiTokens tokens;
        try { tokens = OpenAiTokens.Decode(persisted); }
        catch (InvalidOperationException) { return null; } // A damaged payload still needs a local recovery path.
        if (!tokens.IsDynamicRegistration) return null;
        if (credential.OpenAiRegistration is { } saved && (saved.ClientId != tokens.ClientId || saved.HostId != tokens.HostId
            || saved.Issuer != tokens.Issuer || saved.Subject != tokens.Subject))
            throw new InvalidOperationException("The OpenAI credential changed during sign-out. Retry the request.");
        return tokens;
    }

    private async Task<bool> TryRevokePlanAsync(OpenAiTokens tokens, CancellationToken cancellationToken)
    {
        try { return await RevokeOpenAiPlan(tokens, cancellationToken); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<bool> TryRevokeGoogleAsync(GoogleOAuthTokens tokens, CancellationToken cancellationToken)
    {
        try
        {
            using var owned = _oauthHttp is null
                ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) }
                : null;
            return await GoogleOAuthLogin.RevokeAsync(_oauthHttp ?? owned!, tokens, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    internal bool DisconnectProvider(string providerId)
    {
        var provider = _providerList.FirstOrDefault(candidate => candidate.Id == providerId);
        if (provider is null) return false;

        // Refuse the entire operation rather than partially deleting accounts or bypassing plan revocation.
        if (_credentialList.Any(credential => credential.ProviderId == providerId && IsPlanCredential(credential))) return false;
        var removed = false;
        foreach (var credential in _credentialList.Where(credential => credential.ProviderId == providerId).ToList())
        {
            removed |= RemoveCredential(credential.Id);
        }

        if (removed)
        {
            provider.Credential = null;
            _credentials.Save(_credentialList, writeSecrets: false);
            InvalidateProviderBalance(providerId);
            Execution.Changed?.Invoke();
        }

        return removed;
    }


    internal string? ReadWebSearchApiKey(string providerId) => _webSearchCredentials.ReadApiKey(providerId);
    internal bool HasWebSearchApiKey(string providerId) => _webSearchCredentials.HasApiKey(providerId);
    internal void SaveWebSearchApiKey(string providerId, string? apiKey) => _webSearchCredentials.SaveApiKey(providerId, apiKey);
    internal void DeleteWebSearchApiKey(string providerId) => _webSearchCredentials.DeleteApiKey(providerId);

    internal IReadOnlyList<string> SensitiveValues()
    {
        var values = new List<string>();
        foreach (var credential in _credentialList)
        {
            if (credential.Secret is not { Length: > 0 } secret) continue;
            values.Add(secret);
            if (string.Equals(credential.AuthKind, GoogleOAuthTokens.AuthKind, StringComparison.Ordinal)
                && GoogleOAuthTokens.TryDecode(secret, out var tokens))
            {
                if (tokens.AccessToken is { Length: > 0 } access) values.Add(access);
                if (tokens.RefreshToken is { Length: > 0 } refresh) values.Add(refresh);
            }
        }
        values.AddRange(_webSearchCredentials.SensitiveValues());
        return values;
    }

    internal async Task<bool> ForgoStreamUsageAsync(string conversationId, ModelProvider provider)
    {
        var backedOff = false;
        await Execution.ApplyOnUiAsync(() =>
        {
            if (!_providerList.Contains(provider) || !provider.WantsStreamUsage) return;
            provider.ExtraOptions[ModelProvider.StreamUsageOption] = "false";
            _providers.Save(_providerList);
            Execution.Audit(conversationId, $"{provider.Name} declined the stream usage report; stopped asking");
            backedOff = true;
        }).ConfigureAwait(false);
        return backedOff;
    }

    internal Task NoteReasoningEvidenceAsync(string conversationId, ChatModelOption choice, string? effort, bool rejected)
    {
        if (effort is not { Length: > 0 } level || level == ChatReasoningEfforts.Default) return Task.CompletedTask;
        return UpdateReasoningCacheAsync(conversationId, choice, observed =>
        {
            var bucket = rejected ? observed.RejectedEfforts : observed.ObservedEfforts;
            var changed = false;
            if (!bucket.Contains(level, StringComparer.OrdinalIgnoreCase))
            {
                bucket.Add(level);
                changed = true;
            }
            if (!rejected && observed.ThinkingSupported != true)
            {
                observed.ThinkingSupported = true;
                changed = true;
            }
            return changed;
        }, $"Reasoning {(rejected ? "refused" : "confirmed")}: {level} on {choice.ModelName}", refreshSelection: rejected);
    }

    internal Task NoteThinkingUnsupportedAsync(string conversationId, ChatModelOption choice)
        => UpdateReasoningCacheAsync(conversationId, choice, observed =>
        {
            if (observed.ThinkingSupported == false) return false;
            observed.ThinkingSupported = false;
            return true;
        }, $"Thinking unsupported: {choice.ModelName}", refreshSelection: true);

    private async Task UpdateReasoningCacheAsync(
        string conversationId,
        ChatModelOption choice,
        Func<AiModelReasoning, bool> mutate,
        string auditMessage,
        bool refreshSelection)
    {
        await Execution.ApplyOnUiAsync(() =>
        {
            var provider = choice.Provider;
            if (!_providerList.Contains(provider)) return;
            var cache = _modelLists.Load().FirstOrDefault(entry => entry.Id == ModelCacheId(provider.Id));
            var reasoning = new Dictionary<string, AiModelReasoning>(StringComparer.OrdinalIgnoreCase);
            if (cache?.ReasoningModels is { } cached)
                foreach (var (name, profile) in cached)
                    reasoning[name] = profile.Clone();

            var observed = reasoning.GetValueOrDefault(choice.ModelName) ?? new AiModelReasoning();
            if (!mutate(observed)) return;
            reasoning[choice.ModelName] = observed;

            // Capabilities ride along: the same entry holds the windows the gateway reported, and Save replaces
            // the whole provider record — leaving them out would erase a model's window every time a reply
            // proved that model could think.
            _modelLists.Save(ModelCacheId(provider.Id), cache?.Models ?? [], reasoning, cache?.Capabilities);
            provider.ReasoningModels = MergeReasoningModels(
                AiProviderManifest.CreateBuiltIn(provider.Id)?.ReasoningModels, reasoning);
            if (refreshSelection) Sessions.RefreshReasoningConfiguration(provider.Id, choice.ModelName);
            Execution.Audit(conversationId, auditMessage);
            Execution.Changed?.Invoke();
        }).ConfigureAwait(false);
    }

    internal Task NoteLearnedWindowAsync(string conversationId, ChatModelOption choice, int tokens)
        => NoteWindowAsync(conversationId, choice, tokens, CapabilitySource.LearnedFromRefusal);
    internal Task NoteObservedWindowAsync(string conversationId, ChatModelOption choice, int tokens)
        => NoteWindowAsync(conversationId, choice, tokens, CapabilitySource.EndpointReported);
    private async Task NoteWindowAsync(string conversationId, ChatModelOption choice, int tokens, CapabilitySource source)
    {
        await Execution.ApplyOnUiAsync(() =>
        {
            var provider = choice.Provider;
            if (!_providerList.Contains(provider)) return;
            var cache = _modelLists.Load().FirstOrDefault(entry => entry.Id == ModelCacheId(provider.Id));
            var capabilities = new Dictionary<string, ModelCapabilities>(StringComparer.OrdinalIgnoreCase);
            if (cache?.Capabilities is { } cached)
                foreach (var (name, caps) in cached)
                    capabilities[name] = caps;

            var known = capabilities.GetValueOrDefault(choice.ModelName) ?? new ModelCapabilities();
            if (known.ContextTokens == tokens && known.Source == source) return;
            capabilities[choice.ModelName] = known.WithContext(tokens, source);

            _modelLists.Save(ModelCacheId(provider.Id), cache?.Models ?? [], cache?.ReasoningModels, capabilities);
            provider.ModelCapabilities = ReportedCapabilities(capabilities);
        }).ConfigureAwait(false);
    }


    private static string GrantedScopeOf(string message)
    {
        var start = message.IndexOf('\'') + 1;
        var end = message.IndexOf('\'', start);
        return start > 0 && end > start ? message[start..end] : "";
    }
    private static IEnumerable<ProviderModel> UnlistedModelsToKeep(
        ModelProvider provider,
        IReadOnlyList<string> fetched,
        IReadOnlyList<string> previouslyReported)
    {
        foreach (var model in provider.Models)
        {
            if (Contains(fetched, model.Name)) continue;
            if (model.Enabled && Contains(previouslyReported, model.Name)) continue;
            yield return model;
        }

        static bool Contains(IReadOnlyList<string> names, string name)
            => names.Any(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
    }
    /// <summary>
    /// Indexes what the endpoint said about its models, dropping the records that say nothing — "the endpoint told
    /// us" has to stay readable as a set of facts, and 205 empty records would not.
    ///
    /// <para>This used to merge a declared record with a fetched one field by field, because the manifest's per-model
    /// wire rode <see cref="ModelCapabilities.EndpointTypes"/> and whole-record replacement ate it. The wire has its
    /// own home now (<see cref="ModelProvider.DeclaredProtocols"/>), so nothing of the manifest's is left in this
    /// table: what remains is an observation, and the precedence question moved to
    /// <c>ChatClientFactory.ProtocolFor</c>, where one function owns it.</para>
    /// </summary>
    private static Dictionary<string, ModelCapabilities> ReportedCapabilities(
        IReadOnlyDictionary<string, ModelCapabilities>? fetched)
    {
        var result = new Dictionary<string, ModelCapabilities>(StringComparer.OrdinalIgnoreCase);
        if (fetched is null) return result;
        foreach (var (name, caps) in fetched)
            if (!caps.IsEmpty) result[name] = caps;

        return result;
    }

    private static Dictionary<string, AiModelReasoning> MergeRuntimeReasoning(
        IReadOnlyDictionary<string, AiModelReasoning>? cached,
        IReadOnlyDictionary<string, AiModelReasoning>? fetched,
        IReadOnlySet<string> knownModels)
    {
        var result = new Dictionary<string, AiModelReasoning>(StringComparer.OrdinalIgnoreCase);
        if (fetched is not null)
            foreach (var (name, profile) in fetched)
                result[name] = profile.Clone();
        if (cached is null) return result;
        foreach (var (name, prior) in cached)
        {
            if (!knownModels.Contains(name)
                || (prior.ObservedEfforts.Count == 0 && prior.RejectedEfforts.Count == 0 && prior.ThinkingSupported is null))
                continue;
            var target = result.GetValueOrDefault(name) ?? new AiModelReasoning();
            foreach (var effort in prior.ObservedEfforts)
                if (!target.ObservedEfforts.Contains(effort, StringComparer.OrdinalIgnoreCase))
                    target.ObservedEfforts.Add(effort);
            foreach (var effort in prior.RejectedEfforts)
                if (!target.RejectedEfforts.Contains(effort, StringComparer.OrdinalIgnoreCase))
                    target.RejectedEfforts.Add(effort);
            // Fresh endpoint declarations win; keep runtime-learned support only when the endpoint stayed silent.
            target.ThinkingSupported ??= prior.ThinkingSupported;
            result[name] = target;
        }
        return result;
    }

    private static Dictionary<string, AiModelReasoning> MergeReasoningModels(
        IReadOnlyDictionary<string, AiModelReasoning>? declared,
        IReadOnlyDictionary<string, AiModelReasoning>? fetched)
    {
        var result = new Dictionary<string, AiModelReasoning>(StringComparer.OrdinalIgnoreCase);
        if (declared is not null)
            foreach (var (name, profile) in declared)
                result[name] = profile.Clone();

        if (fetched is not null)
        {
            foreach (var (name, profile) in fetched)
            {
                result.TryGetValue(name, out var declaredProfile);
                result[name] = new AiModelReasoning
                {
                    Efforts = profile.Efforts.Count > 0
                        ? [.. profile.Efforts]
                        : declaredProfile is null ? [] : [.. declaredProfile.Efforts],
                    DefaultEffort = profile.DefaultEffort ?? declaredProfile?.DefaultEffort,
                    RequestOptions = declaredProfile?.RequestOptions.ToDictionary(
                        pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal) ?? [],
                    ObservedEfforts = [.. profile.ObservedEfforts],
                    RejectedEfforts = [.. profile.RejectedEfforts],
                    ThinkingSupported = profile.ThinkingSupported ?? declaredProfile?.ThinkingSupported,
                };
            }
        }

        return result;
    }

    /// <summary>
    /// Validates a provider's editable fields. Shared by the settings page's draft (live "can I save yet"
    /// feedback, through <see cref = "ValidateDraft"/>) and by
    /// <see cref = "AddProvider"/>/<see cref = "UpdateProvider"/> (the real gate) so the two cannot drift — the UI
    /// must not be the only thing standing between a half-filled provider and a saved file.
    ///
    /// <para>No model check: a provider with no models is a legal state. The models are fetched from the
    /// endpoint itself after it exists, and a gateway that serves nothing it lists is still worth saving.</para>
    /// </summary>
    /// <returns><c>null</c> when valid; otherwise the text key of the problem to show.</returns>
    internal static string? Validate(ModelProvider provider)
    {
        if (provider.Name.Trim().Length == 0) return "ProviderNameRequired";
        if (provider.IsAcp)
            return string.IsNullOrWhiteSpace(provider.EffectiveAcpCommand) ? "ProviderAcpCommandRequired" : null;
        if (!IsHttpUrl(provider.BaseUrl)) return "ProviderBaseUrlInvalid";
        return null;
    }

    /// <summary>
    /// The same rule as <see cref = "Validate"/>, applied to the two fields the draft has collected so far —
    /// before there is a provider object to hand it. What it returns is what greys out 保存 and what the draft
    /// says out loud, so the field at fault is named while the person is still typing it.
    /// </summary>
    internal static string? ValidateDraft(
        string name,
        string baseUrl,
        string? headersJson = null,
        string? protocol = null,
        string? acpCommand = null,
        string? acpEnvJson = null)
    {
        if (string.Equals(protocol, ModelProtocols.Acp, StringComparison.OrdinalIgnoreCase))
        {
            var acpProblem = Validate(new ModelProvider
            {
                Name = name.Trim(),
                Protocol = ModelProtocols.Acp,
                Acp = new AiProviderAcp { Command = (acpCommand ?? "").Trim() },
            });
            if (acpProblem is not null) return acpProblem;
            return AiProviderAcp.TryParseEnv(acpEnvJson, out _) ? null : "ProviderAcpEnvInvalid";
        }

        var problem = Validate(new ModelProvider
        {
            Name = name.Trim(),
            BaseUrl = baseUrl.Trim(),
        });
        if (problem is not null) return problem;
        return TryParseCustomHeaders(headersJson, out _) ? null : "ProviderCustomHeadersInvalid";
    }

    /// <summary>Parses the optional JSON object of string-valued custom request headers.</summary>
    internal static bool TryParseCustomHeaders(string? json, out Dictionary<string, string> headers)
        => AiProviderManifest.TryParseStringMap(json, StringComparer.OrdinalIgnoreCase, rejectBlankKeys: false, out headers);


    /// <summary>
    /// Accepts only an absolute http/https URL. A bare host ("localhost:11434/v1") looks right to a person
    /// but <c>new Uri(...)</c> will not produce a usable endpoint from it, and the failure would only surface
    /// on the first message — so it is rejected here, with the field to fix.
    ///
    /// The rule itself lives on <see cref = "AiProviderEntry.IsUsableBaseUrl"/> so the preset catalog is held to
    /// exactly the same standard as a hand-typed endpoint; this is the name the UI and dialogs already call.
    /// </summary>
    internal static bool IsHttpUrl(string url) => AiProviderEntry.IsUsableBaseUrl(url);
    private sealed class NoSecretStore : ISecretStore
    {
        public string? Read(string providerId) => null;
        public void Write(string providerId, string key) => throw new PlatformNotSupportedException();
        public void Delete(string providerId)
        {
        }
    }

}
