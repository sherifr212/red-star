using RedStar.Base.ModelListing;

namespace RedStar.Base.Agents.Kilo;

/// <summary>
/// Typed <see cref="HttpClient"/> wrapper for the Kilo agent -- see <c>UnslothHttpClient</c>'s remarks for the
/// rationale (typed clients over a string-named <see cref="IHttpClientFactory"/> client). Registered with a
/// <see cref="ConditionalAuthHandler"/>, like LM Studio's: Kilo Gateway serves its free models
/// (<c>:free</c> ids, <c>kilo-auto/free</c>) anonymously, so an empty API key means "send no Authorization
/// header" rather than an error.
/// </summary>
public sealed class KiloHttpClient
{
    public HttpClient HttpClient { get; }

    public KiloHttpClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        HttpClient = httpClient;
    }
}
