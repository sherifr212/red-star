using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using RedStar.Base.ModelListing;
using RedStar.Base.Telemetry;

namespace RedStar.Base.Agents.OpenRouter;

/// <summary>
/// Lists models via OpenRouter's <c>GET /models</c>. OpenRouter is a hosted gateway, so every listed model
/// is reported as <see cref="ModelInfo.Loaded"/> (there is no load-state concept), and
/// <c>context_length</c> populates <see cref="ModelInfo.MaxContextLength"/>.
/// </summary>
public sealed class OpenRouterModelsClient : IModelsClient
{
    private readonly HttpClient _httpClient;

    /// <param name="httpClient">Transport to use. Caller owns its construction/lifetime.</param>
    public OpenRouterModelsClient(HttpClient httpClient, RedStarOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        var openRouter = options.Agents.OpenRouter;
        if (string.IsNullOrEmpty(openRouter.ApiKey))
        {
            throw new InvalidOperationException(
                "OpenRouter API key is required. Set it via --api-key, the RedStar__Agents__OpenRouter__ApiKey " +
                "environment variable, or appsettings.local.json.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(EnsureTrailingSlash(openRouter.BaseUrl));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", openRouter.ApiKey);
        foreach (var (name, value) in OpenRouterAttribution.GetHeaders(openRouter))
        {
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var activity = RedStarTelemetry.ActivitySource.StartActivity("OpenRouterModelsClient.ListAsync", ActivityKind.Client);
        var logger = RedStarTelemetry.CreateLogger("RedStar.Agents.OpenRouter.OpenRouterModelsClient");
        var stopwatch = Stopwatch.StartNew();
        var tags = new TagList { { "operation", "models" } };

        try
        {
            using var response = await _httpClient.GetAsync("models", cancellationToken);
            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadFromJsonAsync<OpenRouterModelListResponse>(cancellationToken: cancellationToken);
            var entries = payload?.Data ?? [];

            var modelIds = string.Join(", ", entries.Select(m => m.Id));
            activity?.SetTag("models.count", entries.Count);
            activity?.SetTag("models.ids", modelIds);
            logger.LogModelsListed(entries.Count, stopwatch.Elapsed.TotalMilliseconds, modelIds);

            return entries
                .Select(m => new ModelInfo(m.Id, Loaded: true, Type: null, MaxContextLength: m.ContextLength))
                .ToList();
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            logger.LogModelsListFailed(ex, stopwatch.Elapsed.TotalMilliseconds);
            throw;
        }
        finally
        {
            RedStarTelemetry.RequestCount.Add(1, tags);
            RedStarTelemetry.RequestDuration.Record(stopwatch.Elapsed.TotalMilliseconds, tags);
        }
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";

    private sealed record OpenRouterModelListResponse(
        [property: JsonPropertyName("data")] List<OpenRouterModelEntry> Data);

    private sealed record OpenRouterModelEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("context_length")] int? ContextLength);
}