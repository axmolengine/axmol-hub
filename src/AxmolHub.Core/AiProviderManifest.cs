using System.Text.Json;
using System.Text.Json.Serialization;

namespace AxmolHub.Core;

/// <summary>
/// The ways a provider can be authenticated. These are the values that appear in a manifest entry's
/// <c>authMethods</c> array, and they are what the picker turns into buttons — so adding a method is a data
/// change on the manifest, not a new branch in the UI.
///
/// <para><b>Why a local endpoint is <see cref="None"/> rather than "no methods declared".</b> Ollama needs no
/// credential at all, and that is a real, intended state — not a missing field. Keeping it explicit means the
/// picker can say "no sign-in needed" deliberately, and an entry that forgot to declare its methods is still
/// distinguishable from one that genuinely needs nothing.</para>
/// </summary>
public static class ProviderAuthMethods
{
    /// <summary>Paste a secret. The universal fallback — every authenticated provider supports it.</summary>
    public const string ApiKey = "apiKey";

    /// <summary>Browser sign-in (OAuth 2.0 + PKCE), yielding a credential without the user copying anything.</summary>
    public const string OAuth = "oauth";

    /// <summary>No credential is required (a local endpoint such as Ollama).</summary>
    public const string None = "none";

    public static bool IsKnown(string method)
        => method is ApiKey or OAuth or None;

    /// <summary>Whether a declared method list says "this endpoint needs no credential". Only an explicit
    /// <see cref="None"/> alongside nothing that obtains a credential counts: an empty or unreadable list is
    /// treated as needing one, because the alternative is a provider that looks local when the manifest merely
    /// failed to say what it is.</summary>
    public static bool IsKeyless(IReadOnlyList<string> methods)
        => methods.Contains(None) && !methods.Any(method => method is ApiKey or OAuth);
}

/// <summary>
/// The browser sign-in shapes a manifest entry can declare, named in <c>oauth.flow</c>.
///
/// Each value names an implemented provider protocol, not a generic grant registry. Browser key flows share
/// their loopback mechanics while keeping discovery and exchange parameters specific to the provider.
/// </summary>
public static class ProviderOAuthFlows
{
    /// <summary>Authorization Code + PKCE: endpoints read from an RFC 8414 discovery document, callback on loopback.</summary>
    public const string Discovery = "discovery";

    /// <summary>OpenRouter PKCE: fixed endpoints, yielding a durable API key.</summary>
    public const string OpenRouter = "openrouterPkce";

    /// <summary>Codex-compatible OpenAI authorization code flow.</summary>
    public const string OpenAi = "openaiPkce";

    /// <summary>Google OAuth 2.0 authorization code + PKCE (with optional DPoP) flow, gated by <see cref="GoogleOAuthFeature"/>.</summary>
    public const string GooglePkce = "googlePkce";

    /// <summary>RFC 8628 device code: the provider issues a short code and the client polls until it is approved.</summary>
    public const string DeviceCode = "deviceCode";
}

/// <summary>
/// The provider families whose per-request header semantics <see cref="AiProviderEntry.RequestSemantics"/> can
/// name. One entry, because one family is implemented; a second arrives with the provider that needs it rather
/// than as a guess at what a generic dialect would look like.
/// </summary>
public static class ProviderRequestSemantics
{
    /// <summary>GitHub Copilot: an initiator header that distinguishes a human prompt from the model's own tool
    /// rounds (it is what the quota is metered against), and a vision marker on requests that carry a picture.</summary>
    public const string Copilot = "copilot";
}

/// <summary>
/// The OAuth configuration for a provider, declared in the manifest next to the endpoint it belongs to.
///
/// <para><b>A discovery flow declares only its discovery URL.</b> OrcaRouter's own documentation is explicit that
/// clients must read the authorization and token endpoints from <c>/.well-known/openid-configuration</c> rather
/// than hard-coding them, because the document is what reflects the correct host for the deployment being talked
/// to (a self-hosted relay would otherwise silently send users to the wrong site). The document is fetched at
/// sign-in time, not at load time, so a manifest entry costs nothing until someone actually signs in.</para>
///
/// <para><b>Fixed-endpoint flows declare their URLs instead.</b> OpenRouter publishes its browser and key
/// exchange URLs; GitHub publishes its device-code and token URLs alongside the public client id.
/// <see cref="Flow"/> selects the protocol, and <see cref="IsUsableFlow"/> keeps a half-declared entry
/// from being offered as a button.</para>
/// </summary>
public sealed class AiProviderOAuth
{
    /// <summary>RFC 8414 discovery document. Read the endpoints from here rather than hard-coding them.</summary>
    public string DiscoveryUrl { get; set; } = "";

    /// <summary>
    /// The scope to request. OrcaRouter grants <c>api</c> (a normal inference key) or <c>connector</c> (a key
    /// restricted to their Connect carrier, which cannot call the inference API and needs a workspace
    /// Admin/Owner to approve). We ask for <c>api</c> and <b>refuse a key whose granted scope is wider</b> —
    /// the docs call for that comparison in as many words. A device-flow entry names its own scope here
    /// (GitHub signs in with <c>read:user</c> and nothing else).
    /// </summary>
    public string Scope { get; set; } = "api";

    /// <summary>OrcaRouter consent name, or OpenRouter's prefilled API key label.</summary>
    public string AppName { get; set; } = "Axmol Hub";

