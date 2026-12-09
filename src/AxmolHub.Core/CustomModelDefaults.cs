using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>Default activation for custom provider catalogs. Matches bare IDs; selections keep the wire IDs.</summary>
internal sealed class CustomModelDefaults
{
    internal const string FileName = "custom-model-defaults.json";
    internal const int MaxBytes = 16 * 1024;
    internal static string BundledPath => Path.Combine(AppContext.BaseDirectory, "manifests", FileName);

    private readonly Document _document;
    private readonly Dictionary<string, string> _canonicalIds;

    private CustomModelDefaults(Document document, Dictionary<string, string> canonicalIds)
    {
        _document = document;
        _canonicalIds = canonicalIds;
    }

    internal HashSet<string> SelectNew(IReadOnlyList<string> reported, IEnumerable<string> configured)
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A configured spelling, even a disabled one, must not be bypassed by another alias or prefix.
        foreach (var name in configured)
            if (CanonicalId(name) is { } id)
                claimed.Add(id);

        // If the endpoint lists several spellings, use the first in its catalog order.
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in reported)
            if (CanonicalId(name) is { } id && claimed.Add(id))
                selected.Add(name);
        return selected;
    }

    private string? CanonicalId(string name) => _canonicalIds.GetValueOrDefault(name[(name.LastIndexOf('/') + 1)..]);

    internal static CustomModelDefaults Parse(ReadOnlySpan<byte> json)
    {
        var document = JsonSerializer.Deserialize<Document>(json, StateStore.ReadOptions);
        if (document is not { SchemaVersion: 1, Models.Length: > 0 })
            throw new JsonException("The custom model defaults require schema version 1 and a nonempty model list.");

        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in document.Models)
        {
            if (model is not { Id: { } id } || !IsBareId(id) || !ids.TryAdd(id, id))
                throw new JsonException("Invalid or duplicate custom model ID.");
            foreach (var alias in model.Aliases ?? [])
                if (alias is null || !IsBareId(alias) || !ids.TryAdd(alias, id))
                    throw new JsonException("Invalid or duplicate custom model alias.");
        }
        return new(document, ids);
    }

    internal static CustomModelDefaults? TryRead(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var length = file.Length;
            if (length > MaxBytes) return null;
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            return Parse(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void Save(string path) => StateStore.WriteJson(path, _document);

    private static bool IsBareId(string id)
        => id.Length > 0 && char.IsAsciiLetterOrDigit(id[0])
           && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '@');

    private sealed record Document(int SchemaVersion, Entry[] Models);
    private sealed record Entry(string Id, string[]? Aliases);
}
