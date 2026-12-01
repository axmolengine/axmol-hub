using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>One UI language entry declared in <c>Localization/languages.json</c>.</summary>
/// <param name="Code">BCP 47 language code matching <c>Localization/{Code}.json</c> (e.g. <c>en-US</c>, <c>zh-CN</c>).</param>
/// <param name="NativeName">Self-name written in the language's own script, never translated (so users who cannot read the current UI can still switch back).</param>
public sealed record HubLanguage(string Code, string NativeName);

/// <summary>
/// The **single definition** of Hub's UI copy, backed by embedded UTF-8 JSON tables under
/// <c>Localization/</c> (<c>languages.json</c> + one <c>{code}.json</c> file per language).
///
/// Adding a new language requires only adding <c>Localization/{code}.json</c> and registering it in
/// <c>Localization/languages.json</c> — no C# or XAML changes. Missing keys in any locale fall back
/// automatically to <see cref="DefaultLanguage"/> (<c>en-US</c>).
///
/// Locale tables are loaded lazily on first use with <see cref="Utf8JsonReader"/> (zero external
/// dependencies, trim-safe) and cached as immutable <see cref="FrozenDictionary{TKey,TValue}"/> instances.
/// </summary>
public static class HubTexts
{
    public const string ChineseLanguage = "zh-CN";
    public const string EnglishLanguage = "en-US";

    /// <summary>
    /// The language used when nothing is set, or the settings hold an unrecognised value.
    ///
    /// **Changed from <c>zh-CN</c> to <c>en-US</c> on 2026-10-03**: when the starting language is Chinese,
    /// a Linux without CJK fonts (the default on a minimal Ubuntu install) renders the whole interface as
    /// blanks/boxes, and the user cannot even "switch to English in Settings" — the entry in the language
    /// dropdown on the Settings page is itself written in Chinese.
    /// English displays on every system, so it is the cold-start fallback.
    ///
    /// Note that it is **not the same as "Chinese"**. To test "is the current language Chinese" use
    /// <see cref="ChineseLanguage"/>.
    /// </summary>
    public const string DefaultLanguage = EnglishLanguage;

    private static readonly Assembly ResourceAssembly = typeof(HubTexts).Assembly;
    private static readonly JsonReaderOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly HubLanguage[] Languages = LoadLanguages();
    private static readonly FrozenSet<string> SupportedCodes =
        Languages.Select(language => language.Code).ToFrozenSet(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, FrozenDictionary<string, string>> Tables =
        new(StringComparer.Ordinal);

    /// <summary>All supported UI languages in display order, loaded from <c>Localization/languages.json</c>.</summary>
    public static IReadOnlyList<HubLanguage> SupportedLanguages => Languages;

    /// <summary>Unknown languages fall back to <see cref="DefaultLanguage"/> rather than throwing: the language comes from the settings file, i.e. user data.</summary>
    public static string Normalize(string? language)
        => language is not null && SupportedCodes.Contains(language) ? language : DefaultLanguage;

    public static bool IsSupported(string? language)
        => language is not null && SupportedCodes.Contains(language);

    /// <summary>Returns the key itself when the key is missing (absent copy is surfaced explicitly instead of rendering blank).</summary>
    public static string Get(string key, string? language)
        => GetTable(language).TryGetValue(key, out var value) ? value : key;

    /// <summary>All canonical keys (from <see cref="DefaultLanguage"/>).</summary>
    public static IReadOnlyCollection<string> Keys => GetFrozenTable(DefaultLanguage).Keys;

    /// <summary>
    /// Returns the complete resolved key-value table for <paramref name="language"/>, with any missing
    /// entries already filled from <see cref="DefaultLanguage"/> so callers get single-lookup resolution
    /// and partial community translations never leave blank controls.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetTable(string? language)
        => GetFrozenTable(Normalize(language));

    private static FrozenDictionary<string, string> GetFrozenTable(string normalizedCode)
        => Tables.GetOrAdd(normalizedCode, LoadMergedTable);

    private static FrozenDictionary<string, string> LoadMergedTable(string code)
    {
        if (code == DefaultLanguage)
        {
            return ReadStringMap($"Localization/{DefaultLanguage}.json").ToFrozenDictionary(StringComparer.Ordinal);
        }

        // Start from the canonical English table so any untranslated key in a locale falls back cleanly.
        var fallback = GetTable(DefaultLanguage);
        var merged = new Dictionary<string, string>(fallback.Count, StringComparer.Ordinal);
        foreach (var (key, value) in fallback)
        {
            merged[key] = value;
        }

        foreach (var (key, value) in ReadStringMap($"Localization/{code}.json"))
        {
            merged[key] = value;
        }

        return merged.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static HubLanguage[] LoadLanguages()
    {
        var bytes = ReadResourceBytes("Localization/languages.json");
        var reader = new Utf8JsonReader(bytes, JsonOptions);
        var list = new List<HubLanguage>();

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw new InvalidDataException("Localization/languages.json must be a JSON array.");
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new InvalidDataException("Each entry in Localization/languages.json must be a JSON object.");
            }

            string? code = null;
            string? name = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var prop = reader.GetString();
                if (!reader.Read()) break;
                if (reader.TokenType == JsonTokenType.String)
                {
                    if (string.Equals(prop, "code", StringComparison.OrdinalIgnoreCase)) code = reader.GetString();
                    else if (string.Equals(prop, "name", StringComparison.OrdinalIgnoreCase)) name = reader.GetString();
                }
                else
                {
                    reader.Skip();
                }
            }

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidDataException("Each language entry in Localization/languages.json requires non-empty 'code' and 'name'.");
            }

            list.Add(new HubLanguage(code, name));
        }

        if (list.Count == 0 || list.All(l => l.Code != DefaultLanguage))
        {
            throw new InvalidDataException($"Localization/languages.json must include the default language '{DefaultLanguage}'.");
        }

        return list.ToArray();
    }

    private static Dictionary<string, string> ReadStringMap(string resourceName)
    {
        var bytes = ReadResourceBytes(resourceName);
        var reader = new Utf8JsonReader(bytes, JsonOptions);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidDataException($"{resourceName} must be a JSON object.");
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new InvalidDataException($"Expected property name in {resourceName}.");
            }

            var key = reader.GetString()!;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String)
            {
                throw new InvalidDataException($"Expected string value for key '{key}' in {resourceName}.");
            }

            map[key] = reader.GetString()!;
        }

        return map;
    }

    private static byte[] ReadResourceBytes(string resourceName)
    {
        using var stream = ResourceAssembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded localization resource '{resourceName}'.");

        if (stream.CanSeek)
        {
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
