using System.Net;
using System.Text;

namespace RedStar.UnitTest.Fakes;

/// <summary>
/// Replays one scripted response per request (SSE body or error), recording each request's URI, auth header
/// and JSON body so tests can assert the exact wire shape sent to LM Studio's native <c>/api/v1/chat</c>.
/// </summary>
internal sealed class ScriptedSseHandler : HttpMessageHandler
{
    private readonly Queue<(HttpStatusCode Status, string Body, string MediaType)> _responses = new();

    public List<CapturedRequest> Requests { get; } = [];

    public ScriptedSseHandler EnqueueSse(string sseBody)
    {
        _responses.Enqueue((HttpStatusCode.OK, sseBody, "text/event-stream"));
        return this;
    }

    public ScriptedSseHandler EnqueueError(HttpStatusCode status, string jsonBody)
    {
        _responses.Enqueue((status, jsonBody, "application/json"));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new CapturedRequest(request.Method, request.RequestUri, request.Headers.Authorization?.ToString(), body));

        var (status, content, mediaType) = _responses.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, mediaType) };
    }

    internal sealed record CapturedRequest(HttpMethod Method, Uri? Uri, string? Authorization, string? Body);

    /// <summary>Builds an SSE stream body from (event name, JSON payload) pairs, in LM Studio's wire format.</summary>
    public static string Sse(params (string Event, string Json)[] events) =>
        string.Concat(events.Select(e => $"event: {e.Event}\ndata: {e.Json}\n\n"));
}
