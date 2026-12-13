using RedStar.Forge.Policy;
using RedStar.Forge.Tools;

namespace RedStar.Forge.Runtime;

/// <summary>A tool call the model asked for.</summary>
internal sealed record ForgeToolCall(string Id, string Name, IDictionary<string, object?> Arguments);

/// <summary>Watches a run (rendering). Every method has a no-op default so the loop runs headless.</summary>
internal interface IForgeObserver
{
    void OnStepStarted(int step)
    {
    }

    void OnReasoningDelta(string text)
    {
    }

    void OnTextDelta(string text)
    {
    }

    void OnStepFinished(int step)
    {
    }

    void OnToolCall(ForgeToolCall call, string summary, ToolRisk risk)
    {
    }

    void OnToolDenied(ForgeToolCall call, string reason)
    {
    }

    void OnToolResult(ForgeToolCall call, ToolOutcome outcome)
    {
    }
}

internal sealed class NullForgeObserver : IForgeObserver
{
    public static NullForgeObserver Instance { get; } = new();
}