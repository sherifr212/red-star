using Microsoft.Extensions.AI;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>
/// An <see cref="IChatClient"/> that answers each successive call with the next scripted response, and records
/// what every call was sent.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<IReadOnlyList<AIContent>> _responses;

    public ScriptedChatClient(params IReadOnlyList<AIContent>[] responses)
    {
        _responses = new Queue<IReadOnlyList<AIContent>>(responses);
    }

    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

    public List<ChatOptions?> Options { get; } = [];

    /// <summary>How long each call takes before it answers, to simulate a slow model (default none).</summary>
    public TimeSpan Delay { get; init; }

    public static IReadOnlyList<AIContent> Text(string text) => [new TextContent(text)];

    public static IReadOnlyList<AIContent> Call(string callId, string name, Dictionary<string, object?> args) =>
        [new FunctionCallContent(callId, name, args)];

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add(messages.ToList());
        Options.Add(options);
        if (_responses.Count == 0)
        {
            throw new InvalidOperationException("ScriptedChatClient ran out of scripted responses.");
        }

        var contents = _responses.Dequeue();
        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, [.. contents]);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}