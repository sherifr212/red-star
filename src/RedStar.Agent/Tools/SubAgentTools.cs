using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

using RedStar.Agent.Orchestration;
using RedStar.Agent.Tapes;
using RedStar.Base;

namespace RedStar.Agent.Tools;

/// <summary>
/// The orchestrator's model-callable tools over a <see cref="SubAgentPool"/>. Like the tape tools they are
/// declarations only: <see cref="TapeTools"/> routes calls here, so every delegation, follow-up and reply is
/// recorded on the orchestrator's tape as an ordinary tool call / tool result pair.
/// </summary>
internal sealed partial class SubAgentTools
{
    public const string Delegate = "subagent_delegate";
    public const string FollowUp = "subagent_follow_up";
    public const string Close = "subagent_close";
    public const string List = "subagent_list";

    private readonly SubAgentPool _pool;

    public SubAgentTools(SubAgentPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        _pool = pool;
        Declarations = BuildDeclarations();
    }

    public IReadOnlyList<AITool> Declarations { get; }

    public static bool Handles(string name) => name is Delegate or FollowUp or Close or List;

    /// <summary>
    /// Runs one tool. Bad arguments come back as an error result (see <see cref="TapeTools.InvokeAsync"/>);
    /// cancellation propagates, so a cancelled turn kills the working sub-agents and stops.
    /// </summary>
    /// <param name="callId">The tool call's id on the orchestrator's tape, which the sub-agents it starts are tied to.</param>
    public async Task<ToolOutcome> InvokeAsync(string name, ToolArguments args, CancellationToken cancellationToken, string? callId = null)
    {
        switch (name)
        {
            case Delegate:
                {
                    var tasks = args.GetObjectList("tasks");
                    if (tasks.Count == 0)
                    {
                        throw new ArgumentException(
                            "'tasks' is missing or empty. Call it like: {\"tasks\":[{\"name\":\"...\",\"objective\":\"...\"," +
                            "\"context\":\"...\",\"output_contract\":\"...\",\"provider\":\"...\",\"model\":\"...\"}]} -- one object per work item.");
                    }

                    var briefs = tasks.Select(t => new SubAgentBrief
                    {
                        Name = t.GetString("name") ?? "",
                        Objective = t.GetString("objective") ?? "",
                        Context = t.GetString("context") ?? "",
                        OutputContract = t.GetString("output_contract") ?? "",
                        Constraints = t.GetStringList("constraints"),
                        Agent = t.GetString("agent") ?? "",
                        Provider = t.GetString("provider") ?? "",
                        Model = t.GetString("model") ?? "",
                        Tools = t.GetStringList("tools"),
                    }).ToList();
                    var stage = await _pool.DelegateAsync(briefs, cancellationToken, callId).ConfigureAwait(false);
                    return Replies(stage.Replies, stage.Evicted);
                }

            case FollowUp:
                {
                    var requests = args.GetObjectList("requests")
                        .Select(r => (Id: r.RequireString("id"), Message: r.RequireString("message")))
                        .ToList();
                    if (requests.Count == 0)
                    {
                        throw new ArgumentException(
                            "'requests' is missing or empty. Call it like: {\"requests\":[{\"id\":\"sa1\",\"message\":\"...\"}]}.");
                    }

                    var replies = await _pool.FollowUpAsync(requests, cancellationToken, callId).ConfigureAwait(false);
                    return Replies(replies, []);
                }

            case Close:
                {
                    var closed = await _pool.CloseAsync(args.GetStringList("ids")).ConfigureAwait(false);
                    return Json(new { ok = true, closed });
                }

            case List:
                return Json(new
                {
                    max_live = _pool.Options.MaxLive,
                    sub_agents = _pool.List().Select(i => new
                    {
                        id = i.Id,
                        name = i.Name,
                        state = i.State,
                        turns = i.Turns,
                        tape = i.Tape.Length > 0 ? i.Tape : null,
                        agent = i.Agent.Length > 0 ? i.Agent : null,
                        provider = i.Provider.Length > 0 ? i.Provider : null,
                        model = i.Model.Length > 0 ? i.Model : null,
                        tools = i.Tools.Count > 0 ? i.Tools : null,
                    }),
                    grantable_tools = _pool.Options.EffectiveGrantableTools,
                    providers = _pool.Options.EffectiveProviders,
                    external_agents = _pool.RemoteAgents.Count == 0
                        ? null
                        : _pool.RemoteAgents.Select(a => new { name = a.Name, description = a.Description, model = a.ModelHint }),
                });

            default:
                return new ToolOutcome($"error: unknown tool '{name}'", IsError: true);
        }
    }

