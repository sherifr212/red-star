using RedStar.Base.Agents.LMStudio;

namespace RedStar.UnitTest;

public class LMStudioMcpPluginSourceTests
{
    [Fact]
    public void ParsePluginIds_PrefixesEveryServerName()
    {
        const string json = """
            { "mcpServers": { "firecrawl": { "url": "https://x", "headers": { "Authorization": "Bearer secret" } },
                              "playwright": { "command": "npx", "args": ["-y", "@playwright/mcp"] } } }
            """;

        Assert.Equal(["mcp/firecrawl", "mcp/playwright"], LMStudioMcpJsonPluginSource.ParsePluginIds(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{ "mcpServers": [] }""")]
    [InlineData("""{ "mcpServers": {} }""")]
    [InlineData("""{ "mcpServers": "nope" }""")]
    public void ParsePluginIds_ReturnsEmpty_ForMalformedOrEmptyInput(string json) =>
        Assert.Empty(LMStudioMcpJsonPluginSource.ParsePluginIds(json));

    [Fact]
    public void ParsePluginIds_ToleratesCommentsAndTrailingCommas()
    {
        const string json = """
            {
              // my servers
              "mcpServers": { "a": {}, },
            }
            """;

        Assert.Equal(["mcp/a"], LMStudioMcpJsonPluginSource.ParsePluginIds(json));
    }

    [Fact]
    public void ParsePluginIds_NeverExposesSecrets()
    {
        const string json = """{ "mcpServers": { "s": { "env": { "KEY": "super-secret" } } } }""";

        Assert.DoesNotContain(LMStudioMcpJsonPluginSource.ParsePluginIds(json), id => id.Contains("super-secret"));
    }

    [Fact]
    public void GetPluginIds_ReturnsEmpty_WhenFileMissing() =>
        Assert.Empty(new LMStudioMcpJsonPluginSource(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "mcp.json")).GetPluginIds());

    [Fact]
    public void GetPluginIds_ReadsFileFromDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{ "mcpServers": { "firecrawl": { "url": "https://x" } } }""");
        try
        {
            Assert.Equal(["mcp/firecrawl"], new LMStudioMcpJsonPluginSource(path).GetPluginIds());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DefaultPath_PointsAtLmStudioMcpJsonInUserProfile()
    {
        Assert.EndsWith(Path.Combine(".lmstudio", "mcp.json"), LMStudioMcpJsonPluginSource.DefaultPath);
    }

    [Fact]
    public void ResolveMcpPluginIds_ReturnsDiscoveredIds_WhenApiKeyConfigured()
    {
        var options = OptionsWithKey("sk-lm-x");

        var ids = LMStudioAgentFactory.ResolveMcpPluginIds(options, new StubSource("mcp/a"), out var skipped);

        Assert.Equal(["mcp/a"], ids);
        Assert.False(skipped);
    }

    [Fact]
    public void ResolveMcpPluginIds_ReturnsEmptyAndFlagsSkip_WhenPluginsFoundButNoApiKey()
    {
        var ids = LMStudioAgentFactory.ResolveMcpPluginIds(OptionsWithKey(""), new StubSource("mcp/a"), out var skipped);

        Assert.Empty(ids);
        Assert.True(skipped);
    }

    [Fact]
    public void ResolveMcpPluginIds_DoesNotFlagSkip_WhenNoPluginsAndNoApiKey()
    {
        var ids = LMStudioAgentFactory.ResolveMcpPluginIds(OptionsWithKey(""), new StubSource(), out var skipped);

        Assert.Empty(ids);
        Assert.False(skipped);
    }

    private static RedStar.Base.RedStarOptions OptionsWithKey(string key) => new()
    {
        Agents = new RedStar.Base.AgentsOptions { LMStudio = new RedStar.Base.LMStudioAgentOptions { ApiKey = key } },
    };

    private sealed class StubSource(params string[] ids) : ILMStudioMcpPluginSource
    {
        public IReadOnlyList<string> GetPluginIds() => ids;
    }
}
