using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace RedStar.Base.Agents.LMStudio;

/// <summary>
/// <see cref="IAgentResponseExtractor"/> implementation for LM Studio-backed agents (see
/// <see cref="LMStudioAgentFactory.Create"/>). On the OpenAI-compatible path LM Studio's streaming responses
/// carry no custom side-channel events, so both methods return null there. On the MCP path
/// (<see cref="LMStudioNativeChatClient"/>) the server streams <c>tool_call.*</c> events; the client keeps
/// each one's original JSON as <see cref="ChatResponseUpdate.RawRepresentation"/> (a string), which
/// <see cref="TryGetToolStatus"/> turns into a human-readable label. Anything else -- including every update
/// from the OpenAI-compatible path, whose raw representation is an SDK object -- yields null.
///
/// Kept as a LM Studio-specific implementation (rather than reusing
/// <see cref="RedStar.Base.Agents.Unsloth.UnslothAgentResponseExtractor"/>) so selecting an extractor per
/// agent in <c>RedStar.Cli.ChatCommandHandler.RunAsync</c> stays correct on purpose, not by accident.
/// </summary>
public sealed class LMStudioAgentResponseExtractor : IAgentResponseExtractor
{
    /// <summary>
    /// "Running: tool (server)" on <c>tool_call.start</c>, "Done: tool" on <c>tool_call.success</c>, and
    /// "Failed: reason" on <c>tool_call.failure</c>; null for everything else (including
    /// <c>tool_call.arguments</c>, which would only repeat the start label).
    /// </summary>
    public string? TryGetToolStatus(AgentResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (update.RawRepresentation is not ChatResponseUpdate { RawRepresentation: string json }
            || LMStudioStreamEvent.TryParse(json) is not { } evt)
        {
            return null;
        }

        return evt.Type switch
        {
            LMStudioStreamEvent.ToolCallStart when !string.IsNullOrEmpty(evt.Tool) =>
                evt.Provider is { Length: > 0 } ? $"Running: {evt.Tool} ({evt.Provider})" : $"Running: {evt.Tool}",
            LMStudioStreamEvent.ToolCallSuccess when !string.IsNullOrEmpty(evt.Tool) => $"Done: {evt.Tool}",
            LMStudioStreamEvent.ToolCallFailure => $"Failed: {(string.IsNullOrEmpty(evt.Tool) ? "" : evt.Tool + " - ")}{evt.Reason ?? "tool call failed"}",
            _ => null,
        };
    }

    /// <summary>Always null -- MCP tool output is free-form text from an arbitrary server, not a structured hit list.</summary>
    public IReadOnlyList<WebSearchResult>? TryGetWebSearchResults(AgentResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return null;
    }
}
