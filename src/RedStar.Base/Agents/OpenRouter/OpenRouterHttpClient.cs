namespace RedStar.Base.Agents.OpenRouter;

/// <summary>
/// Typed <see cref="HttpClient"/> wrapper for the OpenRouter agent -- see <c>UnslothHttpClient</c>'s
/// remarks for the rationale (typed clients over a string-named <see cref="IHttpClientFactory"/> client).
/// No message handler is attached to this type's registration in <c>Program.cs</c> -- OpenRouter always
/// requires a real API key, so there's no <c>ConditionalAuthHandler</c> equivalent (same as GoogleAI).
/// </summary>
public sealed class OpenRouterHttpClient
{
    public HttpClient HttpClient { get; }

    public OpenRouterHttpClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        HttpClient = httpClient;
    }
}