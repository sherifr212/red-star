using System.Diagnostics;

using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

namespace RedStar.UnitTest.Agent;

/// <summary>The workspace tools, through <see cref="TapeTools"/> as the runner calls them, on a real temporary folder.</summary>
[Trait(TestCategories.Name, TestCategories.Tools)]
public sealed class WorkspaceToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redstar-ws-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "redstar-out-" + Guid.NewGuid().ToString("N"));

    public WorkspaceToolsTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _outside })
        {
            try
            {
                // A junction is removed as a link (its target survives), then the rest.
                foreach (var link in Directory.EnumerateDirectories(directory).Where(d => new DirectoryInfo(d).LinkTarget is not null))
                {
                    Directory.Delete(link);
                }

                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private TapeTools Tools(params string[] granted) =>
        new(new TapeSession(new InMemoryTapeStore(), "s"), allowCrossSession: false,
            workspace: new WorkspaceTools(new Workspace(_root), granted.Length == 0 ? WorkspaceTools.All : granted, new WorkspaceToolOptions { ShellTimeoutSeconds = 30 }));

    private static Task<ToolOutcome> Call(TapeTools tools, string name, Dictionary<string, object?> args, List<string>? progress = null) =>
        tools.InvokeAsync(name, args, CancellationToken.None, new ToolInvocation("c1", progress is null ? null : text => { lock (progress) { progress.Add(text); } }));

    [Fact]
    public void Declarations_OfferOnlyTheGrantedTools()
    {
        var tools = Tools(WorkspaceTools.Read, WorkspaceTools.List);

        var names = tools.Declarations.Select(d => d.Name).ToList();

        Assert.Contains(WorkspaceTools.Read, names);
        Assert.Contains(WorkspaceTools.List, names);
        Assert.DoesNotContain(WorkspaceTools.Write, names);
        Assert.DoesNotContain(WorkspaceTools.Shell, names);
    }

    [Fact]
    public async Task UngrantedTool_IsUnknown_EvenWhenTheModelCallsIt()
    {
        var outcome = await Call(Tools(WorkspaceTools.Read), WorkspaceTools.Write, new() { ["path"] = "x.txt", ["content"] = "x" });

        Assert.True(outcome.IsError);
        Assert.False(File.Exists(Path.Combine(_root, "x.txt")));
    }

    [Fact]
    public void Normalize_RefusesUnknownAndUngrantableTools_AndCanonicalizesCase()
    {
        Assert.Equal([WorkspaceTools.Read, WorkspaceTools.Shell], WorkspaceTools.Normalize(["FS_READ", "shell_run", "fs_read"]));
        Assert.Throws<ArgumentException>(() => WorkspaceTools.Normalize(["web_fetch"]));
        Assert.Throws<ArgumentException>(() => WorkspaceTools.Normalize([WorkspaceTools.Shell], [WorkspaceTools.Read]));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    public async Task PathsOutsideTheWorkspace_AreRefused(string path)
    {
        var outcome = await Call(Tools(), WorkspaceTools.Write, new() { ["path"] = path, ["content"] = "x" });

        Assert.True(outcome.IsError);
        Assert.Contains("outside the workspace", outcome.Output);
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_root, path))));
    }

    [Fact]
    public async Task AbsolutePathOutsideTheWorkspace_IsRefused_ForReadingToo()
    {
        var secret = Path.Combine(_outside, "secret.txt");
        await File.WriteAllTextAsync(secret, "do not read");

        var outcome = await Call(Tools(), WorkspaceTools.Read, new() { ["path"] = secret });

        Assert.True(outcome.IsError);
        Assert.DoesNotContain("do not read", outcome.Output);
    }

    [Fact]
    public async Task ALinkToOutside_IsNeverFollowed()
    {
        await File.WriteAllTextAsync(Path.Combine(_outside, "secret.txt"), "do not read");
        var link = Path.Combine(_root, "linked");
        if (!TryCreateDirectoryLink(link, _outside))
        {
            return; // no way to make a link here; nothing to check
        }

        var read = await Call(Tools(), WorkspaceTools.Read, new() { ["path"] = "linked/secret.txt" });
        var write = await Call(Tools(), WorkspaceTools.Write, new() { ["path"] = "linked/new.txt", ["content"] = "x" });

        Assert.True(read.IsError);
        Assert.DoesNotContain("do not read", read.Output);
        Assert.True(write.IsError);
        Assert.False(File.Exists(Path.Combine(_outside, "new.txt")));
    }

    [Fact]
    public async Task GitFolder_CanBeReadButNotChanged()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".git", "HEAD"), "ref: refs/heads/main\n");
        var tools = Tools();

        var read = await Call(tools, WorkspaceTools.Read, new() { ["path"] = ".git/HEAD" });
        var write = await Call(tools, WorkspaceTools.Write, new() { ["path"] = ".git/HEAD", ["content"] = "x", ["overwrite"] = true });

        Assert.False(read.IsError);
        Assert.True(write.IsError);
        Assert.Equal("ref: refs/heads/main\n", await File.ReadAllTextAsync(Path.Combine(_root, ".git", "HEAD")));
    }

    [Fact]
    public async Task Write_CreatesFiles_ButReplacesOneOnlyWhenAskedAfterReadingIt()
    {
        var tools = Tools();

        Assert.False((await Call(tools, WorkspaceTools.Write, new() { ["path"] = "dir/a.txt", ["content"] = "one" })).IsError);
        var again = await Call(tools, WorkspaceTools.Write, new() { ["path"] = "dir/a.txt", ["content"] = "two" });
        Assert.True(again.IsError);

        var unread = await Call(Tools(), WorkspaceTools.Write, new() { ["path"] = "dir/a.txt", ["content"] = "two", ["overwrite"] = true });
        Assert.True(unread.IsError);

        await Call(tools, WorkspaceTools.Read, new() { ["path"] = "dir/a.txt" });
        Assert.False((await Call(tools, WorkspaceTools.Write, new() { ["path"] = "dir/a.txt", ["content"] = "two", ["overwrite"] = true })).IsError);
        Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(_root, "dir", "a.txt")));
    }

    [Fact]
    public async Task Edit_ReplacesOneExactMatch_AndRefusesAFileChangedSinceItWasRead()
    {
        var file = Path.Combine(_root, "code.txt");
        await File.WriteAllTextAsync(file, "alpha\nbeta\nalpha\n");
        var tools = Tools();
        await Call(tools, WorkspaceTools.Read, new() { ["path"] = "code.txt" });

        var ambiguous = await Call(tools, WorkspaceTools.Edit, new() { ["path"] = "code.txt", ["old_text"] = "alpha", ["new_text"] = "gamma" });
        Assert.True(ambiguous.IsError);

        var edited = await Call(tools, WorkspaceTools.Edit, new() { ["path"] = "code.txt", ["old_text"] = "beta", ["new_text"] = "BETA" });
        Assert.False(edited.IsError, edited.Output);
        Assert.Equal("alpha\nBETA\nalpha\n", (await File.ReadAllTextAsync(file)).Replace("\r\n", "\n"));

        await File.WriteAllTextAsync(file, "changed elsewhere\n");
        var stale = await Call(tools, WorkspaceTools.Edit, new() { ["path"] = "code.txt", ["old_text"] = "changed", ["new_text"] = "x" });
        Assert.True(stale.IsError);
        Assert.Equal("changed elsewhere\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Read_NumbersLines_AndListAndSearchFindFiles()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "notes.md"), "first\nneedle here\nlast\n");
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "main.cs"), "// needle too\n");
        var tools = Tools();

        var read = await Call(tools, WorkspaceTools.Read, new() { ["path"] = "notes.md", ["offset"] = 2, ["limit"] = 1 });
        var list = await Call(tools, WorkspaceTools.List, new() { ["recursive"] = true });
        var search = await Call(tools, WorkspaceTools.Search, new() { ["pattern"] = "needle" });

        Assert.Contains("2\tneedle here", read.Output);
        Assert.DoesNotContain("first", read.Output);
        Assert.Contains("src/main.cs", list.Output);
        Assert.Contains("notes.md", search.Output);
        Assert.Contains("src/main.cs", search.Output);
    }

    [Fact]
    public async Task Shell_RunsInTheWorkspace_StreamsItsOutput_AndFailsOnANonZeroExit()
    {
        var tools = Tools(WorkspaceTools.Shell);
        var progress = new List<string>();

        var ok = await Call(tools, WorkspaceTools.Shell, new() { ["command"] = "echo streamed-line" }, progress);
        var failed = await Call(tools, WorkspaceTools.Shell, new() { ["command"] = "exit 3" });

        Assert.False(ok.IsError, ok.Output);
        Assert.Contains("streamed-line", ok.Output);
        Assert.Contains(progress, line => line.Contains("streamed-line", StringComparison.Ordinal));
        Assert.True(failed.IsError);
    }

    [Fact]
    public async Task Shell_DoesNotSeeRedStarSettings()
    {
        Environment.SetEnvironmentVariable("RedStar__Agents__Kilo__ApiKey", "should-not-leak");
        try
        {
            var command = OperatingSystem.IsWindows() ? "echo \"[$env:RedStar__Agents__Kilo__ApiKey]\"" : "echo \"[$RedStar__Agents__Kilo__ApiKey]\"";
            var outcome = await Call(Tools(WorkspaceTools.Shell), WorkspaceTools.Shell, new() { ["command"] = command });

            Assert.DoesNotContain("should-not-leak", outcome.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RedStar__Agents__Kilo__ApiKey", null);
        }
    }

    [Theory]
    [InlineData("IBM_BOB_API_KEY", false)]                    // Bob's default: hidden even with no options
    [InlineData("REDSTAR_TEST_CUSTOM_BOB_KEY_VAR", true)]     // a renamed one: hidden once the options name it
    public async Task Shell_DoesNotSeeIBMBobsKeyVariable(string variable, bool named)
    {
        // The value is a fake set only in this test process; the real machine-level variable is never read.
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "bob-should-not-leak");
        try
        {
            var options = new WorkspaceToolOptions { ShellTimeoutSeconds = 30 };
            if (named)
            {
                options.HiddenEnvironmentVariables.Add(variable);
            }

            var command = OperatingSystem.IsWindows() ? $"echo \"[$env:{variable}]\"" : $"echo \"[${variable}]\"";
            var tools = new WorkspaceTools(new Workspace(_root), [WorkspaceTools.Shell], options);
            var outcome = await Call(
                new TapeTools(new TapeSession(new InMemoryTapeStore(), "s"), allowCrossSession: false, workspace: tools),
                WorkspaceTools.Shell, new() { ["command"] = command });

            Assert.False(outcome.IsError);
            Assert.DoesNotContain("bob-should-not-leak", outcome.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    /// <summary>
    /// A provider key can sit in a variable of any name: the user's KILO_PAT_KEY was copied into
    /// RedStar__Agents__Kilo__ApiKey, and only the RedStar__ copy was stripped, so shell_run could still print the
    /// key. Any variable holding a resolved key value is now removed; short values never match.
    /// </summary>
    [Fact]
    public void ShellStartInfo_RemovesAnyVariableHoldingAHiddenKeyValue_WhateverItsName()
    {
        const string keyHolder = "ZZ_TEST_X_PAT_HOLDER"; // not REDSTAR_*: those are stripped by name anyway
        const string shortHolder = "ZZ_TEST_SHORT_VALUE";
        const string unrelated = "ZZ_TEST_UNRELATED";
        var originals = new[] { keyHolder, shortHolder, unrelated }.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable(keyHolder, " kilo-pat-should-not-leak ");
        Environment.SetEnvironmentVariable(shortHolder, "true");
        Environment.SetEnvironmentVariable(unrelated, "keep-me-please");
        try
        {
            var startInfo = WorkspaceTools.ShellStartInfo(
                "", "echo hi", _root, hiddenVariables: null, hiddenValues: ["kilo-pat-should-not-leak", "true"]);

            Assert.False(startInfo.Environment.ContainsKey(keyHolder));
            Assert.Equal("true", startInfo.Environment[shortHolder]);
            Assert.Equal("keep-me-please", startInfo.Environment[unrelated]);
        }
        finally
        {
            foreach (var (name, value) in originals)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public async Task Shell_DoesNotSeeAKeyCopiedFromAnotherVariable()
    {
        // The value is a fake set only in this test process; no real key variable is read.
        const string variable = "ZZ_TEST_KILO_PAT_KEY";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "kilo-pat-should-not-leak");
        try
        {
            var options = new WorkspaceToolOptions { ShellTimeoutSeconds = 30 };
            options.HiddenEnvironmentValues.Add("kilo-pat-should-not-leak");

            var command = OperatingSystem.IsWindows() ? $"echo \"[$env:{variable}]\"" : $"echo \"[${variable}]\"";
            var tools = new WorkspaceTools(new Workspace(_root), [WorkspaceTools.Shell], options);
            var outcome = await Call(
                new TapeTools(new TapeSession(new InMemoryTapeStore(), "s"), allowCrossSession: false, workspace: tools),
                WorkspaceTools.Shell, new() { ["command"] = command });

            Assert.False(outcome.IsError);
            Assert.DoesNotContain("kilo-pat-should-not-leak", outcome.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // A junction needs no privilege on Windows.
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        });
        mklink?.WaitForExit(10_000);
        return Directory.Exists(link);
    }
}
