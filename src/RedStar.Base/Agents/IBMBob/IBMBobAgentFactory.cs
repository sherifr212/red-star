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

namespace RedStar.Base.Agents.IBMBob;

/// <summary>
/// Builds an <see cref="AIAgent"/> backed by IBM Bob's inference API (https://bob.ibm.com), an OpenAI-compatible
/// chat-completions endpoint at <c>https://api.us-east.bob.ibm.com/inference/v1</c> that routes to Bob's model
/// aliases. Auth is Bob's own <c>Apikey</c> scheme, applied by <see cref="IBMBobHeaders.AuthPolicy"/>.
/// </summary>
public static class IBMBobAgentFactory
{
    /// <summary>
    /// Builds the agent. <paramref name="httpClient"/> is the transport (typically <see cref="IBMBobHttpClient"/>);
    /// callers own it. Throws <see cref="InvalidOperationException"/> up front when no key is configured (see
    /// <see cref="IBMBobHeaders.ResolveApiKey"/>), rather than sending an unauthenticated request.
    /// <paramref name="modelId"/> is a Bob model alias from <see cref="IBMBobModelsClient"/>.
    /// <paramref name="instructions"/> becomes the agent's system prompt.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public static AIAgent Create(HttpClient httpClient, RedStarOptions options, string modelId, string? instructions = null,
        IDocumentStore? documentStore = null, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(modelId);

        var bob = options.Agents.IBMBob;
        var apiKey = IBMBobHeaders.RequireApiKey(bob, getEnvironmentVariable);

        RedStarTelemetry.CreateLogger("RedStar.Base.Agents.IBMBob.IBMBobAgentFactory")
            .LogBuildingAgent(modelId);

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(bob.BaseUrl),
            Transport = new HttpClientPipelineTransport(httpClient),
        };
        clientOptions.AddPolicy(new IBMBobHeaders.AuthPolicy(apiKey, IBMBobHeaders.GetRoutingHeaders(bob)), PipelinePosition.BeforeTransport);

        // The SDK insists on a credential and sends it as Bearer; AuthPolicy replaces that header before it leaves.
        var openAiClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);

        var chatOptions = CreateChatOptions();
        chatOptions.Instructions = instructions;

        return openAiClient.GetChatClient(modelId).AsAIAgent(new ChatClientAgentOptions { ChatOptions = chatOptions }
            .WithInferenceLogging(documentStore));
    }

    /// <summary>
    /// Requests <c>stream_options.include_usage</c> via <see cref="ChatCompletionOptions.Patch"/>, same as the other
    /// OpenAI-SDK factories, so a final <c>UsageContent</c> update carries the turn's token counts.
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