    /// <summary>
    /// Partner identity (an OAuth <c>client_id</c> in effect). Not a secret — it ships in the client binary —
    /// so it is only trusted together with a callback URL registered on the partner profile. When it resolves,
    /// the consent screen shows a Verified badge and the minted key's usage is attributed to the partner,
    /// which is what carries the referral arrangement. Empty when not an approved partner: the flow still
    /// works, it just shows an unverified consent screen.
    /// </summary>
    public string? AppId { get; set; }

    /// <summary>
    /// Referral code sent alongside the authorization request. Distinct from <see cref="AppId"/>: this credits
    /// <b>sign-ups</b> made during the flow, while the app id attributes <b>usage</b> of the minted key.
    /// </summary>
    public string? ReferralCode { get; set; }

    /// <summary>Which sign-in shape this entry describes. See <see cref="ProviderOAuthFlows"/>.</summary>
    public string Flow { get; set; } = ProviderOAuthFlows.Discovery;

    /// <summary>
    /// The client id a <see cref="ProviderOAuthFlows.DeviceCode"/> sign-in asks the provider under.
    ///
    /// <para><b>Not a secret, and deliberately no secret beside it.</b> RFC 8252 §2.1 treats a native client's
    /// id as public — it is a statement about the endpoint, not a credential — and a desktop app that shipped a
    /// client secret would have it pulled out of the binary on demand. So the id belongs in this JSON file next
    /// to the URLs it pairs with, and the secret field is not merely unused but must stay absent: an entry that
    /// grows one has to be read as a mistake rather than a capability.</para>
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>Where to POST to ask for a device code (<c>verification_uri</c> comes back in the answer).</summary>
    public string? DeviceAuthorizationUrl { get; set; }

    /// <summary>Where to open the browser for a fixed-endpoint OpenRouter key sign-in.</summary>
    public string? AuthorizationUrl { get; set; }

    /// <summary>Where to exchange an authorization code for a key, or poll for a device token.</summary>
    public string? TokenUrl { get; set; }

    /// <summary>Whether to bind OAuth refresh tokens with RFC 9449 DPoP proof JWTs (ES256).</summary>
    public bool UseDpop { get; set; }

    /// <summary>
    /// The floor for the polling interval, in seconds. The provider's own <c>interval</c> wins whenever it is
    /// larger — this only stops a manifest (or a mocked response) from asking for a sub-second poll, which is
    /// how a sign-in that should cost a dozen requests starts costing hundreds.
    /// </summary>
    public int MinIntervalSeconds { get; set; } = 5;

    /// <summary>The declared flow, normalized: anything unrecognized is discovery, because that is the flow every
    /// entry written before device sign-in existed is describing.</summary>
    [JsonIgnore]
    public string EffectiveFlow
        => Flow is ProviderOAuthFlows.DeviceCode or ProviderOAuthFlows.OpenAi or ProviderOAuthFlows.OpenRouter or ProviderOAuthFlows.GooglePkce
            ? Flow : ProviderOAuthFlows.Discovery;

    /// <summary>
    /// Whether this entry declares enough to finish a sign-in, rather than declaring an <c>oauth</c> method and
    /// failing halfway through.
    ///
    /// <para>Declared endpoints require an absolute https URL, with loopback excepted: these are the addresses a
    /// credential is handed over at, so a hand-edited manifest that allowed plain http would let whoever owns
    /// the path read back the device code and take the account's token with it. Loopback http stays legal
    /// because that is how a self-hosted relay presents itself, and it is the one case where the user typed the
    /// host themselves.</para>
    /// </summary>
    [JsonIgnore]
    public bool IsUsableFlow => EffectiveFlow switch
    {
        ProviderOAuthFlows.OpenAi => true,
        ProviderOAuthFlows.GooglePkce => GoogleOAuthFeature.IsEnabled
                                         && IsSafeEndpoint(AuthorizationUrl)
                                         && IsSafeEndpoint(TokenUrl),
        ProviderOAuthFlows.OpenRouter => IsSafeEndpoint(AuthorizationUrl) && IsSafeEndpoint(TokenUrl),
        ProviderOAuthFlows.DeviceCode => ClientId is { Length: > 0 }
                                         && IsSafeEndpoint(DeviceAuthorizationUrl)
                                         && IsSafeEndpoint(TokenUrl),
        _ => IsSafeEndpoint(DiscoveryUrl),
    };

