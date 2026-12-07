using System.Text.Encodings.Web;
using System.Text.Json;

namespace RedStar.Agent.Tapes;

/// <summary>Shared JSON helpers for tape payloads.</summary>
internal static class TapeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>An empty JSON object, used as the default <c>meta</c>/<c>payload</c>.</summary>
    public static JsonElement EmptyObject { get; } = JsonDocument.Parse("{}").RootElement.Clone();

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static long? GetInt64(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    public static bool GetBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.True;

    /// <summary>Copies <paramref name="meta"/> (an object or undefined) with <paramref name="extra"/> added on top.</summary>
    public static JsonElement WithMeta(JsonElement meta, IReadOnlyDictionary<string, object?> extra)
    {
        var merged = new Dictionary<string, object?>();
        if (meta.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in meta.EnumerateObject())
            {
                merged[property.Name] = property.Value.Clone();
            }
        }

        foreach (var (key, value) in extra)
        {
            merged[key] = value;
        }

        return ToElement(merged);
    }
}