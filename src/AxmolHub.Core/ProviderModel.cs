using System.Text.Json.Serialization;

namespace AxmolHub.Core;

/// <summary>
/// One configured model name a provider can call, plus whether it is the provider's default model.
///
/// <para><b>Why a list rather than a single field.</b> One credential commonly reaches several models: the same
/// DeepSeek key serves <c>deepseek-chat</c> and <c>deepseek-reasoner</c>, and the same OrcaRouter key serves
/// every route behind it. The provider keeps a default choice, while each chat conversation can select another
/// model from the configured set.</para>
///
/// <para>The name is stored as typed rather than validated against a catalog: model identifiers change faster
/// than any app release (a provider ships a new one and it must work that day), and a wrong name fails loudly on
/// the first request rather than silently answering with something else.</para>
/// </summary>
public sealed class ProviderModel
{
    private string _name = "";
    private string? _formattedName;

    /// <summary>The model identifier as the endpoint expects it (e.g. <c>gpt-4o-mini</c>, <c>deepseek-chat</c>).</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            _formattedName = null;
        }
    }

    private string? _displayName;

    /// <summary>Optional label for this provider only. Requests and sessions always use Name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName
    {
        get => _displayName;
        set => _displayName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// Whether this is the provider's default model. One enabled entry is marked when any model is enabled;
    /// none is marked when all configured models are disabled. The invariant is enforced by
    /// <see cref="ModelProvider.Normalize"/> rather than by the serializer.
    /// </summary>
    public bool InUse { get; set; }

    /// <summary>Whether this model is offered in chat's model picker.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// A person's own number for this model's context window, outranking anything the endpoint reported. It
    /// exists for the case every gateway creates: a model id the catalog does not describe, or describes it
    /// wrongly, on a deployment nobody can ask. On the <b>model</b> rather than the provider, because the
    /// window is a property of the model — a gateway fronting two hundred of them cannot answer for all of
    /// them with one number, which is the limitation the provider-level field still falls back on.
    /// </summary>
    public int? MaxContextTokens { get; set; }

    private List<string>? _reasoningEfforts;

    /// <summary>User-selected wire values, in slider order. Null follows detection. An empty or invalid
    /// list also follows detection; disabling reasoning is not a tier configuration.</summary>
    public List<string>? ReasoningEfforts
    {
        get => _reasoningEfforts;
        set
        {
            var levels = value?.Select(level => level?.Trim().ToLowerInvariant())
                .Where(ChatReasoningEfforts.IsTier).Select(level => level!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _reasoningEfforts = levels is { Count: > 0 } ? levels : null;
        }
    }

    public override string ToString() => DisplayName ?? (_formattedName ??= FormatName(Name));

    public static string FormatName(string id)
    {
        // Keep qualified routes, deployment tags and other opaque identifiers intact.
        if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))) return id;
        var words = id.Split('-');
        if (words.Any(word => word.Length == 0 || word[0] == '.' || word[^1] == '.')) return id;
        static bool IsDigit(string word) => word.Length == 1 && char.IsAsciiDigit(word[0]);
        var label = new System.Text.StringBuilder(id.Length);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (i == 1 && words[0].Equals("gpt", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(word[0]))
                label.Append('-');
            else if (i is 2 or 3 && words[0].Equals("claude", StringComparison.OrdinalIgnoreCase)
                     && IsDigit(words[i - 1]) && IsDigit(word))
                label.Append('.');
            else if (i > 0) label.Append(' ');
            label.Append(word.ToLowerInvariant() switch
            {
                "gpt" => "GPT",
                "deepseek" => "DeepSeek",
                _ when char.IsAsciiLetterLower(word[0]) => char.ToUpperInvariant(word[0]) + word[1..],
                _ => word,
            });
        }
        return label.ToString();
    }
}
