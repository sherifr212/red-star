namespace RedStar.Base.Agents.ClaudeCode;

/// <summary>
/// Thrown when the <c>claude</c> subprocess fails to start, or exits non-zero. Carries the exit code and
/// captured stderr so <c>ChatCommandHandler</c>'s existing catch-and-print-the-error path (see
/// <c>ChatCommandHandler.SendAndPrintAsync</c>) surfaces something actionable -- e.g. an auth failure or a
/// bad <c>--allowedTools</c> value -- instead of a generic process-exited exception with no detail.
/// </summary>
public sealed class ClaudeCodeProcessException(int exitCode, string standardError)
    : Exception(BuildMessage(exitCode, standardError))
{
    public int ExitCode { get; } = exitCode;

    public string StandardError { get; } = standardError;

    /// <summary>
    /// The failure a run reported in its <c>result</c> line. Being signed out arrives this way too, with subtype
    /// <c>success</c> and advice to run <c>/login</c>, a command only Claude Code's own prompt has, so the message adds
    /// the shell command that does the same.
    /// </summary>
    internal static ClaudeCodeProcessException FromResult(ClaudeCodeResultMessage result)
    {
        var text = string.IsNullOrWhiteSpace(result.ResultText) ? "no details" : result.ResultText.Trim();
        var subtype = result.Subtype is null or "success" ? "" : $" ({result.Subtype})";
        var login = text.Contains("/login", StringComparison.Ordinal)
            ? " -- sign in by running `claude auth login` in an ordinary terminal, then try again."
            : "";
        return new ClaudeCodeProcessException(0, $"claude reported an error{subtype}: {text}{login}");
    }

    private static string BuildMessage(int exitCode, string standardError) =>
        string.IsNullOrWhiteSpace(standardError)
            ? $"claude exited with code {exitCode} and no error output."
            : exitCode == 0
                ? standardError.Trim() // the process itself was fine; the text says what went wrong
                : $"claude exited with code {exitCode}: {standardError.Trim()}";
}