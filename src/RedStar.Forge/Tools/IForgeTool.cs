using Microsoft.Extensions.AI;

using RedStar.Forge.Policy;

namespace RedStar.Forge.Tools;

/// <summary>The outcome of one tool invocation: the text the model sees as the tool result.</summary>
internal sealed record ToolOutcome(string Output, bool IsError = false)
{
    public static ToolOutcome Error(string message) => new($"error: {message}", IsError: true);
}

/// <summary>
/// A model-callable tool. Tools are offered to the provider as declarations only (see <see cref="Declaration"/>),
/// so the harness -- not the framework -- decides whether a call runs, records it, and runs it here.
/// </summary>
internal interface IForgeTool
{
    string Name { get; }

    ToolRisk Risk { get; }

    /// <summary>An <see cref="AIFunctionFactory.CreateDeclaration(string, string?, System.Text.Json.JsonElement, System.Text.Json.JsonElement?)"/> declaration: schema, no body.</summary>
    AITool Declaration { get; }

    /// <summary>A one-line, human-readable description of what this call would do (shown in approval prompts).</summary>
    string Summarize(ToolArguments args);

    /// <summary>Runs the call. Expected failures (bad arguments, missing files) come back as an error outcome, not an exception.</summary>
    Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken);
}

/// <summary>Size and time limits every tool respects, so one call can never flood the context or hang the run.</summary>
internal sealed record ToolLimits(int MaxOutputChars = 16_000, int MaxReadLines = 400, int CommandTimeoutSeconds = 120)
{
    public const int MaxSearchFileBytes = 2 * 1024 * 1024;
    public const int MaxListEntries = 500;
    public const int MaxGrepMatches = 200;
}