    /// <summary>Whether a declared OAuth endpoint is an address it is safe to send a credential to.</summary>
    internal static bool IsSafeEndpoint(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps
               || (uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost" or "127.0.0.1" or "[::1]"));
}

/// <summary>
/// A declared way of asking a provider "is this key any good?" before it is stored.
///
/// <para>Providers can use a bearer-authenticated GET relative to their chat base URL, or Gemini's native
/// model catalog. A provider with no probe simply omits <c>keyValidation</c>.</para>
/// </summary>
public sealed class AiProviderKeyValidation
{
    public const string HttpGetModels = "httpGetModels";
    public const string GeminiModels = "geminiModels";

    /// <summary>Which probe to run. Unknown values are ignored, the same way an unknown auth method is dropped.</summary>
    public string Type { get; set; } = HttpGetModels;

    /// <summary>
    /// For <see cref="HttpGetModels"/>, the path appended to <c>BaseUrl</c>. A relative path starting with <c>/</c>; an absolute
    /// URL is rejected, because a manifest that could point a probe at someone else's host would turn a
    /// validation feature into a request forgery primitive.
    /// </summary>
    public string Path { get; set; } = "/models";

    /// <summary>Whether this declaration describes a probe we actually know how to run.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsKnown => Type == GeminiModels || Type == HttpGetModels
        && Path.StartsWith('/')
        && !Path.StartsWith("//", StringComparison.Ordinal)
        && !Path.Contains("://", StringComparison.Ordinal);
}

/// <summary>
/// A declared way of querying remaining balance or quota for a provider.
///
/// <para>Only implemented provider shapes are accepted; unknown types or unsafe paths are dropped on load so a
/// hand-edited manifest cannot point a bearer credential at another host.</para>
/// </summary>
public sealed class AiProviderBalance
{
    public const string OrcaRouter = "orcarouter";
    public const string DeepSeek = "deepseek";
    public const string OpenRouterKey = "openrouterKey";
    public const string AntigravityCli = "antigravityCli";

    public string Type { get; set; } = "";

    /// <summary>Optional relative path override (must start with <c>/</c>, never <c>//</c> or a scheme).</summary>
    public string? Path { get; set; }

    [JsonIgnore]
    public bool IsHttp => Type is OrcaRouter or DeepSeek or OpenRouterKey;

    [JsonIgnore]
    public bool IsKnown => Type is OrcaRouter or DeepSeek or OpenRouterKey or AntigravityCli
        && (string.IsNullOrEmpty(Path)
            || (Path.StartsWith('/')
                && !Path.StartsWith("//", StringComparison.Ordinal)
                && !Path.Contains("://", StringComparison.Ordinal)));
}

/// <summary>
/// Declarative launch configuration for an external Agent Client Protocol (ACP) CLI subprocess.
/// Carries only the executable name, arguments, and optional setup hints — never any user credentials.
/// </summary>
public sealed class AiProviderAcp
{
    /// <summary>Executable name on PATH or absolute path (for example <c>gemini</c>).</summary>
    public string Command { get; set; } = "";

    /// <summary>Command-line arguments that start the CLI in ACP stdio mode (for example <c>["acp"]</c>).</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Optional CLI arguments that launch interactive browser sign-in when ACP <c>authenticate</c> is unavailable (for example <c>["acp", "--login"]</c>).</summary>
    public List<string> LoginArgs { get; set; } = [];

    /// <summary>Optional ACP <c>authenticate</c> <c>methodId</c> to prefer when the CLI advertises multiple sign-in methods (for example <c>internal</c> vs <c>external</c>).</summary>
    public string? AuthMethodId { get; set; }

    /// <summary>Optional environment variables injected into the ACP CLI child process (for example region selectors).</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>Optional HTTPS documentation/install page shown when the CLI is missing or needs sign-in.</summary>
    public string? SetupUrl { get; set; }

    /// <summary>Optional copyable install command (Linux / cross-platform default).</summary>
    public string? InstallCommand { get; set; }

    /// <summary>Optional macOS-preferred install command (for example Homebrew cask).</summary>
    public string? InstallCommandMac { get; set; }

    /// <summary>Optional Windows-preferred install command (for example PowerShell installer).</summary>
    public string? InstallCommandWin { get; set; }

    /// <summary>Best install command for the current OS, or null if none is declared.</summary>
    [JsonIgnore]
    public string? EffectiveInstallCommand
        => OperatingSystem.IsMacOS() && !string.IsNullOrWhiteSpace(InstallCommandMac)
            ? InstallCommandMac.Trim()
            : OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(InstallCommandWin)
                ? InstallCommandWin.Trim()
                : !string.IsNullOrWhiteSpace(InstallCommand) ? InstallCommand.Trim() : null;

    /// <summary>Whether this declaration names an executable to launch.</summary>
    [JsonIgnore]
    public bool IsUsable => !string.IsNullOrWhiteSpace(Command);

    public AiProviderAcp Clone() => new()
    {
        Command = Command,
        Args = [.. Args],
        LoginArgs = [.. LoginArgs],
        AuthMethodId = AuthMethodId,
        Env = new Dictionary<string, string>(Env, StringComparer.Ordinal),
        SetupUrl = SetupUrl,
        InstallCommand = InstallCommand,
        InstallCommandMac = InstallCommandMac,
        InstallCommandWin = InstallCommandWin,
    };

    /// <summary>Splits a user-entered CLI argument string into tokens, honoring single/double quotes and backslash escapes.</summary>
    public static List<string> ParseArguments(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var current = new System.Text.StringBuilder();
        var inToken = false;
        char quote = '\0';

        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"' && i + 1 < raw.Length && raw[i + 1] is '"' or '\\')
                {
                    current.Append(raw[++i]);
                }
                else if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (inToken) result.Add(current.ToString());
        return result;
    }

    /// <summary>Formats an argument list back into a single editable string, quoting tokens that contain whitespace or quotes.</summary>
    public static string FormatArguments(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return "";
        return string.Join(' ', args.Select(static arg =>
        {
            if (arg.Length == 0) return "\"\"";
            if (!arg.Any(static c => char.IsWhiteSpace(c) || c is '"' or '\'')) return arg;
            return "\"" + arg.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        }));
    }

    /// <summary>Returns a trimmed copy of <paramref name="acp"/> with blank entries removed.</summary>
    public static AiProviderAcp Normalize(AiProviderAcp? acp)
    {
        if (acp is null) return new AiProviderAcp();
        var env = acp.Env
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
            .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value ?? "", StringComparer.Ordinal);
        return new AiProviderAcp
        {
            Command = acp.Command?.Trim() ?? "",
            Args = acp.Args.Where(arg => !string.IsNullOrWhiteSpace(arg)).Select(arg => arg.Trim()).ToList(),
            LoginArgs = acp.LoginArgs.Where(arg => !string.IsNullOrWhiteSpace(arg)).Select(arg => arg.Trim()).ToList(),
            AuthMethodId = string.IsNullOrWhiteSpace(acp.AuthMethodId) ? null : acp.AuthMethodId.Trim(),
            Env = env,
            SetupUrl = string.IsNullOrWhiteSpace(acp.SetupUrl) ? null : acp.SetupUrl.Trim(),
            InstallCommand = string.IsNullOrWhiteSpace(acp.InstallCommand) ? null : acp.InstallCommand.Trim(),
            InstallCommandMac = string.IsNullOrWhiteSpace(acp.InstallCommandMac) ? null : acp.InstallCommandMac.Trim(),
            InstallCommandWin = string.IsNullOrWhiteSpace(acp.InstallCommandWin) ? null : acp.InstallCommandWin.Trim(),
        };
    }

    /// <summary>Compares the launch-affecting fields of two ACP configurations.</summary>
    public static bool ConfigEquals(AiProviderAcp? a, AiProviderAcp? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.Command, b.Command, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.AuthMethodId, b.AuthMethodId, StringComparison.Ordinal)) return false;
        if (!a.Args.SequenceEqual(b.Args, StringComparer.Ordinal)) return false;
        if (!a.LoginArgs.SequenceEqual(b.LoginArgs, StringComparer.Ordinal)) return false;
        if (a.Env.Count != b.Env.Count) return false;
        foreach (var (key, value) in a.Env)
        {
            if (!b.Env.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>Parses an optional JSON object of string-valued environment variables.</summary>
    public static bool TryParseEnv(string? json, out Dictionary<string, string> env)
        => AiProviderManifest.TryParseStringMap(json, StringComparer.Ordinal, rejectBlankKeys: true, out env);
}

/// <summary>Observed runtime probe states for an ACP CLI provider (transient, never persisted).</summary>
public static class AcpProbeStates
{
    public const string Ready = "ready";
    public const string MissingCli = "missingCli";
    public const string AuthRequired = "authRequired";
    public const string Error = "error";
}

/// <summary>Latest observed probe outcome for an ACP CLI provider.</summary>
public sealed record AcpProbeStatus(string State, string? Message = null, bool SupportsLogout = false, bool AuthFailedOnPrompt = false);

/// <summary>Model-specific reasoning metadata and request-body fields declared by a built-in provider manifest.</summary>
public sealed class AiModelReasoning
{
    /// <summary>Effort values accepted by this model and surfaced by the composer.</summary>
    public List<string> Efforts { get; set; } = [];

    /// <summary>The provider's default effort, when its model-list metadata declares one.</summary>
    public string? DefaultEffort { get; set; }

    /// <summary>Provider-specific JSON fields required to enable reasoning for this model.</summary>
    public Dictionary<string, JsonElement> RequestOptions { get; set; } = [];

    /// <summary>
    /// Levels this model was <b>seen</b> answering at: a reply came back with thinking on it while one of these
    /// had been asked for. Observed, so it belongs to the model cache rather than the manifest, and it outranks
    /// every declaration — the model said so with its behaviour, which is stronger than a catalog saying so
    /// with a field.
    /// </summary>
    public List<string> ObservedEfforts { get; set; } = [];

    /// <summary>
    /// Levels this model turned down: its refusal named the reasoning field and that value. Hub stops offering
    /// them, which is what makes the fail-open choice in <see cref="ModelCatalog"/> safe to have made — being
    /// wrong costs one visible error, and then the app knows.
    /// </summary>
    public List<string> RejectedEfforts { get; set; } = [];

    /// <summary>Explicit thinking support: true when confirmed, false when unsupported, null when unknown.</summary>
    public bool? ThinkingSupported { get; set; }

    /// <summary>A copy with its own lists. Every merge and every cache round-trip uses it, because two
    /// <see cref="AiModelReasoning"/> objects sharing one list would let a later observation rewrite an
    /// earlier provider's profile.</summary>
    public AiModelReasoning Clone() => new()
    {
        Efforts = [.. Efforts],
        DefaultEffort = DefaultEffort,
        RequestOptions = RequestOptions.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(),
            StringComparer.Ordinal),
        ObservedEfforts = [.. ObservedEfforts],
        RejectedEfforts = [.. RejectedEfforts],
        ThinkingSupported = ThinkingSupported,
    };
}

/// <summary>One provider entry in the built-in manifest (<c>manifests/ai-providers.json</c>, camelCase keys).</summary>
public sealed class AiProviderEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>
    /// One-line English blurb shown on the preset card in the "add provider" search dialog. It lives in the
    /// manifest rather than in <c>HubTexts</c> on purpose: the presets are data that change without a code
    /// release, and a description belongs next to the endpoint it describes — the same reason the whole entry
    /// is a JSON file. <see cref="DescriptionZh"/> carries the Chinese copy; see <see cref="Describe"/>.
    /// </summary>
    public string Description { get; set; } = "";

