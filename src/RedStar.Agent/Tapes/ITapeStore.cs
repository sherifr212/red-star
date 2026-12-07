namespace RedStar.Agent.Tapes;

/// <summary>
/// Append-only storage for named tapes. There is deliberately no update or delete: the only mutation is
/// <see cref="AppendAsync"/> (plus <see cref="SeedAsync"/>, which only ever writes to an empty tape, to start a
/// fork as a verbatim copy of its parent's prefix).
/// </summary>
internal interface ITapeStore
{
    /// <summary>Appends to the tape's tail, assigning the next monotonic id (1 for an empty tape) and the date.</summary>
    Task<TapeEntry> AppendAsync(string tape, TapeEntryDraft draft, CancellationToken cancellationToken = default);

    /// <summary>All entries of <paramref name="tape"/> in append order; empty when the tape doesn't exist.</summary>
    Task<IReadOnlyList<TapeEntry>> ReadAsync(string tape, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="entries"/> verbatim (ids and dates preserved) into an empty tape. Throws if the tape
    /// already has entries -- this starts a fork, it can never rewrite history.
    /// </summary>
    Task SeedAsync(string tape, IReadOnlyList<TapeEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>Names of every tape that has at least one entry.</summary>
    IReadOnlyList<string> ListTapes();
}