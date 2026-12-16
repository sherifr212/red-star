using System.Globalization;
using System.Text.Json;

namespace RedStar.Agent.Tools;

/// <summary>
/// Typed reads over a model's tool-call arguments. Providers hand values back as <see cref="JsonElement"/>s or
/// as CLR primitives depending on the SDK, and models routinely send numbers as strings -- accept both.
/// </summary>
internal sealed class ToolArguments(IDictionary<string, object?>? arguments)
{
    private readonly IDictionary<string, object?> _arguments = arguments ?? new Dictionary<string, object?>();

    public string RequireString(string name) =>
        GetString(name) is { Length: > 0 } value ? value : throw new ArgumentException($"'{name}' is required.");

    public string? GetString(string name) => Get(name) switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement e => e.GetRawText(),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture),
    };

    public long? GetInt64(string name) => ToInt64(Get(name));

    /// <summary>A boolean, also from "true"/"false" strings (models send both).</summary>
    public bool? GetBool(string name) => Get(name) switch
    {
        null => null,
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } e => bool.TryParse(e.GetString()?.Trim(), out var parsed) ? parsed : null,
        string s => bool.TryParse(s.Trim(), out var parsed) ? parsed : null,
        _ => null,
    };

    public int? GetInt(string name) => GetInt64(name) is { } value ? (int)Math.Clamp(value, int.MinValue, int.MaxValue) : null;

    public IReadOnlyList<string> GetStringList(string name) =>
        [.. Items(Get(name)).Select(item => item switch
        {
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement e => e.GetRawText(),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture),
        }).OfType<string>().Where(s => s.Length > 0)];

    public IReadOnlyList<long> GetInt64List(string name) =>
        [.. Items(Get(name)).Select(ToInt64).OfType<long>()];

    /// <summary>An array of objects (e.g. a batch of tasks), each read with its own <see cref="ToolArguments"/>.</summary>
    public IReadOnlyList<ToolArguments> GetObjectList(string name) =>
        [.. Items(Get(name)).Select(item => item switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } e => new ToolArguments(
                e.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal)),
            JsonElement { ValueKind: JsonValueKind.String } e when e.GetString() is { } s && s.TrimStart().StartsWith('{') =>
                FromJsonObject(s),
            string s when s.TrimStart().StartsWith('{') => FromJsonObject(s),
            IDictionary<string, object?> dictionary => new ToolArguments(dictionary),
            _ => throw new ArgumentException($"'{name}' must be an array of objects."),
        })];

    private static ToolArguments FromJsonObject(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new ToolArguments(
            document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal));
    }

    private object? Get(string name) => _arguments.TryGetValue(name, out var value) ? value : null;

    private static IEnumerable<object?> Items(object? value) => value switch
    {
        null => [],
        JsonElement { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Select(x => (object?)x),
        JsonElement { ValueKind: JsonValueKind.String } e when e.GetString() is { } s && s.TrimStart().StartsWith('[')
            => Items(JsonDocument.Parse(s).RootElement.Clone()),
        JsonElement { ValueKind: JsonValueKind.Null } => [],
        string s when s.TrimStart().StartsWith('[') => Items(JsonDocument.Parse(s).RootElement.Clone()),
        string s => [s],
        System.Collections.IEnumerable list => list.Cast<object?>(),
        var single => [single],
    };

    private static long? ToInt64(object? value) => value switch
    {
        null => null,
        long l => l,
        int i => i,
        double d => (long)d,
        JsonElement { ValueKind: JsonValueKind.Number } e => e.TryGetInt64(out var l) ? l : (long)e.GetDouble(),
        JsonElement { ValueKind: JsonValueKind.String } e => ParseLong(e.GetString()),
        string s => ParseLong(s),
        IConvertible c => c.ToInt64(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static long? ParseLong(string? s) =>
        long.TryParse(s?.Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}