    /// <summary>Chinese copy of <see cref="Description"/>. Optional: a missing translation falls back to English.</summary>
    public string? DescriptionZh { get; set; }

    public string BaseUrl { get; set; } = "";

    /// <summary>Whether users can point this preset at another deployment without changing its protocol.</summary>
    public bool AllowBaseUrlOverride { get; set; }

    /// <summary>
    /// Whether this preset is hidden from the "Add provider" preset picker.
    ///
    /// <para>A hidden entry remains resolvable via <see cref="AiProviderManifest.Find"/> and
    /// <see cref="AiProviderManifest.CreateBuiltIn"/> so existing user configurations, shared OAuth metadata
    /// (such as GitHub push sign-in), and compatibility checks continue working without offering the preset for
    /// new adoptions.</para>
    /// </summary>
    public bool Hidden { get; set; }

    public int? MaxContextTokens { get; set; }

    /// <summary>
    /// Which request wire this endpoint answers on — one of <see cref="AxmolHub.Core.ModelProtocols"/>, absent
    /// means "not declared" and therefore chat.
    ///
    /// <para>The field exists because the wire is a property of the <b>endpoint</b> in the ordinary case:
    /// Anthropic's <c>/v1/messages</c> wants a different credential header, a different body shape and a different
    /// event vocabulary for every model behind it, and the domestic gateways that mount it publish no catalog at
    /// all to infer the fact from. An aggregating gateway belongs to the same shape from the other side: it can
    /// route every model its catalog lists to <c>/v1/responses</c> and answer 400 on <c>/v1/chat/completions</c>,
    /// which is AgentRouter. So a person who points Hub at one has to be able to say so, and a preset author has to
    /// be able to ship that saying. The rarer shape — one endpoint, one key, models split across wires — is
    /// <see cref="ModelProtocols"/> below.</para>
    ///
    /// <para>Declared, never guessed from the host name: <c>"anthropic"</c> appearing in a URL is what a Claude
    /// Code user pastes and what a Copilot-compatible relay also serves, and only the first wants the messages
    /// body. A wrong guess here is a request that fails on someone's live endpoint, which is the one outcome this
    /// repository's provider layer has always refused.</para>
    /// </summary>
    public string? Protocol { get; set; }

