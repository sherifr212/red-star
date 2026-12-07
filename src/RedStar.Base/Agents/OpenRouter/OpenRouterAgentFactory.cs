using System.ClientModel;
using System.ClientModel.Primitives;

using Marten;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

using OpenAI;
using OpenAI.Chat;

using RedStar.Base.Persistence;
using RedStar.Base.Telemetry;

namespace RedStar.Base.Agents.OpenRouter;

public static class OpenRouterAgentFactory
{
    /// <summary>
    /// Builds an <see cref="AIAgent"/> backed by OpenRouter's OpenAI-compatible API. <paramref name="httpClient"/>
    /// is the transport used for every request -- callers own its construction/lifetime. Unlike the
    /// Unsloth/LM Studio factories there is no no-auth mode: OpenRouter always requires a bearer key, so this
    /// throws <see cref="InvalidOperationException"/> up front when
    /// <see cref="OpenRouterAgentOptions.ApiKey"/> is empty rather than sending an unauthenticated request.
    /// <paramref name="modelId"/> is OpenRouter's <c>vendor/model</c> slug (e.g. <c>openai/gpt-4o-mini</c>).
    /// <paramref name="instructions"/> becomes the agent's system prompt.
    /// </summary>
    public static AIAgent Create(HttpClient httpClient, RedStarOptions options, string modelId, string? instructions = null,
        IDocumentStore? documentStore = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(modelId);

        var openRouter = options.Agents.OpenRouter;
        if (string.IsNullOrEmpty(openRouter.ApiKey))
        {
            throw new InvalidOperationException(
                "OpenRouter API key is required. Set it via --api-key, the RedStar__Agents__OpenRouter__ApiKey " +
                "environment variable, or appsettings.local.json.");
        }

        RedStarTelemetry.CreateLogger("RedStar.Base.Agents.OpenRouter.OpenRouterAgentFactory")
            .LogBuildingAgent(modelId);

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(openRouter.BaseUrl),
            Transport = new HttpClientPipelineTransport(httpClient),
        };
        var attributionHeaders = OpenRouterAttribution.GetHeaders(openRouter);
        if (attributionHeaders.Count > 0)
        {
            clientOptions.AddPolicy(new OpenRouterAttribution.HeaderPolicy(attributionHeaders), PipelinePosition.PerCall);
        }

        var openAiClient = new OpenAIClient(new ApiKeyCredential(openRouter.ApiKey), clientOptions);

        var chatOptions = CreateChatOptions();
        chatOptions.Instructions = instructions;

        return openAiClient.GetChatClient(modelId).AsAIAgent(new ChatClientAgentOptions { ChatOptions = chatOptions }
            .WithInferenceLogging(documentStore));
    }

    /// <summary>
    /// Always requests <c>stream_options.include_usage</c> via <see cref="ChatCompletionOptions.Patch"/> (same
    /// reason as <c>LMStudioAgentFactory.CreateChatOptions</c>) so a final <c>UsageContent</c> update carries
    /// the turn's token counts for the per-block footer.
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