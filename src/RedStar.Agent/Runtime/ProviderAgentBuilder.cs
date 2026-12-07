using Microsoft.Agents.AI;

using RedStar.Base;
using RedStar.Base.Agents.GoogleAI;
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
    GoogleAIHttpClient googleAIHttpClient, LMStudioHttpClient lmStudioHttpClient, OpenRouterHttpClient openRouterHttpClient)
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

            // Same check as redstar: the configured slug must be one OpenRouter actually lists, so a typo fails
            // here with a clear message instead of as an opaque error on the first turn.
            var models = await new OpenRouterModelsClient(openRouterHttpClient.HttpClient, options)
                .ListAsync(cancellationToken).ConfigureAwait(false);
            var selection = ModelSelector.SelectDefault(models, openRouter.DefaultModel);
            if (!selection.Succeeded)
            {
                throw new InvalidOperationException(selection.ErrorMessage);
            }

            var modelId = selection.Model!.Id;
            var agent = OpenRouterAgentFactory.Create(openRouterHttpClient.HttpClient, options, modelId, instructions);
            return new ProviderAgent(agent, AgentNames.OpenRouter, openRouter.BaseUrl, modelId, selection.InfoMessage);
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
}