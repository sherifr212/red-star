using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using RedStar.Base.ModelListing;
using RedStar.Base.Telemetry;

namespace RedStar.Base.Agents.Kilo;

/// <summary>
/// Lists models via Kilo Gateway's <c>GET /models</c> (public: works without an API key). Kilo is a hosted
/// gateway, so every listed model is reported as <see cref="ModelInfo.Loaded"/>, and <c>context_length</c>
/// populates <see cref="ModelInfo.MaxContextLength"/>.
/// </summary>
public sealed class KiloModelsClient : IModelsClient
{
    private readonly HttpClient _httpClient;

    /// <param name="httpClient">Transport to use. Caller owns its construction/lifetime.</param>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public KiloModelsClient(HttpClient httpClient, RedStarOptions options, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        var kilo = options.Agents.Kilo;
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(EnsureTrailingSlash(kilo.BaseUrl));
        var apiKey = KiloHeaders.ResolveApiKey(kilo, getEnvironmentVariable);
        if (apiKey is not null)
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        foreach (var (name, value) in KiloHeaders.GetHeaders(kilo))
        {
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var activity = RedStarTelemetry.ActivitySource.StartActivity("KiloModelsClient.ListAsync", ActivityKind.Client);
        var logger = RedStarTelemetry.CreateLogger("RedStar.Agents.Kilo.KiloModelsClient");
        var stopwatch = Stopwatch.StartNew();
        var tags = new TagList { { "operation", "models" } };

        try
        {
            using var response = await _httpClient.GetAsync("models", cancellationToken);
            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadFromJsonAsync<KiloModelListResponse>(cancellationToken: cancellationToken);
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

    private sealed record KiloModelListResponse(
        [property: JsonPropertyName("data")] List<KiloModelEntry> Data);

    private sealed record KiloModelEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("context_length")] int? ContextLength);
}