    /// <summary>
    /// The wire one of this preset's <b>own</b> models answers on, keyed by model id — the escape hatch for a
    /// gateway that serves different models on different wires behind one endpoint and one key, and the one place a
    /// preset author can be more specific than <see cref="Protocol"/> above.
    ///
    /// <para><b>The specific claim, so it is asked first.</b> An endpoint-wide claim is the right default —
    /// a gateway with one routing table has one answer, and naming its models needs a release every time it
    /// renames one — but it is also the shape that goes wrong the day a chat-only model shows up behind a
    /// responses-only endpoint. When that happens, name <i>that</i> model here and leave
    /// <see cref="Protocol"/> for the rest. The order stays owned by <c>ChatClientFactory.ProtocolFor</c>:
    /// this table, then the endpoint, then what the catalog reported, then chat.</para>
    ///
    /// <para><b>No patterns.</b> A glob such as <c>gpt-* → responses</c> was considered and refused: the wire is a
    /// property of the endpoint, not of the model name (api.openai.com answers both wires for the same gpt id), and
    /// <c>gpt-oss</c> is a chat-only model whose name starts with <c>gpt-</c>, so a pattern would silently re-route
    /// models nobody tested. Only exact ids.</para>
    ///
    /// <para>Values go through <c>ModelProtocols.IsKnown</c> for the same reason <see cref="Protocol"/> does: a
    /// family label such as <c>openai</c> is not a wire. An unknown value is dropped rather than raised, because
    /// this file is hand-editable and a typo in it must not be able to stop the app from starting.</para>
    /// </summary>
    public Dictionary<string, string> ModelProtocols { get; set; } = [];

    /// <summary>Which source knows how to read this provider's model catalog
    /// (<see cref="ModelCapabilitySources.All"/>). Absent means the OpenAI-compatible default.</summary>
    public string? CapabilitySource { get; set; }
    /// <summary>
    /// Headers this provider's endpoint needs on every request, beyond the credential itself.
    ///
    /// <para>GitHub Copilot is the reason the field exists: it answers 400 without an initiator header and
    /// refuses the api-version-less shape of the call otherwise, and the OpenAI client has no header bag — its
    /// options carry an endpoint, a credential and policies, nothing else. Declaring them in the manifest rather
    /// than hard-coding them keeps the promise the file exists for: a preset can change what it sends without a
    /// release.</para>
    ///
    /// <para>These are the <b>static</b> ones. Per-request values — whether this call was started by the person
    /// or by the model's own tool loop, whether the body carries a picture — are computed in the pipeline and
    /// must not be parked here. A manifest field that could claim "always user-initiated" would quietly mis-bill
    /// every tool round against the user's quota.</para>
    ///
    /// <para>Three names cannot be set this way — <c>authorization</c>, <c>host</c> and <c>content-length</c> —
    /// because the credential writer, the endpoint writer and the transport own them. The rule and the reason are
    /// in <see cref="ProviderStaticHeaders"/>, which is also what every caller goes through, so a declared entry
    /// that tries is dropped rather than honoured on one path and not another.</para>
    /// </summary>
    public Dictionary<string, string> ExtraHeaders { get; set; } = [];

