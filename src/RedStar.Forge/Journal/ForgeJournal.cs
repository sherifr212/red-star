using System.Text.Json;
using System.Text.Json.Serialization;

namespace RedStar.Forge.Journal;

/// <summary>Event kinds written to the journal. Plain strings so a newer build's journal still reads.</summary>
internal static class JournalKinds
{
    public const string SessionStart = "session_start";
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string ToolCall = "tool_call";
    public const string ToolDecision = "tool_decision";
    public const string ToolResult = "tool_result";
    public const string Error = "error";
}

/// <summary>One journal line.</summary>
internal sealed record JournalEvent(long Seq, DateTimeOffset Timestamp, string Kind, IReadOnlyDictionary<string, object?> Data);

/// <summary>
/// The append-only record of a Forge session: every user turn, model output, tool call, permission decision and
/// tool result. It is a record for audit, replay and evals, never read back into the model's context (the
/// loop's in-memory conversation is the context).
/// </summary>
internal interface IForgeJournal
{
    Task AppendAsync(string kind, IReadOnlyDictionary<string, object?> data, CancellationToken cancellationToken = default);
}

/// <summary>Journaling off (<c>Forge:Journal=false</c>), and tests that don't care.</summary>
internal sealed class NullJournal : IForgeJournal
{
    public static NullJournal Instance { get; } = new();

    public Task AppendAsync(string kind, IReadOnlyDictionary<string, object?> data, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>Collects events in memory (tests).</summary>
internal sealed class InMemoryJournal : IForgeJournal
{
    private readonly List<JournalEvent> _events = [];

    public IReadOnlyList<JournalEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public Task AppendAsync(string kind, IReadOnlyDictionary<string, object?> data, CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            _events.Add(new JournalEvent(_events.Count, DateTimeOffset.UtcNow, kind, data));
        }

        return Task.CompletedTask;
    }
}

/// <summary>One JSON object per line in <c>&lt;directory&gt;/&lt;session&gt;.jsonl</c>. Appends are serialized within the process.</summary>
internal sealed class JsonlJournal : IForgeJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private long _seq;

    public JsonlJournal(string directory, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, sessionId + ".jsonl");
    }

    public string FilePath { get; }

    public async Task AppendAsync(string kind, IReadOnlyDictionary<string, object?> data, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var evt = new JournalEvent(_seq++, DateTimeOffset.UtcNow, kind, data);
            var line = JsonSerializer.Serialize(evt, JsonOptions) + "\n";
            await File.AppendAllTextAsync(FilePath, line, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }
}