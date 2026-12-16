using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.Agents.Unsloth;

using Spectre.Console.Cli;

namespace RedStar.Cli.Commands;

public sealed class ModelsCommand : AsyncCommand<CommonSettings>
{
    private readonly UnslothHttpClient _unslothHttpClient;
    private readonly LMStudioHttpClient _lmStudioHttpClient;
    private readonly GoogleAIHttpClient _googleAIHttpClient;

    private readonly OpenRouterHttpClient _openRouterHttpClient;
    private readonly KiloHttpClient _kiloHttpClient;
    private readonly IBMBobHttpClient _ibmBobHttpClient;

    public ModelsCommand(UnslothHttpClient unslothHttpClient, LMStudioHttpClient lmStudioHttpClient,
                         GoogleAIHttpClient googleAIHttpClient, OpenRouterHttpClient openRouterHttpClient,
                         KiloHttpClient kiloHttpClient, IBMBobHttpClient ibmBobHttpClient)
    {
        _kiloHttpClient = kiloHttpClient;
        _ibmBobHttpClient = ibmBobHttpClient;
        _openRouterHttpClient = openRouterHttpClient;
        _unslothHttpClient = unslothHttpClient;
        _lmStudioHttpClient = lmStudioHttpClient;
        _googleAIHttpClient = googleAIHttpClient;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, CommonSettings settings, CancellationToken cancellationToken)
    {
        var options = RedStarOptionsFactory.Build(settings.Agent, settings.Endpoint, settings.ApiKey);
        return await ModelsCommandHandler.RunAsync(
            options, cancellationToken,
            unslothHttpClient: _unslothHttpClient,
            lmStudioHttpClient: _lmStudioHttpClient,
            googleAIHttpClient: _googleAIHttpClient,
            openRouterHttpClient: _openRouterHttpClient,
            kiloHttpClient: _kiloHttpClient,
            ibmBobHttpClient: _ibmBobHttpClient,
            runId: settings.RunId);
    }
}