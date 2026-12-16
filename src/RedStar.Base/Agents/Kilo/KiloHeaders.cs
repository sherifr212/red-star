using System.ClientModel.Primitives;

namespace RedStar.Base.Agents.Kilo;

/// <summary>
/// Optional Kilo Gateway request headers built from <see cref="KiloAgentOptions"/>. Only
/// <c>X-KiloCode-OrganizationId</c> is sent today (when <see cref="KiloAgentOptions.OrganizationId"/> is set),
/// scoping requests to a Kilo organization; see https://kilo.ai/docs/gateway/authentication.
/// </summary>
public static class KiloHeaders
{
    public const string OrganizationIdHeader = "X-KiloCode-OrganizationId";

    /// <summary>
    /// The key to use: <see cref="KiloAgentOptions.ApiKey"/> when set, otherwise the environment variable named by
    /// <see cref="KiloAgentOptions.ApiKeyEnvironmentVariable"/> (off by default). Null means anonymous (free models
    /// only). The value is only ever placed on a request header; never log or print it.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public static string? ResolveApiKey(KiloAgentOptions options, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ApiKeyEnvironment.Resolve(options.ApiKey, options.ApiKeyEnvironmentVariable, getEnvironmentVariable);
    }

    public static IReadOnlyList<KeyValuePair<string, string>> GetHeaders(KiloAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return string.IsNullOrWhiteSpace(options.OrganizationId)
            ? []
            : [new(OrganizationIdHeader, options.OrganizationId.Trim())];
    }

    /// <summary>Adds the headers to every request sent through an OpenAI SDK client pipeline.</summary>
    internal sealed class HeaderPolicy(IReadOnlyList<KeyValuePair<string, string>> headers) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            await ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void Apply(PipelineMessage message)
        {
            foreach (var (name, value) in headers)
            {
                message.Request.Headers.Set(name, value);
            }
        }
    }
}
