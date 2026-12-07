using System.ComponentModel;

using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// Command-line options. The provider flags (<c>--agent</c>, <c>--endpoint</c>, <c>--api-key</c>, <c>-m</c>,
/// <c>--thinking-effort</c>, <c>--include-thoughts</c>) mean exactly what they mean for <c>redstar chat</c>.
/// </summary>
internal sealed class AgentSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider: \"GoogleAI\" (default) or \"LMStudio\". Chosen on the command line only.")]
    public string? Agent { get; set; }

    [CommandOption("--endpoint")]
    [Description("Provider base URL. Overrides RedStar:Agents:<Agent>:BaseUrl.")]
    public string? Endpoint { get; set; }

    [CommandOption("--api-key")]
    [Description("Provider API key. Overrides RedStar:Agents:<Agent>:ApiKey (RedStar__Agents__<Agent>__ApiKey).")]
    public string? ApiKey { get; set; }

    [CommandOption("-m|--model")]
    [Description("Model id. Overrides RedStar:Agents:<Agent>:DefaultModel.")]
    public string? Model { get; set; }

    [CommandOption("-p|--prompt")]
    [Description("Run one turn with this prompt, print the answer, and exit. Omit for an interactive session.")]
    public string? Prompt { get; set; }

    [CommandOption("-s|--system")]
    [Description("Extra instructions appended to the agent's system prompt.")]
    public string? System { get; set; }

    [CommandOption("--thinking-effort")]
    [Description("GoogleAI only: None/Low/Medium/High. Overrides RedStar:Agents:GoogleAI:ThinkingEffort.")]
    public string? ThinkingEffort { get; set; }

    [CommandOption("--include-thoughts")]
    [Description("GoogleAI only: request Gemini's thought trace. Overrides RedStar:Agents:GoogleAI:IncludeThoughts.")]
    public bool? IncludeThoughts { get; set; }

    [CommandOption("--session")]
    [Description("Session (tape) name; each session is its own isolated tape. Default: TapeAgent:Session (\"default\").")]
    public string? Session { get; set; }

    [CommandOption("--tape-dir")]
    [Description("Folder holding the session tapes (<session>.jsonl). Default: TapeAgent:TapeDirectory, else %LOCALAPPDATA%/RedStar/tapes.")]
    public string? TapeDirectory { get; set; }

    [CommandOption("--max-steps")]
    [Description("Most model calls per user turn. Default: TapeAgent:MaxStepsPerRun (24).")]
    public int? MaxSteps { get; set; }

    [CommandOption("--ephemeral")]
    [Description("Keep the tape in memory only; nothing is written to disk.")]
    public bool Ephemeral { get; set; }

    [CommandOption("--hide-reasoning")]
    [Description("Don't print the model's reasoning trace (it is still recorded on the tape).")]
    public bool HideReasoning { get; set; }
}