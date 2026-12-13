using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using RedStar.Agent.Tools;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>
/// A deterministic "model" for <see cref="FakeModelServer"/> that plays both roles of an orchestration, told apart by
/// the instructions each RedStar process sends: the orchestrator plans from the user's prompt and acts on its
/// sub-agents' replies; a sub-agent does arithmetic on the numbers in its own brief.
/// </summary>
/// <remarks>
/// <para><b>Orchestrator.</b> It reads only the current turn (after the last user message) and walks this plan:
/// one parallel <c>subagent_delegate</c> stage with a task per <c>sum A and B</c> in the prompt; a
/// <c>subagent_follow_up</c> for <c>ask saN|the first for the product</c>; a second, serial stage when the prompt
/// says <c>then total</c>, whose brief carries every earlier result; <c>subagent_close</c> for <c>then close</c>; and
/// a final answer built only from the <c>&lt;result&gt;</c> blocks it got back. So every number in the answer has
/// been through a sub-agent process.</para>
/// <para><b>Sub-agent.</b> Each turn first calls <c>tape_info</c> (a real tool on its own tape), then replies with the
/// sum of the numbers in its brief, or their product when the latest message asks for it. A follow-up carries no
/// numbers, so a right product proves the worker kept its earlier context. Numbers <c>hang</c> never answer.</para>
/// </remarks>
internal sealed partial class ArithmeticScript
{
    /// <summary>Called on each sub-agent turn's first model call, before it answers (tests use it as a barrier).</summary>
    public Func<ModelRequest, Task>? OnSubAgentTurn { get; init; }

    public Task<ModelAnswer> AnswerAsync(ModelRequest request) =>
        request.Instructions.Contains("You are the ORCHESTRATOR", StringComparison.Ordinal) ? Task.FromResult(Orchestrate(request))
        : request.Instructions.Contains("You are a SUB-AGENT", StringComparison.Ordinal) ? WorkAsync(request)
        : Task.FromResult(ModelAnswer.Say("UNEXPECTED: no orchestrator or sub-agent instructions"));

    /// <summary>A <c>&lt;result&gt;</c> block of a sub-agent tool result.</summary>
    public sealed record Result(string Id, string Name, string Status, string Output);

    public static IReadOnlyList<Result> ParseResults(string toolOutput) =>
        [.. ResultBlock().Matches(Unquote(toolOutput)).Select(m => new Result(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value.Trim()))];

    private static ModelAnswer Orchestrate(ModelRequest request)
    {
        var lastUser = LastIndex(request.Messages, "user");
        var prompt = request.Messages[lastUser].Text;
        var turn = request.Messages.Skip(lastUser + 1).Where(m => m.Role == "tool")
            .Select(m => (Tool: request.ToolNameOf(m), Output: m.Text)).ToList();
        var stages = turn.Where(t => t.Tool == SubAgentTools.Delegate).Select(t => ParseResults(t.Output)).ToList();
        var followUps = turn.Where(t => t.Tool == SubAgentTools.FollowUp).SelectMany(t => ParseResults(t.Output)).ToList();
        var closed = turn.Any(t => t.Tool == SubAgentTools.Close);

        var sums = SumRequest().Matches(prompt).Select(m => (A: m.Groups[1].Value, B: m.Groups[2].Value)).ToList();
        var ask = AskRequest().Match(prompt);
        var wantsTotal = prompt.Contains("then total", StringComparison.OrdinalIgnoreCase);
        var wantsClose = prompt.Contains("then close", StringComparison.OrdinalIgnoreCase);

        if (sums.Count > 0 && stages.Count == 0)
        {
            return ModelAnswer.Call(SubAgentTools.Delegate, new
            {
                tasks = sums.Select((s, i) => Brief($"sum-{i + 1}", $"{s.A}, {s.B}")).ToArray(),
            });
        }

        if (ask.Success && followUps.Count == 0)
        {
            var id = ask.Groups[1].Value.StartsWith("sa", StringComparison.Ordinal) ? ask.Groups[1].Value : stages.FirstOrDefault()?.FirstOrDefault()?.Id;
            if (id is null)
            {
                return ModelAnswer.Say("UNEXPECTED: nothing to follow up");
            }

            return ModelAnswer.Call(SubAgentTools.FollowUp, new { requests = new[] { new { id, message = "Reply with the product of your numbers instead." } } });
        }

        var firstStage = stages.FirstOrDefault() ?? [];
        if (wantsTotal && sums.Count > 0 && stages.Count == 1)
        {
            var values = firstStage.Concat(followUps).Select(r => r.Output);
            return ModelAnswer.Call(SubAgentTools.Delegate, new { tasks = new[] { Brief("total", string.Join(", ", values)) } });
        }

        if (wantsClose && !closed)
        {
            return ModelAnswer.Call(SubAgentTools.Close, new { });
        }

        var failed = stages.SelectMany(s => s).Concat(followUps).Where(r => r.Status != "ok").ToList();
        if (failed.Count > 0)
        {
            return ModelAnswer.Say("Failed: " + string.Join("; ", failed.Select(r => $"{r.Id} {r.Status}: {r.Output}")));
        }

        return wantsTotal && stages.Count > 1
            ? ModelAnswer.Say($"The total is {stages[1].Single().Output}.")
            : ModelAnswer.Say("Results: " + string.Join(", ", firstStage.Concat(followUps).Select(r => $"{r.Id}={r.Output}")) + ".");
    }

