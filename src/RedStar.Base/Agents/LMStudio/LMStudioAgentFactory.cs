using System.ClientModel;
using System.ClientModel.Primitives;

using Marten;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

using OpenAI;
using OpenAI.Chat;

using RedStar.Base.ModelListing;
using RedStar.Base.Persistence;
using RedStar.Base.Telemetry;

namespace RedStar.Base.Agents.LMStudio;

public static class LMStudioAgentFactory
{
    /// <summary>
    /// Builds an <see cref="AIAgent"/> backed by an LM Studio local server. <paramref name="httpClient"/> is
    /// the transport used for every request -- callers own its construction/lifetime (typically a named
    /// <see cref="IHttpClientFactory"/> client with a <see cref="ConditionalAuthHandler"/> in its pipeline);
    /// this factory never constructs one itself. <paramref name="instructions"/> becomes the agent's system prompt (merged into
    /// <see cref="ChatOptions.Instructions"/> on every run by <see cref="ChatClientAgent"/>) rather than a
    /// message the caller has to manage. Unlike <c>UnslothAgentFactory.Create</c>, there is no Unsloth-style
    /// <c>enable_tools</c>/<c>enabled_tools</c> request customization -- LM Studio's chat completions endpoint
    /// needs no fields outside the standard OpenAI schema that the OpenAI SDK/<c>Microsoft.Extensions.AI</c>
    /// don't already model directly. See <see cref="CreateChatOptions"/> for the one request field it does add.
    /// </summary>
    public static AIAgent Create(
        HttpClient httpClient, RedStarOptions options, string modelId, string? instructions = null,
        IReadOnlyList<string>? mcpPluginIds = null, IDocumentStore? documentStore = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(modelId);

        RedStarTelemetry.CreateLogger("RedStar.Base.Agents.LMStudio.LMStudioAgentFactory")
            .LogBuildingAgent(modelId);

        var lmStudio = options.Agents.LMStudio;

        if (mcpPluginIds is { Count: > 0 })
        {
            // mcp.json plugins are only usable through the native /api/v1/chat endpoint, and LM Studio
            // rejects them without an API token -- see ResolveMcpPluginIds, which callers use to decide.
            if (string.IsNullOrEmpty(lmStudio.ApiKey))
            {
                throw new InvalidOperationException(
                    "LM Studio mcp.json plugins require an API token (Agents:LMStudio:ApiKey); none is configured.");
            }

            var nativeClient = new LMStudioNativeChatClient(
                httpClient, LMStudioEndpoints.NativeChat(lmStudio.BaseUrl), lmStudio.ApiKey, modelId, mcpPluginIds);
            return nativeClient.AsAIAgent(new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = instructions } }
                .WithInferenceLogging(documentStore));
        }

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(lmStudio.BaseUrl),
            Transport = new HttpClientPipelineTransport(httpClient),
        };

        var credential = new ApiKeyCredential(
            !string.IsNullOrEmpty(lmStudio.ApiKey) ? lmStudio.ApiKey : ConditionalAuthHandler.NoAuthPlaceholder);
        var openAiClient = new OpenAIClient(credential, clientOptions);

        var chatOptions = CreateChatOptions();
        chatOptions.Instructions = instructions;

        return openAiClient.GetChatClient(modelId).AsAIAgent(new ChatClientAgentOptions { ChatOptions = chatOptions }
            .WithInferenceLogging(documentStore));
    }

    /// <summary>
    /// The plugin ids to pass to <see cref="Create"/>: everything <paramref name="source"/> finds, or empty
    /// when no API key is configured (LM Studio refuses plugin use without a token, so there's no point
    /// switching to the native endpoint -- <paramref name="skippedForMissingApiKey"/> reports that case so the
    /// caller can tell the user why MCP isn't active).
    /// </summary>
    public static IReadOnlyList<string> ResolveMcpPluginIds(
        RedStarOptions options, ILMStudioMcpPluginSource source, out bool skippedForMissingApiKey)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(source);

        var ids = source.GetPluginIds();
        skippedForMissingApiKey = ids.Count > 0 && string.IsNullOrEmpty(options.Agents.LMStudio.ApiKey);
        return skippedForMissingApiKey ? [] : ids;
    }

    /// <summary>
    /// Builds the <see cref="ChatOptions"/> to pass alongside each request. Always requests
    /// <c>stream_options.include_usage</c> via <see cref="ChatCompletionOptions.Patch"/> (the OpenAI SDK's
    /// <c>StreamOptions</c> property is internal, not modeled for external callers, same reason Unsloth's
    /// own fields go through <c>Patch</c> in <c>UnslothAgentFactory.CreateChatOptions</c>) so a final
    /// <c>UsageContent</c> update carries the turn's output token count -- see
    /// <see cref="RedStar.Cli.ChatCommandHandler"/>'s per-block token/speed footer.
    /// </summary>
    public static ChatOptions CreateChatOptions()
    {
        var completionOptions = new ChatCompletionOptions();
#pragma warning disable SCME0001 // Patch is an evaluation-only OpenAI SDK API for fields it doesn't model yet.
        completionOptions.Patch.Set("$.stream_options.include_usage"u8, true);
#pragma warning restore SCME0001

        return new ChatOptions { RawRepresentationFactory = _ => completionOptions };
    }
}