    /// <summary>
    /// Which provider family's <b>per-request</b> header semantics this endpoint speaks: values that cannot be
    /// declared as constants because they depend on the body about to go out — whether this call was started by
    /// the person or by the model's own tool loop, whether the request carries a picture.
    ///
    /// <para>Separate from <see cref="ExtraHeaders"/> rather than folded into it for the reason stated there: a
    /// manifest value is a claim that is true for every request, and "user-initiated" is not one. Empty means
    /// "no family semantics", which is every provider shipping today except the ones that opt in.</para>
    /// </summary>
    public string? RequestSemantics { get; set; }

    /// <summary>Optional native web tools backend selected by this preset.</summary>
    public string? WebToolsBackend { get; set; }

    /// <summary>
    /// Tools this provider runs <b>inside its own service</b> when the request offers them — today only
    /// <see cref="ProviderServerTools.WebSearch"/>. Not a Hub tool: no body, no sandbox, no approval card, and the
    /// endpoint decides mid-reply when to use it.
    ///
    /// <para><b>Empty everywhere in the shipped manifest, and that is a measured choice rather than an omission.</b>
    /// Both bridges this build uses do carry the declaration (chat writes <c>web_search_options</c>, responses
    /// writes a <c>{"type":"web_search"}</c> tool entry — asserted against the serialized body, not inferred from
    /// a symbol name), so the request shape is safe. What is not known per gateway is whether it <i>acts</i> on
    /// the field, ignores it, or answers 400 to it. Only one real request to the user's own endpoint can tell, so
    /// the declaration is opt-in by data: a preset author can turn it on here, and a user can turn it on for their
    /// own provider in <c>ai/providers.json</c> and try it with <c>--check-websearch</c> without a build.</para>
    /// </summary>
    public List<string> ServerTools { get; set; } = [];
    /// <summary>Model IDs to enable by default only when they are present in the fetched catalog.</summary>
    public List<string> DefaultEnabledModels { get; set; } = [];
    /// <summary>Whether every newly reported model is enabled by default instead of just the listed IDs.</summary>
    public bool EnableAllModelsByDefault { get; set; }
    /// <summary>Explicit capabilities for models whose reasoning support is known.</summary>
    public Dictionary<string, AiModelReasoning> ReasoningModels { get; set; } = [];
    public bool Affiliate { get; set; }
    public string? ReferralUrl { get; set; }
    /// <summary>HTTPS page where users can obtain an API key for this preset.</summary>
    public string? ApiKeyUrl { get; set; }

    /// <summary>
    /// How this provider can be authenticated, in the order the picker should offer them.
    ///
    /// An entry that omits the field falls back to <c>["apiKey"]</c> rather than to nothing: a provider that
    /// ships without the field is far more likely to be a key-based one than a keyless one, and defaulting to
    /// "no methods" would silently render an unusable card. <see cref="ProviderAuthMethods.None"/> must be
    /// written out explicitly.
    /// </summary>
    public List<string> AuthMethods { get; set; } = [];

    /// <summary>Present only for a provider that offers OAuth.</summary>
    public AiProviderOAuth? OAuth { get; set; }

    /// <summary>Present only for an external ACP CLI agent preset.</summary>
    public AiProviderAcp? Acp { get; set; }

    /// <summary>Whether this preset runs as a local ACP CLI subprocess rather than an HTTP API endpoint.</summary>
    [JsonIgnore]
    public bool IsAcp => string.Equals(Protocol, AxmolHub.Core.ModelProtocols.Acp, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How (and whether) a pasted key can be checked before it is stored.
    ///
    /// <para><b>Opt-in, and a missing entry means "do not check".</b> The temptation is to assume every
    /// OpenAI-compatible endpoint answers <c>GET /models</c>, and for the big three that is true — but a
    /// self-hosted relay or a gateway that fronts a narrow route can legitimately close that path, and a
    /// provider whose key is perfectly good would then be reported as invalid. Failing <i>closed</i> on a
    /// missing declaration would make the manifest a gate rather than a catalogue, so the absence of this
    /// field is a deliberate "this endpoint declares no probe": the key is stored as typed.</para>
    ///
    /// <para>Only the shape is declared, never a host: the request goes to the provider's own
    /// <see cref="BaseUrl"/>, so a user pointing a preset at a different deployment probes that deployment
    /// instead of the one the manifest was written against.</para>
    /// </summary>
    public AiProviderKeyValidation? KeyValidation { get; set; }

    /// <summary>Declared balance or quota query strategy; absent means this preset exposes no supported balance check.</summary>
    public AiProviderBalance? Balance { get; set; }

    /// <summary>
    /// The effective auth methods: what the manifest declared, or <c>["apiKey"]</c> when it declared nothing,
    /// with unknown values dropped and duplicates removed.
    ///
    /// The unknown-value filter matters because these strings become buttons: a typo in the manifest would
    /// otherwise produce a button that does nothing, which is a worse failure than dropping it.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> EffectiveAuthMethods
    {
        get
        {
            var declared = AuthMethods.Where(ProviderAuthMethods.IsKnown).Distinct().ToList();
            return declared.Count > 0 ? declared : [ProviderAuthMethods.ApiKey];
        }
    }

    /// <summary>
    /// Whether this provider offers browser sign-in, and whether it carries enough configuration to complete
    /// one. The rule lives on <see cref="AiProviderOAuth.IsUsableFlow"/> rather than here because
    /// <see cref="ModelProvider.SupportsOAuth"/> has to answer the same question from the runtime object: two
    /// predicates that drift are how a picker renders a button that dies halfway through.
    /// </summary>
    [JsonIgnore]
    public bool SupportsOAuth
        => EffectiveAuthMethods.Contains(ProviderAuthMethods.OAuth)
           && OAuth is { IsUsableFlow: true };

    /// <summary>
    /// The blurb for a given UI language. Presets are shipped copy, not user data, so this is the one place in
    /// the provider layer that is genuinely bilingual — and it follows the same rule as <c>HubTexts</c>: the
    /// language is chosen by the *current* UI language, with English as the fallback rather than the default.
    /// </summary>
    public string Describe(string language)
        => language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) && DescriptionZh is { Length: > 0 } zh
            ? zh
            : Description;

