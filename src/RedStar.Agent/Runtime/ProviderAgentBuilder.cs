using Microsoft.Agents.AI;

using RedStar.Base;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.ModelListing;

namespace RedStar.Agent.Runtime;

/// <summary>A provider-backed <see cref="AIAgent"/> plus what the startup banner reports about it.</summary>
internal sealed record ProviderAgent(AIAgent Agent, string Provider, string Endpoint, string Model, string? ModelNote);

/// <summary>
/// Builds the model-facing <see cref="AIAgent"/> from <c>RedStar.Base</c>'s provider factories. This is the one
/// place that switches on the provider (an explicit switch, same as <c>redstar</c>'s handlers): the tape
/// runtime above it only ever sees an <see cref="AIAgent"/>. Tools are never passed to the factories -- the
/// runner supplies tape tools per call as declarations so it can record every call and result on the tape.
/// No document store is passed either: the tape is this agent's record.
/// </summary>
internal sealed class ProviderAgentBuilder(
    GoogleAIHttpClient googleAIHttpClient, LMStudioHttpClient lmStudioHttpClient, OpenRouterHttpClient openRouterHttpClient,
    KiloHttpClient kiloHttpClient, IBMBobHttpClient ibmBobHttpClient)
{
    public async Task<ProviderAgent> BuildAsync(RedStarOptions options, string instructions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.Equals(options.Agent, AgentNames.LMStudio, StringComparison.OrdinalIgnoreCase))
        {
            var lmStudio = options.Agents.LMStudio;
            var models = await new LMStudioModelsClient(lmStudioHttpClient.HttpClient, options)
                .ListAsync(cancellationToken).ConfigureAwait(false);
            var selection = ModelSelector.SelectDefault(models, lmStudio.DefaultModel, allowJitLoad: true);
            if (!selection.Succeeded)
            {
                throw new InvalidOperationException(selection.ErrorMessage);
            }

            var modelId = selection.Model!.Id;
            var agent = LMStudioAgentFactory.Create(lmStudioHttpClient.HttpClient, options, modelId, instructions);
            return new ProviderAgent(agent, AgentNames.LMStudio, lmStudio.BaseUrl, modelId, selection.InfoMessage);
        }

        if (string.Equals(options.Agent, AgentNames.OpenRouter, StringComparison.OrdinalIgnoreCase))
        {
            var openRouter = options.Agents.OpenRouter;
            var selection = await SelectListedModelAsync(
                new OpenRouterModelsClient(openRouterHttpClient.HttpClient, options), openRouter.DefaultModel, cancellationToken)
                .ConfigureAwait(false);
            var agent = OpenRouterAgentFactory.Create(openRouterHttpClient.HttpClient, options, selection.Model!.Id, instructions);
            return new ProviderAgent(agent, AgentNames.OpenRouter, openRouter.BaseUrl, selection.Model.Id, selection.InfoMessage);
        }

        if (string.Equals(options.Agent, AgentNames.Kilo, StringComparison.OrdinalIgnoreCase))
        {
            var kilo = options.Agents.Kilo;
            var selection = await SelectListedModelAsync(
                new KiloModelsClient(kiloHttpClient.HttpClient, options), kilo.DefaultModel, cancellationToken)
                .ConfigureAwait(false);
            var agent = KiloAgentFactory.Create(kiloHttpClient.HttpClient, options, selection.Model!.Id, instructions);
            var note = KiloHeaders.ResolveApiKey(kilo) is null
                ? "No Kilo API key configured: only free models (':free' ids, kilo-auto/free) will work."
                : selection.InfoMessage;
            return new ProviderAgent(agent, AgentNames.Kilo, kilo.BaseUrl, selection.Model.Id, note);
        }

        if (string.Equals(options.Agent, AgentNames.IBMBob, StringComparison.OrdinalIgnoreCase))
        {
            // The key comes from config or, by default, the IBM_BOB_API_KEY environment variable (which sub-agent
            // child processes inherit); both the models client and the factory throw when neither holds one.
            var bob = options.Agents.IBMBob;
            var selection = await SelectListedModelAsync(
                new IBMBobModelsClient(ibmBobHttpClient.HttpClient, options), bob.DefaultModel, cancellationToken)
                .ConfigureAwait(false);
            var agent = IBMBobAgentFactory.Create(ibmBobHttpClient.HttpClient, options, selection.Model!.Id, instructions);
            return new ProviderAgent(agent, AgentNames.IBMBob, bob.BaseUrl, selection.Model.Id, selection.InfoMessage);
        }

        var googleAI = options.Agents.GoogleAI;
        if (string.IsNullOrWhiteSpace(googleAI.DefaultModel))
        {
            throw new InvalidOperationException(
                "No Gemini model configured. Pass --model or set RedStar:Agents:GoogleAI:DefaultModel.");
        }

        var googleAgent = GoogleAIAgentFactory.Create(() => googleAIHttpClient.HttpClient, options, googleAI.DefaultModel, instructions);
        return new ProviderAgent(googleAgent, AgentNames.GoogleAI, googleAI.BaseUrl, googleAI.DefaultModel, null);
    }

    /// <summary>
    /// For hosted gateways (OpenRouter, Kilo, IBM Bob): the configured model must be one the gateway actually lists, so a
    /// typo fails at startup with a clear message instead of as an opaque error on the first turn -- the same
    /// check <c>redstar</c> does.
    /// </summary>
    private static async Task<ModelSelectionResult> SelectListedModelAsync(
        IModelsClient modelsClient, string configuredModel, CancellationToken cancellationToken)
    {
        var models = await modelsClient.ListAsync(cancellationToken).ConfigureAwait(false);
        var selection = ModelSelector.SelectDefault(models, configuredModel);
        return selection.Succeeded ? selection : throw new InvalidOperationException(selection.ErrorMessage);
    }
}