    /// <summary>
    /// Renders a stage's replies for the orchestrator model as one tagged block per sub-agent, the reply text verbatim
    /// inside. Plain text rather than JSON: replies are often code or multi-line text, which JSON would escape into one
    /// long line that costs more tokens and is harder for the model to read.
    /// </summary>
    /// <remarks>
    /// A reply can't break out of its block: a <c>&lt;result</c> or <c>&lt;/result</c> tag inside it (a sub-agent
    /// quoting markup, or an external agent trying to forge another sub-agent's reply) has its <c>&lt;</c> written as
    /// <c>&amp;lt;</c>; all other text is left verbatim. The name, which the model chose, and the status, which
    /// <see cref="SubAgentStatuses.Normalize"/> already limits to the known values, are each kept to one attribute
    /// on one line.
    /// </remarks>
    internal static ToolOutcome Replies(IReadOnlyList<SubAgentReply> replies, IReadOnlyList<string> evicted)
    {
        var text = new StringBuilder();
        foreach (var reply in replies)
        {
            text.Append("<result id=\"").Append(reply.Id)
                .Append("\" name=\"").Append(AttributeText(reply.Name))
                .Append("\" status=\"").Append(AttributeText(reply.Status)).Append('"');
            if (reply.Truncated)
            {
                text.Append(" truncated=\"true\"");
            }

            text.AppendLine(">")
                .AppendLine(reply.Output.Length == 0 ? "(empty reply)" : ResultTag().Replace(reply.Output.TrimEnd(), "&lt;"))
                .AppendLine("</result>");
        }

        if (evicted.Count > 0)
        {
            text.Append("note: closed idle sub-agent(s) ").Append(string.Join(", ", evicted))
                .AppendLine(" to stay within the limit; they can no longer take follow-ups.");
        }

        // An error result only when nothing succeeded; a partly failed stage is data for the orchestrator to act on.
        return new ToolOutcome(text.ToString().TrimEnd(), IsError: replies.All(r => r.Status == SubAgentStatuses.Error));
    }

    private static string AttributeText(string value) =>
        new([.. value.Select(c => c switch
        {
            '"' => '\'',
            '<' or '>' or '\r' or '\n' or '\t' => ' ',
            _ => c,
        })]);