    /// <summary>
    /// Whether <paramref name="url"/> is a base URL a client can actually be pointed at.
    ///
    /// Lives on the entry rather than only in the dialog because it is a property of the *data*: the manifest and
    /// the user's own custom endpoints must pass the same test, and a preset that fails it should never ship. An
    /// absolute http/https check is the whole rule — a bare host ("localhost:11434/v1") reads as fine to a person
    /// but <c>new Uri(...)</c> refuses it, and the failure would only surface on the first message.
    /// </summary>
    public static bool IsUsableBaseUrl(string url)
        => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}


public sealed class AiProviderManifestDocument
{
    public List<AiProviderEntry> Providers { get; set; } = [];

    /// <summary>
    /// The id of the single preset a fresh install starts with. Exactly one provider is seeded (Copilot seeds
    /// one too): seeding the whole catalog would hand the user four half-configured endpoints they never
    /// asked for, and the settings page would have to explain why DeepSeek is broken on day one.
    /// </summary>
    public string? DefaultProvider { get; set; }
}

/// <summary>
/// The built-in AI provider list, shipped as <c>manifests/ai-providers.json</c>.
///
/// This is deliberately a **data file, not a C# constant table**, for three reasons that only make sense
/// together:
/// <list type="number">
/// <item>OrcaRouter's OSS partner review scans the public repository for <c>orcarouter</c> inside
/// configuration files (<c>.toml/.json/.yaml/…</c>) — a README or a C# source file does not count, so the
/// provider declaration must live in a real JSON file in the repo.</item>
/// <item>The repo already ships catalog data under <c>manifests/</c> as JSON, including the engine manifest.</item>
/// <item>Adding OpenAI / DeepSeek / Ollama later is then one more JSON entry — no enum, no factory change,
/// no new Hub release.</item>
/// </list>
///
/// Executable projects copy <c>manifests/*.json</c> into their output directory, where this class resolves the manifest.
/// </summary>
public static class AiProviderManifest
{
    private static readonly JsonSerializerOptions Json = StateStore.ReadOptions;

    public static string ManifestPath => Path.Combine(AppContext.BaseDirectory, "manifests/ai-providers.json");

    private static AiProviderManifestDocument? LoadDocument()
        => File.Exists(ManifestPath)
            ? JsonSerializer.Deserialize<AiProviderManifestDocument>(File.ReadAllText(ManifestPath), Json)
            : null;

    /// <summary>All built-in provider entries. Missing manifest is an empty list, not an error — no provider is required to exist.</summary>
    public static IReadOnlyList<AiProviderEntry> Load() => LoadDocument()?.Providers ?? [];

    /// <summary>
    /// The id of the preset a fresh install seeds. This is what makes the catalog a catalog: a saved
    /// <c>providers.json</c> is authoritative, and a missing one is filled with exactly this entry.
    ///
    /// A missing or unrecognised <c>defaultProvider</c> falls back to the first declared entry rather than
    /// <c>null</c> — "no provider at all" would leave a fresh install with nothing to talk to and no card to
    /// click, which is a worse failure than seeding a different one than intended.
    /// </summary>
    public static string? DefaultProviderId()
    {
        var document = LoadDocument();
        var entries = document?.Providers;
        if (entries is null || entries.Count == 0) return null;

        var declared = document!.DefaultProvider;
        return entries.Any(entry => entry.Id == declared)
            ? declared
            : entries.FirstOrDefault(entry => !entry.Hidden)?.Id ?? entries[0].Id;
    }

    /// <summary>Finds a built-in provider by id; <c>null</c> when it is not declared.</summary>
    public static AiProviderEntry? Find(string id) => Load().FirstOrDefault(provider => provider.Id == id);

