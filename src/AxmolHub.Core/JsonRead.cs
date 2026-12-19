using System.Text.Json;

namespace AxmolHub.Core;

/// <summary>Safe property accessors over <see cref="JsonElement"/> that return empty/default values when a
/// parent is not an object or a property has an unexpected JSON kind.</summary>
internal static class JsonRead
{
    public static JsonElement Property(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    public static JsonElement Object(JsonElement parent, string name)
        => Property(parent, name) is { ValueKind: JsonValueKind.Object } child ? child : default;

    public static string? String(JsonElement parent, string name)
        => Property(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static string StringOrEmpty(JsonElement parent, string name)
        => String(parent, name) ?? "";

    public static string? TrimmedString(JsonElement parent, string name)
        => String(parent, name)?.Trim();

    public static bool IsTrue(JsonElement parent, string name)
        => Property(parent, name).ValueKind == JsonValueKind.True;
}
