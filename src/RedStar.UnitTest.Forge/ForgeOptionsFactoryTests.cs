using System.Text.Json;

using Microsoft.Extensions.Configuration;

using RedStar.Base;
using RedStar.Forge.Configuration;
using RedStar.Forge.Policy;
using RedStar.Forge.Runtime;
using RedStar.Forge.Workspace;
using RedStar.UnitTest.Forge.Fakes;

namespace RedStar.UnitTest.Forge;

public sealed class ForgeOptionsFactoryTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    [Fact]
    public void Defaults_AreGoogleAI_AskMode_CurrentDirectory()
    {
        var setup = ForgeOptionsFactory.Build(Config(), new ForgeOverrides());

        Assert.Equal(AgentNames.GoogleAI, setup.Options.Agent);
        Assert.Equal(PermissionMode.Ask, setup.Mode);
        Assert.Equal(Path.GetFullPath(Directory.GetCurrentDirectory()), setup.Workspace);
    }

    [Fact]
    public void Flags_WinOverConfiguration()
    {
        var config = Config(("Forge:DefaultProvider", "Kilo"), ("Forge:PermissionMode", "ReadOnly"), ("Forge:Workspace", "/from-config"));

        var setup = ForgeOptionsFactory.Build(config, new ForgeOverrides(Agent: "openrouter", Mode: "auto", Workspace: "/from-flag"));

        Assert.Equal(AgentNames.OpenRouter, setup.Options.Agent);
        Assert.Equal(PermissionMode.Auto, setup.Mode);
        Assert.Equal(Path.GetFullPath("/from-flag"), setup.Workspace);
    }

    [Fact]
    public void Configuration_IsUsed_WhenNoFlags()
    {
        var config = Config(("Forge:DefaultProvider", "lmstudio"), ("Forge:PermissionMode", "accept-edits"), ("Forge:MaxStepsPerRun", "7"));

        var setup = ForgeOptionsFactory.Build(config, new ForgeOverrides());

        Assert.Equal(AgentNames.LMStudio, setup.Options.Agent);
        Assert.Equal(PermissionMode.AcceptEdits, setup.Mode);
        Assert.Equal(7, setup.Forge.MaxStepsPerRun);
    }

    [Fact]
    public void ModelFlag_LandsOnTheChosenProvider()
    {
        var setup = ForgeOptionsFactory.Build(Config(), new ForgeOverrides(Agent: "Kilo", Model: "some/model"));

        Assert.Equal("some/model", setup.Options.Agents.Kilo.DefaultModel);
    }

    [Theory]
    [InlineData("Unsloth", null, "--agent")]
    [InlineData(null, "ClaudeCode", "Forge:DefaultProvider")]
    public void UnsupportedProvider_NamesItsSource(string? flag, string? configured, string source)
    {
        var ex = Assert.Throws<ArgumentException>(() => ForgeOptionsFactory.ResolveAgent(flag, configured));
        Assert.Contains(source, ex.Message);
    }

    [Theory]
    [InlineData("yolo", null, "--mode")]
    [InlineData(null, "yolo", "Forge:PermissionMode")]
    public void UnsupportedMode_NamesItsSource(string? flag, string? configured, string source)
    {
        var ex = Assert.Throws<ArgumentException>(() => ForgeOptionsFactory.ResolveMode(flag, configured));
        Assert.Contains(source, ex.Message);
    }

    [Fact]
    public void RedStarAgentKey_IsIgnored()
    {
        var setup = ForgeOptionsFactory.Build(Config(("RedStar:Agent", "Unsloth")), new ForgeOverrides());

        Assert.Equal(AgentNames.GoogleAI, setup.Options.Agent);
    }

    [Fact]
    public void TrackedConfigFiles_Parse_AndListEveryProviderAndForgeKey()
    {
        var dir = FindProjectDirectory();
        var commented = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var forgeKeys = typeof(ForgeOptions).GetProperties().Select(p => p.Name).ToList();

        foreach (var file in new[] { "appsettings.json", "appsettings.local.sample.json" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, file)), commented);
            var agents = doc.RootElement.GetProperty("RedStar").GetProperty("Agents");
            foreach (var provider in ForgeOptionsFactory.SupportedAgents)
            {
                Assert.True(agents.TryGetProperty(provider, out _), $"{file} is missing provider {provider}");
            }

            var forge = doc.RootElement.GetProperty("Forge");
            foreach (var key in forgeKeys)
            {
                Assert.True(forge.TryGetProperty(key, out _), $"{file} is missing Forge:{key}");
            }
        }
    }

    [Fact]
    public void Instructions_IncludeProjectMemory_AndMode()
    {
        using var ws = new TempWorkspace();
        ws.Write("AGENTS.md", "Always use tabs.");

        var text = ForgeInstructions.Build(ws.Root, PermissionMode.AcceptEdits, RedStar.Forge.Tools.ShellSpec.Detect(), "Extra rule.");

        Assert.Contains("Always use tabs.", text);
        Assert.Contains("AcceptEdits", text);
        Assert.Contains("Extra rule.", text);
        Assert.Contains(ws.Root.Root, text);
    }

    [Fact]
    public void Instructions_WithoutMemoryFile_HaveNoGuidanceBlock()
    {
        using var ws = new TempWorkspace();

        Assert.DoesNotContain("<project-guidance>", ForgeInstructions.Build(ws.Root, PermissionMode.Ask, RedStar.Forge.Tools.ShellSpec.Detect(), null));
        Assert.Null(ForgeInstructions.LoadProjectMemory(new WorkspaceRoot(ws.Path)));
    }

    private static string FindProjectDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "RedStar.Forge");
            if (File.Exists(Path.Combine(candidate, "RedStar.Forge.csproj")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not find src/RedStar.Forge from the test output directory.");
    }
}