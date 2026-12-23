namespace RedStar.Base.Agents.ClaudeCode;

/// <summary>
/// One independent <c>claude --print</c> run per call, for <see cref="ClaudeCodeModelChatClient"/>: no session kept or
/// resumed, no built-in tools (<c>--tools ""</c>), no MCP servers, and <c>instructions</c> as the whole system prompt
/// instead of Claude Code's own.
/// </summary>
/// <remarks>
/// It runs in an empty folder of RedStar's own, never the workspace: Claude Code would otherwise add that folder's
/// <c>CLAUDE.md</c> and settings to a request that is meant to hold exactly what the caller sent. Calls share nothing,
/// so they may run at the same time. The tool, permission and working-directory settings of
/// <see cref="ClaudeCodeAgentOptions"/> have no meaning here and are ignored.
/// </remarks>
public sealed class StatelessClaudeCodeProcessRunner(ClaudeCodeAgentOptions options, string modelId) : IClaudeCodeProcessRunner
{
    private readonly ClaudeCodeAgentOptions _options = options with { WorkingDirectory = EmptyFolder() };

    public IAsyncEnumerable<string> SendAsync(string userText, string? instructions, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userText);
        return ClaudeCodeProcessLauncher.RunAsync(
            _options, ClaudeCodeProcessArguments.BuildModelFlags(_options, modelId, instructions), userText, cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string EmptyFolder()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Directory.CreateDirectory(Path.Combine(root.Length > 0 ? root : Path.GetTempPath(), "RedStar", "claude-model")).FullName;
    }
}
