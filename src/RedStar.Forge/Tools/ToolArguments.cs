using System.Globalization;
using System.Text.Json;

namespace RedStar.Forge.Tools;

/// <summary>
/// Typed reads over a model's tool-call arguments. Providers hand values back as <see cref="JsonElement"/>s or
/// as CLR primitives depending on the SDK, and models routinely send numbers as strings -- accept both.
/// Duplicated from <c>RedStar.Agent</c> on purpose: hosts never reference each other.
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

    public int? GetInt(string name) => GetInt64(name) is { } value ? (int)Math.Clamp(value, int.MinValue, int.MaxValue) : null;

    public bool GetBool(string name, bool defaultValue = false) => Get(name) switch
    {
        null => defaultValue,
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } e => bool.TryParse(e.GetString(), out var parsed) ? parsed : defaultValue,
        string s => bool.TryParse(s, out var parsed) ? parsed : defaultValue,
        _ => defaultValue,
    };

    public IReadOnlyList<string> GetStringList(string name) =>
        [.. Items(Get(name)).Select(item => item switch
        {
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement e => e.GetRawText(),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture),
        }).OfType<string>().Where(s => s.Length > 0)];

    public IReadOnlyList<long> GetInt64List(string name) =>
        [.. Items(Get(name)).Select(ToInt64).OfType<long>()];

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