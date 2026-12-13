using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedStar.Forge.Tools;

/// <summary>One parameter of a tool's JSON schema.</summary>
internal sealed record ToolParameter(string Name, string Type, string Description, bool Required = false);

/// <summary>Builds the small JSON schemas the tool declarations use.</summary>
internal static class ToolSchema
{
    public static JsonElement Object(params ToolParameter[] parameters)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var p in parameters)
        {
            properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Required)
            {
                required.Add(p.Name);
            }
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return JsonSerializer.SerializeToElement(schema);
    }
}