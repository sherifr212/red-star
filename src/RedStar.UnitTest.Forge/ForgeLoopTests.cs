using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Forge.Journal;
using RedStar.Forge.Policy;
using RedStar.Forge.Runtime;
using RedStar.Forge.Tools;
using RedStar.UnitTest.Forge.Fakes;

namespace RedStar.UnitTest.Forge;

public sealed class ForgeLoopTests
{
    private static ForgeLoop Build(
        ScriptedChatClient client, TempWorkspace ws, PermissionMode mode, IApprovalGate? gate = null,
        IForgeJournal? journal = null, int maxSteps = 10)
    {
        var agent = client.AsAIAgent(new ChatClientAgentOptions { ChatOptions = new ChatOptions { Instructions = "test" } });
        var toolbox = ForgeToolbox.CreateDefault(ws.Root, new ToolLimits(), ShellSpec.Detect());
        return new ForgeLoop(agent, toolbox, mode, gate ?? FixedApprovalGate.DenyAll, journal ?? NullJournal.Instance, maxSteps);
    }

    [Fact]
    public async Task PlainAnswer_EndsTheRun_AndOffersEveryToolAsADeclaration()
    {
        using var ws = new TempWorkspace();
        var client = new ScriptedChatClient(ScriptedChatClient.Text("done"));
        var loop = Build(client, ws, PermissionMode.Ask);

        var result = await loop.RunAsync("hi");

        Assert.Equal("done", result.FinalText);
        Assert.Equal(1, result.Steps);
        var tools = client.Options[0]!.Tools!;
        Assert.Contains(tools, t => t.Name == "edit_file");
        Assert.All(tools, t => Assert.IsNotAssignableFrom<AIFunction>(t));
    }

