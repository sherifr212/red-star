using System.ClientModel.Primitives;

namespace RedStar.Base.Agents.IBMBob;

/// <summary>
/// Authentication and routing headers for IBM Bob's inference API, built from <see cref="IBMBobAgentOptions"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Auth scheme.</b> Bob authenticates API keys as <c>Authorization: Apikey &lt;key&gt;</c> and rejects the
/// <c>Bearer</c> scheme the OpenAI SDK always sends, so <see cref="AuthPolicy"/> rewrites the header on every
/// request. IBM's docs don't publish the inference wire format; the scheme, the <c>/inference/v1</c> base and the
/// header names below come from community clients (opencode-ibm-bob, pi-bob, cuga-agent's CI). A curl probe in
/// December 2026 confirmed the scheme and the paths: the origin answers <c>Bearer</c> with "invalid jwt string",
/// parses <c>Apikey</c>, and on another region's host refused the key with "instance cannot be used in this
/// region". The us-east host's Cloudflare WAF blocked the developer's network on <c>/inference/*</c>, so no
/// successful response has been seen yet.
/// </para>
/// <para>
/// <b>Routing headers.</b> IBM's API-key docs (https://bob.ibm.com/docs/ide/account/api-keys) say an
/// <i>Inference</i> key is already scoped to one instance and team, while a <i>General</i> key must also name the
/// team on inference requests. <see cref="IBMBobAgentOptions.TeamId"/>/<see cref="IBMBobAgentOptions.InstanceId"/>
/// are sent as <c>x-team-id</c>/<c>x-instance-id</c>, the names Bob Shell itself uses, and only when set.
/// </para>
/// </remarks>
public static class IBMBobHeaders
{
    public const string AuthScheme = "Apikey";
    public const string TeamIdHeader = "x-team-id";
    public const string InstanceIdHeader = "x-instance-id";

    /// <summary>
    /// The <c>User-Agent</c> <see cref="IBMBobHttpClient"/> sends when none is set: <c>RedStar/&lt;version&gt;</c>, an
    /// honest product token. Bob's Cloudflare edge blocks requests that carry no <c>User-Agent</c> at all.
    /// </summary>
    public static string UserAgent { get; } =
        $"RedStar/{typeof(IBMBobHeaders).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";

    /// <summary>
    /// The key to use: <see cref="IBMBobAgentOptions.ApiKey"/> when set, otherwise the environment variable named
    /// by <see cref="IBMBobAgentOptions.ApiKeyEnvironmentVariable"/> (default <c>IBM_BOB_API_KEY</c>). Returns
    /// null when neither holds one. The value is only ever placed on a request header; never log or print it.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public static string? ResolveApiKey(IBMBobAgentOptions options, Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ApiKeyEnvironment.Resolve(options.ApiKey, options.ApiKeyEnvironmentVariable, getEnvironmentVariable);
    }

    /// <summary>Like <see cref="ResolveApiKey"/>, but throws when no key is configured: Bob has no anonymous mode.</summary>
    public static string RequireApiKey(IBMBobAgentOptions options, Func<string, string?>? getEnvironmentVariable = null) =>
        ResolveApiKey(options, getEnvironmentVariable)
        ?? throw new InvalidOperationException(
            $"IBM Bob API key is required. Set the {DescribeEnvironmentVariable(options)} environment variable, " +
            "--api-key, RedStar__Agents__IBMBob__ApiKey, or appsettings.local.json.");

    /// <summary>The non-secret routing headers (<c>x-team-id</c>, <c>x-instance-id</c>) that are configured.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> GetRoutingHeaders(IBMBobAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var headers = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrWhiteSpace(options.TeamId))
        {
            headers.Add(new(TeamIdHeader, options.TeamId.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(options.InstanceId))
        {
            headers.Add(new(InstanceIdHeader, options.InstanceId.Trim()));
        }

        return headers;
    }

    /// <summary>The <c>Authorization</c> header value Bob expects for an API key.</summary>
    public static string AuthorizationValue(string apiKey) => $"{AuthScheme} {apiKey}";

    private static string DescribeEnvironmentVariable(IBMBobAgentOptions options) =>
        string.IsNullOrWhiteSpace(options.ApiKeyEnvironmentVariable) ? "IBM_BOB_API_KEY" : options.ApiKeyEnvironmentVariable.Trim();

    /// <summary>
    /// Sets Bob's <c>Authorization: Apikey</c> header and the routing headers on every request sent through an
    /// OpenAI SDK pipeline. Added at <see cref="PipelinePosition.BeforeTransport"/> so it runs after the SDK's own
    /// per-try <c>Bearer</c> policy and replaces that header rather than being overwritten by it.
    /// </summary>
    internal sealed class AuthPolicy(string apiKey, IReadOnlyList<KeyValuePair<string, string>> routingHeaders) : PipelinePolicy
    {
        private readonly string _authorization = AuthorizationValue(apiKey);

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
            message.Request.Headers.Set("Authorization", _authorization);
            foreach (var (name, value) in routingHeaders)
            {
                message.Request.Headers.Set(name, value);
            }
        }
    }
}
