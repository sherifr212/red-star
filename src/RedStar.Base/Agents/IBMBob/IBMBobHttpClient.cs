namespace RedStar.Base.Agents.IBMBob;

/// <summary>
/// Typed <see cref="HttpClient"/> wrapper for the IBM Bob agent -- see <c>UnslothHttpClient</c>'s remarks for the
/// rationale (typed clients over a string-named <see cref="IHttpClientFactory"/> client). Hosts register it with
/// no message handler: Bob always requires a key, so there's no <c>ConditionalAuthHandler</c> (same as OpenRouter),
/// and the factory and models client set Bob's own <c>Apikey</c> auth header themselves.
/// </summary>
/// <remarks>
/// The wrapper gives the client a <c>User-Agent</c> (<see cref="IBMBobHeaders.UserAgent"/>) unless one is already
/// set. <see cref="HttpClient"/> sends none by default, and Bob's Cloudflare edge answers a request without one
/// with a 403 HTML block page. The chat path's OpenAI SDK sets its own <c>User-Agent</c> per request, which wins
/// over this default; the models client, a plain <see cref="HttpClient"/>, relies on it.
/// </remarks>
public sealed class IBMBobHttpClient
{
    public HttpClient HttpClient { get; }

    public IBMBobHttpClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(IBMBobHeaders.UserAgent);
        }

        HttpClient = httpClient;
    }
}