    [Fact]
    public async Task ReadTool_RunsWithoutAsking_AndTheResultIsSentBack()
    {
        using var ws = new TempWorkspace();
        ws.Write("notes.txt", "the answer is 42");
        var gate = new FixedApprovalGate(ApprovalAnswer.Deny);
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "read_file", new() { ["path"] = "notes.txt" }),
            ScriptedChatClient.Text("42"));
        var loop = Build(client, ws, PermissionMode.Ask, gate);

        var result = await loop.RunAsync("what is the answer?");

        Assert.Equal("42", result.FinalText);
        Assert.Empty(gate.Requests);
        var toolMessage = client.Calls[1].Last();
        Assert.Equal(ChatRole.Tool, toolMessage.Role);
        var functionResult = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        Assert.Equal("c1", functionResult.CallId);
        Assert.Contains("the answer is 42", functionResult.Result?.ToString());
    }

    [Fact]
    public async Task WriteInAskMode_DeniedByUser_IsRefusedAndFileUntouched()
    {
        using var ws = new TempWorkspace();
        var gate = new FixedApprovalGate(ApprovalAnswer.Deny);
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "write_file", new() { ["path"] = "x.txt", ["content"] = "hi" }),
            ScriptedChatClient.Text("ok, not writing"));
        var loop = Build(client, ws, PermissionMode.Ask, gate);

        await loop.RunAsync("write x");

        var request = Assert.Single(gate.Requests);
        Assert.Equal("write_file", request.ToolName);
        Assert.False(File.Exists(Path.Combine(ws.Path, "x.txt")));
        var result = Assert.IsType<FunctionResultContent>(client.Calls[1].Last().Contents.Single());
        Assert.Contains("refused by the permission policy", result.Result?.ToString());
    }

    [Fact]
    public async Task ReadOnlyMode_DeniesWritesWithoutAsking()
    {
        using var ws = new TempWorkspace();
        var gate = new FixedApprovalGate(ApprovalAnswer.Allow);
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "run_command", new() { ["command"] = "echo hi" }),
            ScriptedChatClient.Text("can't"));
        var loop = Build(client, ws, PermissionMode.ReadOnly, gate);

        await loop.RunAsync("run it");

        Assert.Empty(gate.Requests);
    }

    [Fact]
    public async Task AllowForSession_IsRemembered_UntilReset()
    {
        using var ws = new TempWorkspace();
        var gate = new FixedApprovalGate(ApprovalAnswer.AllowToolForSession);
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "write_file", new() { ["path"] = "a.txt", ["content"] = "1" }),
            ScriptedChatClient.Call("c2", "write_file", new() { ["path"] = "b.txt", ["content"] = "2" }),
            ScriptedChatClient.Text("wrote both"));
        var loop = Build(client, ws, PermissionMode.Ask, gate);

        await loop.RunAsync("write two files");

        Assert.Single(gate.Requests);
        Assert.Equal("2", ws.Read("b.txt"));
        Assert.Contains("write_file", loop.SessionAllowedTools);

        loop.Reset();
        Assert.Empty(loop.SessionAllowedTools);
        Assert.Empty(loop.Conversation);
    }

    [Fact]
    public async Task UnknownTool_And_BadArguments_BecomeErrorResults_NotCrashes()
    {
        using var ws = new TempWorkspace();
        var client = new ScriptedChatClient(
            [new FunctionCallContent("c1", "teleport", new Dictionary<string, object?>()),
             new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["path"] = "../../etc/passwd" })],
            ScriptedChatClient.Text("sorry"));
        var loop = Build(client, ws, PermissionMode.Auto);

        var result = await loop.RunAsync("do odd things");

        Assert.Equal("sorry", result.FinalText);
        var results = client.Calls[1].Last().Contents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(["c1", "c2"], results.Select(r => r.CallId));
        Assert.Contains("unknown tool", results[0].Result?.ToString());
        Assert.Contains("outside the workspace", results[1].Result?.ToString());
    }

    [Fact]
    public async Task StepLimit_StopsTheRun()
    {
        using var ws = new TempWorkspace();
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "list_dir", new()),
            ScriptedChatClient.Call("c2", "list_dir", new()));
        var loop = Build(client, ws, PermissionMode.Ask, maxSteps: 2);

        var result = await loop.RunAsync("loop forever");

        Assert.True(result.HitStepLimit);
        Assert.Equal(2, result.Steps);
    }

    [Fact]
    public async Task CancelledApproval_StillPairsEveryCallWithAResult()
    {
        using var ws = new TempWorkspace();
        using var cts = new CancellationTokenSource();
        var gate = new CancellingGate(cts);
        var client = new ScriptedChatClient(
            [new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["path"] = "a", ["content"] = "1" }),
             new FunctionCallContent("c2", "list_dir", new Dictionary<string, object?>())]);
        var loop = Build(client, ws, PermissionMode.Ask, gate);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync("go", cancellationToken: cts.Token));

        var last = loop.Conversation[^1];
        Assert.Equal(ChatRole.Tool, last.Role);
        Assert.Equal(["c1", "c2"], last.Contents.OfType<FunctionResultContent>().Select(r => r.CallId));
    }

    [Fact]
    public async Task Journal_RecordsTheWholeTurn()
    {
        using var ws = new TempWorkspace();
        var journal = new InMemoryJournal();
        var client = new ScriptedChatClient(
            ScriptedChatClient.Call("c1", "list_dir", new()),
            ScriptedChatClient.Text("listed"));
        var loop = Build(client, ws, PermissionMode.Ask, journal: journal);

        await loop.RunAsync("list");

        Assert.Equal(
            [JournalKinds.User, JournalKinds.Assistant, JournalKinds.ToolCall, JournalKinds.ToolDecision, JournalKinds.ToolResult, JournalKinds.Assistant],
            journal.Events.Select(e => e.Kind));
        Assert.Equal(true, journal.Events.Single(e => e.Kind == JournalKinds.ToolDecision).Data["allowed"]);
    }

    [Fact]
    public async Task JsonlJournal_WritesOneLinePerEvent()
    {
        using var ws = new TempWorkspace();
        var journal = new JsonlJournal(Path.Combine(ws.Path, "journal"), "s1");

        await journal.AppendAsync(JournalKinds.User, new Dictionary<string, object?> { ["text"] = "hi" });
        await journal.AppendAsync(JournalKinds.Assistant, new Dictionary<string, object?> { ["text"] = "yo" });

        var lines = await File.ReadAllLinesAsync(journal.FilePath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"kind\":\"user\"", lines[0]);
        Assert.Contains("\"seq\":1", lines[1]);
    }

    private sealed class CancellingGate(CancellationTokenSource cts) : IApprovalGate
    {
        public Task<ApprovalAnswer> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ApprovalAnswer.Allow);
        }
    }
}