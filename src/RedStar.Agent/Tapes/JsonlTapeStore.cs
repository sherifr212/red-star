using System.Text;
using System.Text.Json;

namespace RedStar.Agent.Tapes;

/// <summary>
/// One <c>&lt;tape&gt;.jsonl</c> file per tape, one <see cref="TapeEntry"/> JSON object per line. Writes are
/// append-only (<see cref="FileMode.Append"/>), so an existing line is never rewritten. A per-process lock
/// serializes appends; there is no cross-process lock, so two <c>redstar-agent</c> processes must not share a
/// session tape at the same time.
/// </summary>
internal sealed class JsonlTapeStore : ITapeStore
{
    private const string Extension = ".jsonl";

    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;

    // Last assigned id per tape, so an append doesn't need to re-read the whole file.
    private readonly Dictionary<string, long> _lastIds = new(StringComparer.Ordinal);

    public JsonlTapeStore(string directory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _time = time ?? TimeProvider.System;
        Directory.CreateDirectory(_directory);
    }

    public string RootDirectory => _directory;

    public async Task<TapeEntry> AppendAsync(string tape, TapeEntryDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        TapeNames.Validate(tape);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_lastIds.TryGetValue(tape, out var lastId))
            {
                var existing = await ReadUnlockedAsync(tape, cancellationToken).ConfigureAwait(false);
                lastId = existing.Count == 0 ? 0 : existing[^1].Id;
            }

            var entry = new TapeEntry(lastId + 1, draft.Kind, draft.Payload.Clone(), draft.Meta.Clone(), _time.GetUtcNow());
            await WriteLinesAsync(tape, [entry], cancellationToken).ConfigureAwait(false);
            _lastIds[tape] = entry.Id;
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TapeEntry>> ReadAsync(string tape, CancellationToken cancellationToken = default)
    {
        TapeNames.Validate(tape);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadUnlockedAsync(tape, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SeedAsync(string tape, IReadOnlyList<TapeEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        TapeNames.Validate(tape);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(PathFor(tape)) && new FileInfo(PathFor(tape)).Length > 0)
            {
                throw new InvalidOperationException($"Tape '{tape}' already has entries; seeding would rewrite history.");
            }

            await WriteLinesAsync(tape, entries, cancellationToken).ConfigureAwait(false);
            _lastIds[tape] = entries.Count == 0 ? 0 : entries[^1].Id;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<string> ListTapes() =>
        [.. Directory.EnumerateFiles(_directory, "*" + Extension)
            .Where(path => new FileInfo(path).Length > 0)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)];

    private string PathFor(string tape) => Path.Combine(_directory, tape + Extension);

    private async Task<IReadOnlyList<TapeEntry>> ReadUnlockedAsync(string tape, CancellationToken cancellationToken)
    {
        var path = PathFor(tape);
        if (!File.Exists(path))
        {
            return [];
        }

        var entries = new List<TapeEntry>();
        var lineNumber = 0;
        foreach (var line in await File.ReadAllLinesAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var entry = JsonSerializer.Deserialize<TapeEntry>(line, TapeJson.Options);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // A torn final line (process killed mid-write) must not make the whole tape unreadable. Every
                // complete line before it is still a valid fact, so skip only the damaged one.
                if (lineNumber == 1)
                {
                    throw;
                }
            }
        }

        return entries;
    }

    private async Task WriteLinesAsync(string tape, IReadOnlyList<TapeEntry> entries, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.Append(JsonSerializer.Serialize(entry, TapeJson.Options)).Append('\n');
        }

        await using var stream = new FileStream(PathFor(tape), FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Tape-name rules shared by every store: names become file names, so keep them boring.</summary>
internal static class TapeNames
{
    /// <summary>Separator between a parent tape's name and its fork suffix (<c>main__fork__2</c>).</summary>
    public const string ForkSeparator = "__fork__";

    public static void Validate(string tape)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tape);
        if (tape.Length > 120 || !tape.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || tape.StartsWith('.'))
        {
            throw new ArgumentException(
                $"Invalid tape name '{tape}': use 1-120 ASCII letters, digits, '-', '_' or '.', not starting with '.'.",
                nameof(tape));
        }
    }
}