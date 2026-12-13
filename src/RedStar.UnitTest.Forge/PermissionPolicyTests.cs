using RedStar.Forge.Policy;

namespace RedStar.UnitTest.Forge;

public sealed class PermissionPolicyTests
{
    [Theory]
    [InlineData("ReadOnly", "Read", "Allow")]
    [InlineData("ReadOnly", "Write", "Deny")]
    [InlineData("ReadOnly", "Execute", "Deny")]
    [InlineData("Ask", "Read", "Allow")]
    [InlineData("Ask", "Write", "Ask")]
    [InlineData("Ask", "Execute", "Ask")]
    [InlineData("AcceptEdits", "Read", "Allow")]
    [InlineData("AcceptEdits", "Write", "Allow")]
    [InlineData("AcceptEdits", "Execute", "Ask")]
    [InlineData("Auto", "Read", "Allow")]
    [InlineData("Auto", "Write", "Allow")]
    [InlineData("Auto", "Execute", "Allow")]
    public void Decide_FollowsTheModeRiskTable(string mode, string risk, string expected) =>
        Assert.Equal(Enum.Parse<PermissionDecision>(expected), PermissionPolicy.Decide(Enum.Parse<PermissionMode>(mode), Enum.Parse<ToolRisk>(risk)));

    [Theory]
    [InlineData("ask", "Ask")]
    [InlineData("READONLY", "ReadOnly")]
    [InlineData("read-only", "ReadOnly")]
    [InlineData("accept_edits", "AcceptEdits")]
    [InlineData(" Auto ", "Auto")]
    public void TryParseMode_AcceptsSpellings(string value, string expected)
    {
        // Strings, not enum values: xUnit theory methods are public and the harness's enums are internal.
        Assert.True(PermissionPolicy.TryParseMode(value, out var mode));
        Assert.Equal(Enum.Parse<PermissionMode>(expected), mode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yolo")]
    [InlineData("1")]
    public void TryParseMode_RejectsUnknown(string value) => Assert.False(PermissionPolicy.TryParseMode(value, out _));
}