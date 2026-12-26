using System.Text.Json;

using Microsoft.Extensions.AI;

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

    /// <remarks>
    /// Images need <c>--input-format stream-json</c>: one user message whose content is a text block followed by base64
    /// image blocks (the shape in Claude Code's streaming-input documentation).
    /// </remarks>
    public IAsyncEnumerable<string> SendAsync(
        string userText, IReadOnlyList<DataContent> images, string? instructions, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userText);
        ArgumentNullException.ThrowIfNull(images);
        return images.Count == 0
            ? SendAsync(userText, instructions, cancellationToken)
            : ClaudeCodeProcessLauncher.RunAsync(
                _options, [.. ClaudeCodeProcessArguments.BuildModelFlags(_options, modelId, instructions), "--input-format", "stream-json"],
                UserMessage(userText, images), cancellationToken);
    }

    /// <summary>The stream-json input line for one user turn with images.</summary>
    public static string UserMessage(string userText, IReadOnlyList<DataContent> images)
    {
        object[] content =
        [
            new { type = "text", text = userText },
            .. images.Select(i => new { type = "image", source = new { type = "base64", media_type = i.MediaType, data = i.Base64Data.ToString() } }),
        ];
        return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } }) + "\n";
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string EmptyFolder()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Directory.CreateDirectory(Path.Combine(root.Length > 0 ? root : Path.GetTempPath(), "RedStar", "claude-model")).FullName;
    }
}
