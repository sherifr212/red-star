using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

using RedStar.Agent.Commands;
using RedStar.Agent.Configuration;
using RedStar.Agent.Meetings;
using RedStar.Base;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// The owner's non-negotiable rules ("Meeting rules" in <c>RedStar.Agent/AGENTS.md</c>). When one of these fails, the
/// change is wrong unless the owner explicitly decided to change the rule. Don't adapt a test here to make it pass.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class MeetingRulesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("redstar-rules-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Rule1_TheMeetingFolder_IsClosedToEveryoneElse_AndToTheNetwork()
    {
        var folder = MeetingRules.CreatePrivateFolder(_root, "Budget: Q1/Q2", DateTimeOffset.Now);
        var again = MeetingRules.CreatePrivateFolder(_root, "Budget: Q1/Q2", DateTimeOffset.Now);
        var file = Path.Combine(folder, "notes.md");
        File.WriteAllText(file, "private");

        Assert.NotEqual(folder, again);
        Assert.EndsWith("Budget Q1 Q2", folder);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
            return;
        }

        AssertOnlyMe(new DirectoryInfo(folder).GetAccessControl());
        AssertOnlyMe(new FileInfo(file).GetAccessControl());
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyMe(FileSystemSecurity security)
    {
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        using var me = WindowsIdentity.GetCurrent();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var denied = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.Equal((network, FileSystemRights.FullControl), (denied.IdentityReference, denied.FileSystemRights));
        foreach (var rule in rules.Where(r => r != denied))
        {
            Assert.Equal(me.User, rule.IdentityReference);
        }
    }

    [Fact]
    public void Rule1_NetworkSyncedAndLinkedLocations_AreRefused()
    {
        Assert.Contains("network", Assert.Throws<ArgumentException>(() => MeetingRules.RequireLocalPath(@"\\server\share\notes", [])).Message);
        Assert.Contains("synced", Assert.Throws<ArgumentException>(() => MeetingRules.RequireLocalPath(Path.Combine(_root, "Sync", "x"), [Path.Combine(_root, "Sync")])).Message);
        MeetingRules.RequireLocalPath(Path.Combine(_root, "Synced elsewhere"), [Path.Combine(_root, "Sync")]);
    }

    [Fact]
    public void Rule2_TheMeetingCode_HasNoToolsSubAgentsOrOutgoingConnections()
    {
        // The model is offered nothing (MeetingSessionTests checks the calls); and the code around it has nothing to offer.
        var sources = Directory.GetFiles(Path.Combine(RepoSource(), "RedStar.Agent", "Meetings"), "*.cs")
            .Append(Path.Combine(RepoSource(), "RedStar.Agent", "Commands", "MeetingCommand.cs"));
        string[] forbidden =
        [
            "WorkspaceTools", "TapeTools", "SubAgentPool", "AgentRun.StartAsync", "AIFunctionFactory", "HttpClient", "SmtpClient", "Socket",
            "Process.Start", "WebApplication", "File.Delete", "Directory.Delete",
        ];

        foreach (var source in sources)
        {
            var code = string.Join('\n', File.ReadLines(source).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            Assert.All(forbidden, word => Assert.False(code.Contains(word, StringComparison.Ordinal), $"{Path.GetFileName(source)} uses {word}"));
        }
    }

    [Fact]
    public void Rule3_AMeetingRoom_CanOnlyJoinReadAndLeave()
    {
        var members = typeof(IMeetingRoom).GetMembers().Select(m => m.Name).Order();

        Assert.Equal(["CaptureSharedScreenAsync", "JoinAsync", "LeaveAsync", "ReadAsync", "ShowCaptionsAsync"], members);
    }

    [Fact]
    public void Rule3_TheGuest_AlwaysSaysItIsABot()
    {
        Assert.Equal("RedStar for Sam (AI notetaker)", new MeetingOptions { OwnerName = "Sam" }.GuestName());
        Assert.EndsWith("(AI notetaker)", new MeetingOptions { OwnerName = "Sam", DisplayName = new string('x', 200) }.GuestName());
    }

    [Fact]
    public void Rule4_OnlyClaudeCode_WhateverTheDefaultProvider()
    {
        Assert.Equal(new AgentOverrides(AgentNames.ClaudeCode, "opus"), MeetingRules.ResolveProvider(null, "opus"));
        Assert.Equal(AgentNames.ClaudeCode, MeetingRules.ResolveProvider("claudecode", null).Agent);
        foreach (var other in AgentOptionsFactory.SupportedAgents.Where(a => a != AgentNames.ClaudeCode))
        {
            Assert.Contains("only on ClaudeCode", Assert.Throws<ArgumentException>(() => MeetingRules.ResolveProvider(other, null)).Message);
        }
    }

    internal static string RepoSource()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "RedStar.Agent.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The source folder was not found.");
    }
}

/// <summary>The real executable: what it refuses before it goes anywhere near a meeting.</summary>
[Trait(TestCategories.Name, TestCategories.Processes)]
public sealed class MeetingProcessTests
{
    private const string Link = "https://teams.microsoft.com/meet/1";

    [Fact]
    public async Task OtherProviders_AndAMissingOwner_AreRefused_AndAClaudeFailureStopsBeforeJoining()
    {
        var folder = AgentBuild.NewTempFolder("meetings");
        var environment = AgentBuild.BaseEnvironment(folder);
        environment["TapeAgent__DefaultProvider"] = "Kilo";
        environment["TapeAgent__Meetings__NotesDirectory"] = folder;
        environment["TapeAgent__Meetings__OwnerName"] = "";

        var kilo = AgentBuild.RunAsync(["meeting", Link, "--agent", "Kilo"], environment);
        var nobody = AgentBuild.RunAsync(["meeting", Link], environment);
        var named = new Dictionary<string, string?>(environment)
        {
            ["TapeAgent__Meetings__OwnerName"] = "Sam",
            ["RedStar__Agents__ClaudeCode__CliPath"] = Path.Combine(folder, "no-claude-here"),
        };
        var noClaude = AgentBuild.RunAsync(["meeting", Link], named);

        Assert.Equal(1, (await kilo).ExitCode);
        Assert.Contains("only on ClaudeCode", (await kilo).StandardError);
        Assert.Contains("OwnerName", (await nobody).StandardError);
        Assert.Contains("claude CLI was not found", (await noClaude).StandardError.ReplaceLineEndings(" "));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }
}