    private async Task<ModelAnswer> WorkAsync(ModelRequest request)
    {
        var lastUser = LastIndex(request.Messages, "user");
        var brief = request.Messages.FirstOrDefault(m => m.Role == "user" && m.Text.Contains("## Context", StringComparison.Ordinal))?.Text ?? "";
        var numbers = NumbersLine().Match(brief).Groups[1].Value;
        if (numbers.Contains("hang", StringComparison.Ordinal))
        {
            await Task.Delay(Timeout.Infinite, request.Aborted);
        }

        if (!request.Messages.Skip(lastUser + 1).Any(m => m.Role == "tool"))
        {
            if (OnSubAgentTurn is { } hook)
            {
                await hook(request);
            }

            return ModelAnswer.Call(TapeTools.Info, new { });
        }

        var values = numbers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(n => long.Parse(n, CultureInfo.InvariantCulture)).ToList();
        if (values.Count == 0)
        {
            return ModelAnswer.Say("UNEXPECTED: no numbers in the brief");
        }

        var product = request.Messages[lastUser].Text.Contains("product", StringComparison.OrdinalIgnoreCase);
        var answer = product ? values.Aggregate(1L, (a, b) => a * b) : values.Sum();
        return ModelAnswer.Say(answer.ToString(CultureInfo.InvariantCulture));
    }

    private static object Brief(string name, string numbers) => new
    {
        name,
        objective = "Add the numbers.",
        context = "numbers: " + numbers,
        output_contract = "Only the result, as a number.",
        provider = "Kilo", // the orchestrator always names what each sub-agent runs on
        model = FakeModelServer.ModelId,
    };

    private static int LastIndex(IReadOnlyList<ModelMessage> messages, string role)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == role)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"No {role} message in the request.");
    }

    /// <summary>A tool result may arrive as a JSON string; the blocks are inside it.</summary>
    private static string Unquote(string text) =>
        text.StartsWith('"') ? JsonSerializer.Deserialize<string>(text) ?? text : text;

    [GeneratedRegex(@"<result id=""(sa\d+)"" name=""([^""]*)"" status=""([a-z_]+)""[^>]*>\r?\n(.*?)\r?\n</result>", RegexOptions.Singleline)]
    private static partial Regex ResultBlock();

    [GeneratedRegex(@"sum (\d+) and (\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SumRequest();

    [GeneratedRegex(@"ask (sa\d+|the first) for the product", RegexOptions.IgnoreCase)]
    private static partial Regex AskRequest();

    [GeneratedRegex(@"numbers:\s*([^\r\n]+)")]
    private static partial Regex NumbersLine();
}
