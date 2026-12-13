using RedStar.Forge.Tools;
using RedStar.UnitTest.Forge.Fakes;

namespace RedStar.UnitTest.Forge;

public sealed class ToolTests
{
    private static readonly ToolLimits Limits = new(MaxOutputChars: 4000, MaxReadLines: 50, CommandTimeoutSeconds: 30);

    private static ToolArguments Args(params (string Key, object? Value)[] pairs) =>
        new(pairs.ToDictionary(p => p.Key, p => p.Value));

    [Fact]
    public async Task ReadFile_NumbersLines_AndPages()
    {
        using var ws = new TempWorkspace();
        ws.Write("a.txt", string.Join('\n', Enumerable.Range(1, 10).Select(i => $"line {i}")));
        var tool = new ReadFileTool(ws.Root, Limits);

        var outcome = await tool.InvokeAsync(Args(("path", "a.txt"), ("offset", 3), ("limit", 2)), default);

        Assert.False(outcome.IsError);
        Assert.Contains("3\tline 3", outcome.Output);
        Assert.Contains("4\tline 4", outcome.Output);
        Assert.DoesNotContain("line 5\n", outcome.Output);
        Assert.Contains("continue with offset=5", outcome.Output);
    }

    [Fact]
    public async Task ReadFile_Missing_IsAnErrorOutcome()
    {
        using var ws = new TempWorkspace();

        var outcome = await new ReadFileTool(ws.Root, Limits).InvokeAsync(Args(("path", "nope.txt")), default);

        Assert.True(outcome.IsError);
        Assert.Contains("not found", outcome.Output);
    }

    [Fact]
    public async Task WriteFile_CreatesParents_ThenOverwrites()
    {
        using var ws = new TempWorkspace();
        var tool = new WriteFileTool(ws.Root);

        var created = await tool.InvokeAsync(Args(("path", "deep/dir/f.txt"), ("content", "one")), default);
        var overwritten = await tool.InvokeAsync(Args(("path", "deep/dir/f.txt"), ("content", "two")), default);

        Assert.StartsWith("created deep/dir/f.txt", created.Output);
        Assert.StartsWith("overwrote deep/dir/f.txt", overwritten.Output);
        Assert.Equal("two", ws.Read("deep/dir/f.txt"));
    }

