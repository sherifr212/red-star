using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using RedStar.Base.ModelListing;
using RedStar.Base.Telemetry;

namespace RedStar.Base.Agents.IBMBob;

/// <summary>
/// Lists the models an IBM Bob API key can use, via <c>GET {BaseUrl}/model/info</c>.
/// </summary>
/// <remarks>
/// Bob's inference API is LiteLLM-shaped: <c>/model/info</c> returns <c>{"data":[{"model_name": ...,
/// "model_info": {...}}]}</c>, where <c>model_name</c> is the alias a chat request names (e.g. <c>premium</c>).
/// That endpoint is used rather than <c>/models</c> because it also reports each route's context window, mode and
/// visibility. Routes marked <c>exposed: false</c> or <c>completion_only: true</c> aren't chat models and are
/// dropped; <c>mode: "embedding"</c> becomes <see cref="ModelInfo.Type"/> <c>embeddings</c>, which
/// <see cref="ModelSelector"/> ignores. Bob is a hosted service, so every listed model is
/// <see cref="ModelInfo.Loaded"/>. The payload shape comes from community clients (see
/// <see cref="IBMBobHeaders"/>), not from IBM's docs.
/// </remarks>
public sealed class IBMBobModelsClient : IModelsClient
{
    private readonly HttpClient _httpClient;

    /// <param name="httpClient">Transport to use. Caller owns its construction/lifetime.</param>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public IBMBobModelsClient(HttpClient httpClient, RedStarOptions options, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        var bob = options.Agents.IBMBob;
        var apiKey = IBMBobHeaders.RequireApiKey(bob, getEnvironmentVariable);

        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(EnsureTrailingSlash(bob.BaseUrl));
        // Set without validation: AuthenticationHeaderValue would be fine too, but this keeps the exact
        // "Apikey <key>" string IBMBobHeaders builds for the chat path.
        _httpClient.DefaultRequestHeaders.Remove("Authorization");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", IBMBobHeaders.AuthorizationValue(apiKey));
        foreach (var (name, value) in IBMBobHeaders.GetRoutingHeaders(bob))
        {
            _httpClient.DefaultRequestHeaders.Remove(name);
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var activity = RedStarTelemetry.ActivitySource.StartActivity("IBMBobModelsClient.ListAsync", ActivityKind.Client);
        var logger = RedStarTelemetry.CreateLogger("RedStar.Agents.IBMBob.IBMBobModelsClient");
        var stopwatch = Stopwatch.StartNew();
        var tags = new TagList { { "operation", "models" } };

        try
        {
            using var response = await _httpClient.GetAsync("model/info", cancellationToken);
            ThrowIfEdgeBlocked(response);
            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadFromJsonAsync<BobModelInfoResponse>(cancellationToken: cancellationToken);
            var models = ToModels(payload?.Data ?? []);

            var modelIds = string.Join(", ", models.Select(m => m.Id));
            activity?.SetTag("models.count", models.Count);
            activity?.SetTag("models.ids", modelIds);
            logger.LogModelsListed(models.Count, stopwatch.Elapsed.TotalMilliseconds, modelIds);

            return models;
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

    private static List<ModelInfo> ToModels(IEnumerable<BobModelEntry?> entries)
    {
        var models = new List<ModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var id = entry?.ModelName?.Trim();
            var info = entry?.ModelInfo;
            if (string.IsNullOrEmpty(id) || info is null || info.Exposed == false || info.CompletionOnly == true || !seen.Add(id))
            {
                continue;
            }

            var type = string.Equals(info.Mode, "embedding", StringComparison.OrdinalIgnoreCase) ? "embeddings" : null;
            var context = info.MaxInputTokens is > 0 and <= int.MaxValue ? (int?)info.MaxInputTokens : null;
            models.Add(new ModelInfo(id, Loaded: true, Type: type, MaxContextLength: context));
        }

        return models;
    }

    /// <summary>
    /// Bob's API sits behind Cloudflare, which answers some networks with an HTML "you have been blocked" page and a
    /// 403 before the request reaches Bob. Reported separately so it isn't mistaken for a bad key.
    /// </summary>
    private static void ThrowIfEdgeBlocked(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Content.Headers.ContentType?.MediaType is "text/html")
        {
            throw new HttpRequestException(
                "IBM Bob's API edge (Cloudflare) blocked this request before it reached Bob (HTTP 403, HTML page). " +
                "This is a network-level block, not an API key problem; try another network or ask IBM support.",
                inner: null, HttpStatusCode.Forbidden);
        }
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";

    private sealed record BobModelInfoResponse(
        [property: JsonPropertyName("data")] List<BobModelEntry?>? Data);

    private sealed record BobModelEntry(
        [property: JsonPropertyName("model_name")] string? ModelName,
        [property: JsonPropertyName("model_info")] BobModelDetails? ModelInfo);

    private sealed record BobModelDetails(
        [property: JsonPropertyName("mode")] string? Mode,
        [property: JsonPropertyName("max_input_tokens")] long? MaxInputTokens,
        [property: JsonPropertyName("exposed")] bool? Exposed,
        [property: JsonPropertyName("completion_only")] bool? CompletionOnly);
}
