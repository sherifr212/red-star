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

namespace RedStar.Base.Agents.Kilo;

/// <summary>
/// Builds an <see cref="AIAgent"/> backed by Kilo Gateway (https://kilo.ai/docs/gateway), a hosted
/// OpenAI-compatible gateway in front of hundreds of models, addressed as <c>vendor/model</c> slugs
/// (e.g. <c>anthropic/claude-sonnet-4.5</c>) or Kilo's routing ids (<c>kilo-auto/frontier</c>,
/// <c>kilo-auto/balanced</c>, <c>kilo-auto/efficient</c>, <c>kilo-auto/free</c>, ...).
/// </summary>
public static class KiloAgentFactory
{
    /// <summary>
    /// Builds the agent. <paramref name="httpClient"/> is the transport -- callers own it (typically
    /// <see cref="KiloHttpClient"/>, whose registration carries a <see cref="ConditionalAuthHandler"/>).
    /// Unlike OpenRouter, an empty <see cref="KiloAgentOptions.ApiKey"/> is allowed: Kilo serves its free models
    /// anonymously, so the placeholder credential is sent and stripped by that handler; a paid model then fails
    /// with Kilo's own 401. The key may also come from <see cref="KiloAgentOptions.ApiKeyEnvironmentVariable"/>
    /// (see <see cref="KiloHeaders.ResolveApiKey"/>). <paramref name="instructions"/> becomes the agent's system prompt.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public static AIAgent Create(HttpClient httpClient, RedStarOptions options, string modelId, string? instructions = null,
        IDocumentStore? documentStore = null, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(modelId);

        RedStarTelemetry.CreateLogger("RedStar.Base.Agents.Kilo.KiloAgentFactory")
            .LogBuildingAgent(modelId);

        var kilo = options.Agents.Kilo;
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(kilo.BaseUrl),
            Transport = new HttpClientPipelineTransport(httpClient),
        };
        var headers = KiloHeaders.GetHeaders(kilo);
        if (headers.Count > 0)
        {
            clientOptions.AddPolicy(new KiloHeaders.HeaderPolicy(headers), PipelinePosition.PerCall);
        }

        var credential = new ApiKeyCredential(
            KiloHeaders.ResolveApiKey(kilo, getEnvironmentVariable) ?? ConditionalAuthHandler.NoAuthPlaceholder);
        var openAiClient = new OpenAIClient(credential, clientOptions);

        var chatOptions = CreateChatOptions();
        chatOptions.Instructions = instructions;

        return openAiClient.GetChatClient(modelId).AsAIAgent(new ChatClientAgentOptions { ChatOptions = chatOptions }
            .WithInferenceLogging(documentStore));
    }

    /// <summary>
    /// Requests <c>stream_options.include_usage</c> via <see cref="ChatCompletionOptions.Patch"/>, same as the
    /// LM Studio/OpenRouter factories. Kilo documents injecting it on every streaming request anyway; sending it
    /// explicitly keeps the usage footer working even if that server-side default ever changes.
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