    [Fact]
    public async Task WriteFile_OutsideWorkspace_Throws()
    {
        using var ws = new TempWorkspace();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new WriteFileTool(ws.Root).InvokeAsync(Args(("path", "../escape.txt"), ("content", "x")), default));
    }

    [Fact]
    public async Task EditFile_ReplacesAUniqueMatch()
    {
        using var ws = new TempWorkspace();
        ws.Write("p.cs", "int a = 1;\nint b = 2;\n");

        var outcome = await new EditFileTool(ws.Root).InvokeAsync(
            Args(("path", "p.cs"), ("old_string", "int b = 2;"), ("new_string", "int b = 3;")), default);

        Assert.False(outcome.IsError);
        Assert.Equal("int a = 1;\nint b = 3;\n", ws.Read("p.cs"));
    }

    [Fact]
    public async Task EditFile_AmbiguousMatch_IsRefusedUnlessReplaceAll()
    {
        using var ws = new TempWorkspace();
        ws.Write("p.cs", "x x x");
        var tool = new EditFileTool(ws.Root);

        var refused = await tool.InvokeAsync(Args(("path", "p.cs"), ("old_string", "x"), ("new_string", "y")), default);
        Assert.True(refused.IsError);
        Assert.Contains("3 times", refused.Output);
        Assert.Equal("x x x", ws.Read("p.cs"));

        var all = await tool.InvokeAsync(Args(("path", "p.cs"), ("old_string", "x"), ("new_string", "y"), ("replace_all", true)), default);
        Assert.False(all.IsError);
        Assert.Equal("y y y", ws.Read("p.cs"));
    }

    [Fact]
    public async Task EditFile_NoMatch_LeavesFileUnchanged()
    {
        using var ws = new TempWorkspace();
        ws.Write("p.cs", "hello");

        var outcome = await new EditFileTool(ws.Root).InvokeAsync(
            Args(("path", "p.cs"), ("old_string", "bye"), ("new_string", "x")), default);

        Assert.True(outcome.IsError);
        Assert.Equal("hello", ws.Read("p.cs"));
    }

    [Fact]
    public async Task ListDir_ShowsDirectoriesFirst()
    {
        using var ws = new TempWorkspace();
        ws.Write("b.txt", "1");
        ws.Write("a/inner.txt", "1");

        var outcome = await new ListDirTool(ws.Root, Limits).InvokeAsync(Args(), default);

        var lines = outcome.Output.Split('\n');
        Assert.Equal("a/", lines[0]);
        Assert.StartsWith("b.txt", lines[1]);
    }

    [Fact]
    public async Task Glob_SkipsIgnoredDirectories()
    {
        using var ws = new TempWorkspace();
        ws.Write("src/A.cs", "");
        ws.Write("src/obj/Gen.cs", "");
        ws.Write("src/B.txt", "");

        var outcome = await new GlobTool(ws.Root, Limits).InvokeAsync(Args(("pattern", "**/*.cs")), default);

        Assert.Equal("src/A.cs", outcome.Output);
    }

    [Fact]
    public async Task Grep_ReportsPathAndLine_AndSkipsBinaries()
    {
        using var ws = new TempWorkspace();
        ws.Write("src/A.cs", "class A\n{\n    // TODO: fix\n}\n");
        ws.Write("data.bin", "TODO\0binary");

        var outcome = await new GrepTool(ws.Root, Limits).InvokeAsync(Args(("pattern", "todo"), ("ignore_case", true)), default);

        Assert.Equal("src/A.cs:3: // TODO: fix", outcome.Output.Trim());
    }

    [Fact]
    public async Task Grep_InvalidRegex_IsAnErrorOutcome()
    {
        using var ws = new TempWorkspace();

        var outcome = await new GrepTool(ws.Root, Limits).InvokeAsync(Args(("pattern", "([")), default);

        Assert.True(outcome.IsError);
    }

    [Fact]
    public async Task RunCommand_ReturnsExitCodeAndOutput_InTheWorkspace()
    {
        using var ws = new TempWorkspace();
        ws.Write("marker.txt", "here");
        var command = OperatingSystem.IsWindows() ? "type marker.txt" : "cat marker.txt";

        var outcome = await new RunCommandTool(ws.Root, Limits, ShellSpec.Detect()).InvokeAsync(Args(("command", command)), default);

        Assert.False(outcome.IsError);
        Assert.StartsWith("exit code 0", outcome.Output);
        Assert.Contains("here", outcome.Output);
    }

    [Fact]
    public async Task RunCommand_NonZeroExit_IsAnError()
    {
        using var ws = new TempWorkspace();

        var outcome = await new RunCommandTool(ws.Root, Limits, ShellSpec.Detect()).InvokeAsync(Args(("command", "exit 3")), default);

        Assert.True(outcome.IsError);
        Assert.StartsWith("exit code 3", outcome.Output);
    }

    [Fact]
    public async Task RunCommand_Timeout_KillsTheProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // 'sleep' isn't a cmd.exe builtin; the timeout path is platform-independent.
        }

        using var ws = new TempWorkspace();

        var outcome = await new RunCommandTool(ws.Root, Limits, ShellSpec.Detect())
            .InvokeAsync(Args(("command", "sleep 30"), ("timeout_seconds", 1)), default);

        Assert.True(outcome.IsError);
        Assert.Contains("timed out", outcome.Output);
    }

    [Fact]
    public void OutputLimiter_KeepsHeadAndTail()
    {
        var text = new string('a', 100) + new string('z', 100);

        var limited = OutputLimiter.Limit(text, 60);

        Assert.StartsWith("aaaa", limited);
        Assert.EndsWith("zzzz", limited);
        Assert.Contains("characters omitted", limited);
    }

    [Fact]
    public void Toolbox_DeclaresEveryTool_WithUniqueNames()
    {
        using var ws = new TempWorkspace();
        var toolbox = ForgeToolbox.CreateDefault(ws.Root, Limits, ShellSpec.Detect());

        Assert.Equal(
            ["read_file", "list_dir", "glob", "grep", "write_file", "edit_file", "run_command"],
            toolbox.Declarations.Select(d => d.Name));
        Assert.NotNull(toolbox.Find("grep"));
        Assert.Null(toolbox.Find("nope"));
    }
}