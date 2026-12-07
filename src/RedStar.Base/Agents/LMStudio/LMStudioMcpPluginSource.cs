using System.Text.Json;

namespace RedStar.Base.Agents.LMStudio;

/// <summary>
/// Supplies the LM Studio <c>mcp.json</c> plugin ids (<c>mcp/&lt;server name&gt;</c>) to enable on every
/// native <c>POST /api/v1/chat</c> request. LM Studio exposes no endpoint that lists them (probed
/// <c>/api/v1/plugins</c>, <c>/integrations</c>, <c>/mcp</c>, ... against a live 0.4.x server -- all 404), and
/// omitting <c>integrations</c> enables nothing, so RedStar has to learn the ids from somewhere other than
/// <see cref="RedStarOptions"/> (which deliberately gains no MCP settings).
/// </summary>
public interface ILMStudioMcpPluginSource
{
    /// <summary>Plugin ids in the form <c>mcp/&lt;name&gt;</c>; empty when none are configured/discoverable.</summary>
    IReadOnlyList<string> GetPluginIds();
}

/// <summary>
/// Reads the plugin ids straight from LM Studio's own <c>mcp.json</c> (default
/// <c>~/.lmstudio/mcp.json</c>, the file the app's MCP editor writes), so every server configured there is
/// available to the model without any RedStar-side configuration. Only works when LM Studio runs on the same
/// machine as RedStar (the file isn't reachable over the network); in every other case -- file missing,
/// unreadable, malformed, or no servers -- it returns an empty list and RedStar silently keeps using the
/// plain OpenAI-compatible chat path.
/// </summary>
public sealed class LMStudioMcpJsonPluginSource : ILMStudioMcpPluginSource
{
    public const string PluginIdPrefix = "mcp/";

    private readonly string _path;

    public LMStudioMcpJsonPluginSource(string? path = null)
    {
        _path = path ?? DefaultPath;
    }

    public static string DefaultPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "mcp.json");

    public IReadOnlyList<string> GetPluginIds()
    {
        try
        {
            return File.Exists(_path) ? ParsePluginIds(File.ReadAllText(_path)) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Extracts <c>mcp/&lt;key&gt;</c> for every entry under the top-level <c>mcpServers</c> object. Never
    /// throws on malformed input (returns empty) -- a broken <c>mcp.json</c> must not break chat. Only the
    /// keys are read; <c>env</c>/<c>headers</c> values (which can hold secrets) are never touched.
    /// </summary>
    public static IReadOnlyList<string> ParsePluginIds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("mcpServers", out var servers)
                || servers.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return servers.EnumerateObject()
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => PluginIdPrefix + p.Name)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
