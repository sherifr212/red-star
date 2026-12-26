using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace RedStar.Agent.Orchestration;

/// <summary>
/// The work item the orchestrator hands a sub-agent. It is the sub-agent's <em>entire</em> starting context:
/// nothing from the orchestrator's own tape is sent along, so the orchestrator must choose what goes into
/// <see cref="Context"/>, and must say in <see cref="OutputContract"/> exactly what it wants back.
/// </summary>
internal sealed record SubAgentBrief
{
    /// <summary>Short label for the work item, used in markers and results (e.g. "survey-auth-code").</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>The one concrete goal of this work item.</summary>
    [JsonPropertyName("objective")]
    public string Objective { get; init; } = "";

    /// <summary>The facts, inputs and earlier results the sub-agent needs -- and only those.</summary>
    [JsonPropertyName("context")]
    public string Context { get; init; } = "";

    /// <summary>Exactly what the reply must contain, and in which format.</summary>
    [JsonPropertyName("output_contract")]
    public string OutputContract { get; init; } = "";

    /// <summary>Rules the work must respect (scope limits, things not to do, ...).</summary>
    [JsonPropertyName("constraints")]
    public IReadOnlyList<string> Constraints { get; init; } = [];

    /// <summary>
    /// The configured external A2A agent (<c>TapeAgent:RemoteAgents</c>) to send this work item to, or empty for a
    /// new local sub-agent process.
    /// </summary>
    [JsonPropertyName("agent")]
    public string Agent { get; init; } = "";

    /// <summary>
    /// The provider a local sub-agent runs on (one of the agent's supported providers). Required for a local
    /// sub-agent; left out for an external agent, which is its own provider. The orchestrator always chooses: a
    /// sub-agent never silently inherits the orchestrator's provider.
    /// </summary>
    [JsonPropertyName("provider")]
    public string Provider { get; init; } = "";

    /// <summary>
    /// The model the sub-agent runs on. Required for a local sub-agent and for an agent that takes a model (the
    /// built-in Claude Code sub-agent); left out for an external A2A agent, which runs its own.
    /// </summary>
    [JsonPropertyName("model")]
    public string Model { get; init; } = "";

    /// <summary>
    /// The workspace tools a local sub-agent may use, granted by the orchestrator when it spawns it and fixed for the
    /// sub-agent's life; empty for none (tape tools only). Not allowed for an external agent, which has its own tools.
    /// </summary>
    [JsonPropertyName("tools")]
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Throws when a required field is missing, so a vague delegation fails at the tool call.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Objective))
        {
            throw new ArgumentException($"Task '{Name}': 'objective' is required.");
        }

        if (string.IsNullOrWhiteSpace(OutputContract))
        {
            throw new ArgumentException(
                $"Task '{Name}': 'output_contract' is required -- say exactly what the sub-agent must reply with, and in which format.");
        }
    }

    /// <summary>The sub-agent's opening user message.</summary>
    public string Render(int replyMaxChars)
    {
        var text = new StringBuilder()
            .AppendLine("[orchestrator brief] You have been delegated one work item.")
            .AppendLine()
            .Append("## Task: ").AppendLine(string.IsNullOrWhiteSpace(Name) ? "(unnamed)" : Name.Trim())
            .AppendLine()
            .AppendLine("## Objective")
            .AppendLine(Objective.Trim())
            .AppendLine()
            .AppendLine("## Context")
            .AppendLine(string.IsNullOrWhiteSpace(Context) ? "(none given)" : Context.Trim())
            .AppendLine("(This is all the context you are given. Find anything else with your own tools, or report what is missing.)");

        if (Tools.Count > 0)
        {
            text.AppendLine().AppendLine("## Tools")
                .Append("You may use ").Append(string.Join(", ", Tools))
                .AppendLine(" in the workspace (the shared working directory; paths are relative to it, and nothing outside it is reachable).");
        }

        if (Constraints.Count > 0)
        {
            text.AppendLine().AppendLine("## Constraints");
            foreach (var constraint in Constraints)
            {
                text.Append("- ").AppendLine(constraint.Trim());
            }
        }

        return text
            .AppendLine()
            .AppendLine("## Required reply")
            .AppendLine(OutputContract.Trim())
            .AppendLine()
            .Append("Your final reply is passed verbatim to the orchestrator. It must contain exactly what \"Required reply\" ")
            .Append("specifies, in that format, and nothing else: no preamble, no restating this brief, no account of how you ")
            .Append("worked, no tool output or working notes. Keep it under ")
            .Append(replyMaxChars.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" characters.")
            .ToString();
    }

    /// <summary>The user message for a follow-up turn.</summary>
    public static string RenderFollowUp(string message, int replyMaxChars) =>
        new StringBuilder()
            .AppendLine("[orchestrator follow-up]")
            .AppendLine(message.Trim())
            .AppendLine()
            .Append("Reply with exactly what this follow-up asks for, in the format it asks for (else the original required ")
            .Append("format). Do not repeat earlier replies unless asked, and do not include working notes, tool output or ")
            .Append("your reasoning. Keep it under ")
            .Append(replyMaxChars.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" characters.")
            .ToString();

    /// <summary>The request for a best-effort reply after a turn ran out of steps.</summary>
    public static string RenderStepLimit() =>
        "[runtime] You ran out of steps before replying. Do not call any more tools. Reply now, in the required format, " +
        "with what you have, and state in one line what is missing or unfinished.";

    /// <summary>The request to condense a reply that came back over the size limit.</summary>
    public static string RenderCondense(int actualChars, int replyMaxChars) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"[runtime] Your reply was {actualChars} characters; the limit is {replyMaxChars}. Reply again with only what " +
            $"the orchestrator asked for, in the required format, under {replyMaxChars} characters. Drop explanations first.");

    /// <summary>
    /// Cuts <paramref name="text"/> to at most <paramref name="maxChars"/> UTF-16 chars without splitting a surrogate
    /// pair: a cut between the two halves of an emoji or other non-BMP character would leave a lone surrogate, which
    /// is invalid text and fails or mangles when serialized.
    /// </summary>
    public static string Truncate(string text, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = Math.Max(0, maxChars);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut];
    }
}