    /// <summary>Builds a runtime <see cref="ModelProvider"/> from a built-in manifest entry; <c>null</c> when the id is not declared.</summary>
    public static ModelProvider? CreateBuiltIn(string id)
    {
        var entry = Find(id);
        return entry is null
            ? null
            : new ModelProvider
            {
                Id = entry.Id,
                Name = entry.Name,
                Description = entry.Description,
                DescriptionZh = entry.DescriptionZh,
                BaseUrl = entry.BaseUrl,
                EditablePresetBaseUrl = entry.AllowBaseUrlOverride ? entry.BaseUrl : null,
                DefaultEnabledModels = [.. entry.DefaultEnabledModels],
                EnableAllModelsByDefault = entry.EnableAllModelsByDefault,
                ReasoningModels = entry.ReasoningModels.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.Clone(),
                    StringComparer.OrdinalIgnoreCase),
                // The manifest only recommends defaults. Create no model rows until the provider's own
                // catalog confirms those IDs, so a stale recommendation cannot offer an uncallable model.
                MaxContextTokens = entry.MaxContextTokens,
                CapabilitySource = entry.CapabilitySource,
                WebToolsBackend = entry.WebToolsBackend is WebToolBackends.DeepSeekApi
                    ? WebToolBackends.DeepSeekApi : WebToolBackends.Default,
                // Through IsKnown, not pasted through: the manifest is hand-edited and a family label such as
                // "anthropic" (which is what real catalogs call it, not a wire name) would otherwise arrive as a
                // protocol nothing builds a body for. Unknown is "nothing declared", which is chat — the same
                // answer a manifest written before this field existed gets.
                Protocol = ModelProtocols.IsKnown(entry.Protocol) ? entry.Protocol : null,
                // Its own field rather than a corner of ModelCapabilities: a per-model claim is what the preset
                // says, and the capabilities record holds what the endpoint reported. Sharing one field made a
                // catalog that publishes supported_endpoint_types: ["openai"] overwrite the promise with a family
                // label — that is the bug this split fixes. See ModelProvider.DeclaredProtocols.
                DeclaredProtocols = DeclaredWires(entry.ModelProtocols),
                // Copied into its own dictionary for the same reason as OAuth below: a provider that outlives this
                // call must not hold a reference into a document that gets re-read.
                ExtraHeaders = new Dictionary<string, string>(entry.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
                RequestSemantics = entry.RequestSemantics,
                ServerTools = [.. entry.ServerTools],
                Affiliate = entry.Affiliate,
                ReferralUrl = entry.ReferralUrl,
                ApiKeyUrl = Uri.TryCreate(entry.ApiKeyUrl, UriKind.Absolute, out var keyUri)
                    && keyUri.Scheme == Uri.UriSchemeHttps ? keyUri.AbsoluteUri : null,
                AuthMethods = [.. entry.EffectiveAuthMethods],
                // Copied field by field rather than by reference: the manifest document is re-read on every
                // call, but a provider that outlives the call must not hold a reference into it.
                OAuth = entry.OAuth is { } oauth
                    ? new AiProviderOAuth
                    {
                        DiscoveryUrl = oauth.DiscoveryUrl,
                        Scope = oauth.Scope,
                        AppName = oauth.AppName,
                        AppId = oauth.AppId,
                        ReferralCode = oauth.ReferralCode,
                        Flow = oauth.Flow,
                        ClientId = oauth.ClientId,
                        DeviceAuthorizationUrl = oauth.DeviceAuthorizationUrl,
                        AuthorizationUrl = oauth.AuthorizationUrl,
                        TokenUrl = oauth.TokenUrl,
                        UseDpop = oauth.UseDpop,
                        MinIntervalSeconds = oauth.MinIntervalSeconds,
                    }
                    : null,
                // Copied for the same reason as OAuth above, and filtered through IsKnown so a hand-edited
                // manifest cannot smuggle in an absolute URL and turn the probe into a request to another host.
                KeyValidation = entry.KeyValidation is { IsKnown: true } validation
                    ? new AiProviderKeyValidation { Type = validation.Type, Path = validation.Path }
                    : null,
                Balance = entry.Balance is { IsKnown: true } balance
                    ? new AiProviderBalance { Type = balance.Type, Path = balance.Path }
                    : null,
                Acp = entry.Acp is { IsUsable: true } acp ? acp.Clone() : null,
            };
    }

    /// <summary>Parses an optional JSON object whose values are all strings into a dictionary.</summary>
    public static bool TryParseStringMap(
        string? json,
        StringComparer comparer,
        bool rejectBlankKeys,
        out Dictionary<string, string> result)
    {
        result = new Dictionary<string, string>(comparer);
        if (string.IsNullOrWhiteSpace(json)) return true;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var key = rejectBlankKeys ? property.Name.Trim() : property.Name;
                if ((rejectBlankKeys && key.Length == 0) || property.Value.ValueKind != JsonValueKind.String)
                    return false;
                result[key] = property.Value.GetString() ?? "";
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Translates <see cref="AiProviderEntry.ModelProtocols"/> into the per-model claim the resolution chain reads.
    /// Model id in, wire out — and the two ways a hand-written line can be wrong (an unknown wire name, an empty
    /// id) are both "skip this line" rather than a throw, for the same reason the field is filtered at all: a typo
    /// in a JSON file must not stop the app from starting.
    /// </summary>
    private static Dictionary<string, string> DeclaredWires(IReadOnlyDictionary<string, string> declared)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (model, wire) in declared)
        {
            if (model.Trim().Length == 0 || !ModelProtocols.IsKnown(wire)) continue;
            result[model.Trim()] = wire;
        }

        return result;
    }
}
