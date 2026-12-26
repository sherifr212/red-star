using Microsoft.Extensions.Logging;

using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.Agents.Unsloth;
using RedStar.Base.ModelListing;
using RedStar.Base.Telemetry;
using RedStar.Cli.Rendering;

using Spectre.Console;

namespace RedStar.Cli;

internal static class ModelsCommandHandler
{
    /// <param name="unslothHttpClient">Typed HttpClient for the Unsloth agent. Only null in tests, which always supply modelsClientFactory directly.</param>
    /// <param name="lmStudioHttpClient">Typed HttpClient for the LM Studio agent. Same nullability contract as <paramref name="unslothHttpClient"/>.</param>
    /// <param name="googleAIHttpClient">Typed HttpClient for the GoogleAI agent. Same nullability contract as <paramref name="unslothHttpClient"/>.</param>
    /// <param name="modelsClientFactory">
    /// Builds the <see cref="IModelsClient"/> to query. Defaults to a real <see cref="ModelsClient"/> or
    /// <c>LMStudioModelsClient</c> depending on <see cref="RedStarOptions.Agent"/> (same per-agent switch
    /// as <see cref="ChatCommandHandler.RunAsync"/>'s <c>modelsClientFactory</c> default); tests can
    /// substitute a fake here without touching the network.
    /// </param>
    /// <param name="runId">
    /// Correlation ID tagged onto this run's root OTel span (<c>run.correlation.id</c>). Falls back to the
    /// <c>REDSTAR_RUN_ID</c> environment variable, then a generated GUID. See the identical parameter on
    /// <see cref="ChatCommandHandler.RunAsync"/> for the full rationale.
    /// </param>
    public static async Task<int> RunAsync(
        RedStarOptions options,
        CancellationToken cancellationToken,
        UnslothHttpClient? unslothHttpClient = null,
        LMStudioHttpClient? lmStudioHttpClient = null,
        GoogleAIHttpClient? googleAIHttpClient = null,
        OpenRouterHttpClient? openRouterHttpClient = null,
        KiloHttpClient? kiloHttpClient = null,
        IBMBobHttpClient? ibmBobHttpClient = null,
        Func<RedStarOptions, IModelsClient>? modelsClientFactory = null,
        string? runId = null)
    {
        using var activity = RedStarTelemetry.ActivitySource.StartActivity("redstar.models");
        runId ??= Environment.GetEnvironmentVariable("REDSTAR_RUN_ID") ?? Guid.NewGuid().ToString("N");
        activity?.SetTag("run.correlation.id", runId);

        var logger = RedStarTelemetry.CreateLogger("RedStar.Cli.ModelsCommandHandler");
        logger.LogInformation("Starting redstar models run {RunId}", runId);

        var isLMStudio = string.Equals(options.Agent, AgentNames.LMStudio, StringComparison.OrdinalIgnoreCase);
        var isClaudeCode = string.Equals(options.Agent, AgentNames.ClaudeCode, StringComparison.OrdinalIgnoreCase);
        var isGoogleAI = string.Equals(options.Agent, AgentNames.GoogleAI, StringComparison.OrdinalIgnoreCase);
        var isOpenRouter = string.Equals(options.Agent, AgentNames.OpenRouter, StringComparison.OrdinalIgnoreCase);
        var isKilo = string.Equals(options.Agent, AgentNames.Kilo, StringComparison.OrdinalIgnoreCase);
        var isIBMBob = string.Equals(options.Agent, AgentNames.IBMBob, StringComparison.OrdinalIgnoreCase);

        // unslothHttpClient/lmStudioHttpClient/googleAIHttpClient are only null in tests, which always
        // supply modelsClientFactory directly and so never evaluate these lambdas; production always
        // resolves ModelsCommand through DI (see Program.cs), so the relevant one is non-null whenever
        // these bodies actually run. ClaudeCode is a subprocess agent, not an HTTP one, so it never touches
        // any of them.
        modelsClientFactory ??= isClaudeCode
            ? static opts => new ClaudeCodeModelsClient()
            : isGoogleAI
                ? opts => new GoogleAIModelsClient(googleAIHttpClient!.HttpClient, opts)
                : isOpenRouter
                    ? opts => new OpenRouterModelsClient(openRouterHttpClient!.HttpClient, opts)
                : isKilo
                    ? opts => new KiloModelsClient(kiloHttpClient!.HttpClient, opts)
                : isIBMBob
                    ? opts => new IBMBobModelsClient(ibmBobHttpClient!.HttpClient, opts)
                : isLMStudio
                    ? opts => new LMStudioModelsClient(lmStudioHttpClient!.HttpClient, opts)
                    : opts => new ModelsClient(unslothHttpClient!.HttpClient, opts);

        var modelsClient = modelsClientFactory(options);
        try
        {
            var models = await modelsClient.ListAsync(cancellationToken);
            if (models.Count == 0)
            {
                AnsiConsole.MarkupLine("[yellow]No models available.[/] Load one on the server first.");
                return 0;
            }

            IModelTableRenderer renderer = isLMStudio ? new LMStudioModelTableRenderer() : new DefaultModelTableRenderer();
            var table = renderer.Render(models);

            AnsiConsole.Write(table);
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run {RunId} failed to list models", runId);
            ConsoleOutput.Error.MarkupLine($"[red]Error listing models: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }

    internal static string FormatDetails(ModelInfo model)
    {
        var parts = new List<string>();
        if (model.Type is { Length: > 0 })
        {
            parts.Add(model.Type);
        }

        if (model.MaxContextLength is { } contextLength)
        {
            parts.Add($"{contextLength} ctx");
        }

        if (model.Quantization is { Length: > 0 })
        {
            parts.Add(model.Quantization);
        }

        return string.Join(" · ", parts);
    }
}