    /// <summary>The <c>&lt;</c> that opens a <c>&lt;result</c> or <c>&lt;/result</c> tag, in any case.</summary>
    [GeneratedRegex(@"<(?=/?result\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResultTag();

    private static ToolOutcome Json(object value) =>
        new(JsonSerializer.Serialize(value, new JsonSerializerOptions(TapeJson.Options)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        }));

    private List<AITool> BuildDeclarations() =>
    [
        Declare(
            Delegate,
            "Delegate work items to sub-agents. Each task starts a new sub-agent (a separate agent with a fresh, empty " +
            "context that sees ONLY its brief). All tasks in one call run in parallel; the call returns when every one " +
            "has replied. Put independent items in one call; put items that need an earlier result in a later call, " +
            "with that result copied into their context. Each reply contains only what the task's output_contract asks for. " +
            $"At most {_pool.Options.MaxLive} sub-agents may be alive at once (idle ones you have not closed are closed, least " +
            $"recently used first, to make room); replies are capped at {_pool.Options.ReplyMaxChars} characters. " +
            "You choose what each sub-agent runs on: a local sub-agent needs 'provider' (one of " +
            $"{string.Join(", ", _pool.Options.EffectiveProviders)}) and 'model'; it never inherits yours" +
            (_pool.Options.Host.Length > 0 ? $" (you run on {_pool.Options.Host}; another provider works only if its key or server is configured, so when unsure use yours)" : "") + "." +
            ClaudeProviderNote() +
            ToolsNote() +
            ExternalAgentsNote(),
            """
            {"type":"object","properties":{
              "tasks":{"type":"array","items":{"type":"object","properties":{
                "name":{"type":"string","description":"Short label, e.g. \"survey-auth-code\"."},
                "objective":{"type":"string","description":"The one concrete, checkable goal of this work item."},
                "context":{"type":"string","description":"Everything THIS work item needs and nothing more: facts, inputs, decisions, earlier results -- copied in full. It cannot see your conversation. Do not paste the whole user request when the item is only part of it."},
                "output_contract":{"type":"string","description":"Exactly what the reply must contain and its format, e.g. \"a JSON array of {file, issue}\" or \"only the final function in one C# code block\". Ask only for what you will use."},
                "constraints":{"type":"array","items":{"type":"string"},"description":"Rules the work must respect."},
                "agent":{"type":"string","description":"Name of an external agent to send this item to. Leave out for a new local sub-agent."},
                "provider":{"type":"string","description":"The provider a local sub-agent runs on. Required for a local sub-agent; leave out for an external agent."},
                "model":{"type":"string","description":"The model the sub-agent runs on. Required for a local sub-agent and for an external agent that takes a model (the tool description says which); leave out for any other external agent."},
                "tools":{"type":"array","items":{"type":"string"},"description":"Workspace tools a LOCAL sub-agent may use, fixed for its life; omit for none (it can then only reason and reply). Never for an external agent, which has its own tools."}},
               "required":["objective","context","output_contract"]}}},
             "required":["tasks"]}
            """),
        Declare(
            FollowUp,
            "Send follow-up requests to idle sub-agents (they keep their own working context from earlier turns). Use it " +
            "when a reply is incomplete, wrong or off-format, or to ask for a further piece of work that builds on what " +
            "the sub-agent already did. Ask a specific, narrow question; never ask for its notes, transcript or full " +
            "context. All requests in one call run in parallel.",
            """
            {"type":"object","properties":{
              "requests":{"type":"array","items":{"type":"object","properties":{
                "id":{"type":"string","description":"The sub-agent id, e.g. \"sa2\"."},
                "message":{"type":"string","description":"The follow-up request, including the reply format if it differs from the original contract."}},
               "required":["id","message"]}}},
             "required":["requests"]}
            """),
        Declare(
            Close,
            "Terminate sub-agents you need nothing more from. Pass 'ids', or no ids to close every live sub-agent.",
            """
            {"type":"object","properties":{
              "ids":{"type":"array","items":{"type":"string"}}}}
            """),
        Declare(
            List,
            "List sub-agents with their id, name, state (working, idle, failed, closed), number of turns, provider and model, " +
            "plus the providers and external agents a task may use.",
            """{"type":"object","properties":{}}"""),
    ];

    private string ClaudeProviderNote() =>
        _pool.Options.EffectiveProviders.Contains(AgentNames.ClaudeCode, StringComparer.OrdinalIgnoreCase)
            ? $" On provider {AgentNames.ClaudeCode}, 'model' is {ClaudeCodeAgentConnector.ModelHint}; that is still a local " +
              "sub-agent with the workspace tools you grant it, not the external Claude Code agent."
            : "";

    private string ToolsNote() =>
        _pool.Options.EffectiveGrantableTools.Count == 0
            ? ""
            : $" Grant a local sub-agent the workspace tools its item needs in 'tools' ({string.Join(", ", _pool.Options.EffectiveGrantableTools)}): " +
              "it gets those and nothing else, for its whole life. Web work (fetching pages, searching the web) belongs to an external agent such as Claude Code, not to local sub-agents.";

    private string ExternalAgentsNote() =>
        _pool.RemoteAgents.Count == 0
            ? ""
            : " External agents you may name in a task's 'agent': " +
              string.Join("; ", _pool.RemoteAgents.Select(a =>
                  (a.Description.Length > 0 ? $"{a.Name} ({a.Description})" : a.Name) +
                  (a.ModelHint is { } hint ? $" -- name its 'model' ({hint}), no 'provider'" : " -- no 'provider' or 'model'"))) + ".";

    private static AIFunctionDeclaration Declare(string name, string description, string schema) =>
        AIFunctionFactory.CreateDeclaration(name, description, JsonDocument.Parse(schema).RootElement.Clone());
}