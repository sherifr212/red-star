using RedStar.Agent.Context;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.Agent.Runtime;

/// <summary>Live progress of a run, for rendering. Every method has a no-op default.</summary>
internal interface IRunObserver
{
    void OnStepStarted(int step, TapeView view)
    {
    }

    void OnReasoningDelta(string text)
    {
    }

    void OnTextDelta(string text)
    {
    }

    void OnToolCall(RecordedToolCall call)
    {
    }

    /// <summary>Output a running tool produced so far (a shell command's lines), before its result.</summary>
    void OnToolProgress(RecordedToolCall call, string text)
    {
    }

    void OnToolResult(RecordedToolCall call, ToolOutcome outcome)
    {
    }

    void OnCompacted(TapeEntry anchor, int tokensBefore)
    {
    }

    void OnStepFinished(int step)
    {
    }
}

/// <summary>An observer that renders nothing.</summary>
internal sealed class NullRunObserver : IRunObserver
{
    public static NullRunObserver Instance { get; } = new();
}