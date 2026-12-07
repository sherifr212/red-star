using RedStar.Agent.Tapes;

namespace RedStar.Agent.Runtime;

/// <summary>
/// The tape the agent is currently recording to. Mutable only so <c>,fork</c>/<c>,merge</c> can move the agent
/// onto a fork and back; the tapes themselves stay append-only.
/// </summary>
internal sealed class TapeSession
{
    public TapeSession(ITapeStore store, string tapeName)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        Current = new Tape(store, tapeName);
    }

    public ITapeStore Store { get; }

    public Tape Current { get; set; }
}