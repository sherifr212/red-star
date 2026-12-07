namespace RedStar.Agent.Tapes;

/// <summary>Process-local <see cref="ITapeStore"/>, used by tests and by runs with <c>TapeAgent:Ephemeral</c> set.</summary>
internal sealed class InMemoryTapeStore : ITapeStore
{
    private readonly Dictionary<string, List<TapeEntry>> _tapes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;

    public InMemoryTapeStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public Task<TapeEntry> AppendAsync(string tape, TapeEntryDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (_gate)
        {
            var entries = GetOrCreate(tape);
            var nextId = entries.Count == 0 ? 1 : entries[^1].Id + 1;
            var entry = new TapeEntry(nextId, draft.Kind, draft.Payload.Clone(), draft.Meta.Clone(), _time.GetUtcNow());
            entries.Add(entry);
            return Task.FromResult(entry);
        }
    }

    public Task<IReadOnlyList<TapeEntry>> ReadAsync(string tape, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<TapeEntry> copy = _tapes.TryGetValue(tape, out var entries) ? [.. entries] : [];
            return Task.FromResult(copy);
        }
    }

    public Task SeedAsync(string tape, IReadOnlyList<TapeEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        lock (_gate)
        {
            var target = GetOrCreate(tape);
            if (target.Count > 0)
            {
                throw new InvalidOperationException($"Tape '{tape}' already has entries; seeding would rewrite history.");
            }

            target.AddRange(entries);
            return Task.CompletedTask;
        }
    }

    public IReadOnlyList<string> ListTapes()
    {
        lock (_gate)
        {
            return [.. _tapes.Where(t => t.Value.Count > 0).Select(t => t.Key).Order(StringComparer.Ordinal)];
        }
    }

    private List<TapeEntry> GetOrCreate(string tape)
    {
        TapeNames.Validate(tape);
        if (!_tapes.TryGetValue(tape, out var entries))
        {
            entries = [];
            _tapes[tape] = entries;
        }

        return entries;
    }
}