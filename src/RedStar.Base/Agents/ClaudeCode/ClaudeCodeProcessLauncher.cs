using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace RedStar.Base.Agents.ClaudeCode;

/// <summary>
/// Spawns the <c>claude</c> subprocess with the environment/working-directory/stdio wiring both
/// <see cref="PerTurnClaudeCodeProcessRunner"/> and <see cref="LongLivedClaudeCodeProcessRunner"/> need.
/// </summary>
internal static class ClaudeCodeProcessLauncher
{
    /// <summary>
    /// Starts the process with stdout/stderr always redirected (stderr is drained concurrently into
    /// <c>StandardErrorTask</c> from the moment the process starts, so a chatty stderr stream can never fill
    /// its OS pipe buffer and deadlock the child -- callers must not also read <c>Process.StandardError</c>
    /// directly). Every runner redirects stdin (<paramref name="redirectStandardInput"/>):
    /// <see cref="LongLivedClaudeCodeProcessRunner"/> writes stream-json lines to it, <see cref="RunAsync"/> one prompt.
    /// </summary>
    public static (Process Process, Task<string> StandardErrorTask) Start(
        ClaudeCodeAgentOptions options, IReadOnlyList<string> arguments, bool redirectStandardInput)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = options.CliPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStandardInput,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (redirectStandardInput)
        {
            startInfo.StandardInputEncoding = Encoding.UTF8;
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrEmpty(options.WorkingDirectory))
        {
            startInfo.WorkingDirectory = options.WorkingDirectory;
        }

        // AuthMode.CliLogin (the default) deliberately sets nothing here -- the spawned process inherits
        // RedStar's own environment as-is and authenticates via whatever `claude auth login` already set up
        // on this machine (OAuth credentials in the system keychain). Only AuthMode.ApiKey injects a
        // credential explicitly; there is no --api-key CLI flag for this on the real CLI.
        if (string.Equals(options.AuthMode, ClaudeCodeAuthModes.ApiKey, StringComparison.OrdinalIgnoreCase))
        {
            startInfo.Environment["ANTHROPIC_API_KEY"] = options.ApiKey;
        }

        var process = new Process { StartInfo = startInfo };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new ClaudeCodeProcessException(
                -1, $"Could not start '{options.CliPath}': {ex.Message}. Check RedStar:Agents:ClaudeCode:CliPath " +
                     "(or --claude-cli-path) points at a valid executable on PATH.");
        }

        var standardErrorTask = process.StandardError.ReadToEndAsync();
        return (process, standardErrorTask);
    }

    /// <summary>
    /// Runs one <c>claude --print</c> process to completion with <paramref name="prompt"/> on its stdin, yielding its
    /// stdout lines; cancelling kills it.
    /// </summary>
    /// <remarks>The prompt goes over stdin because a command line can't hold every one: Windows caps it at 32,767
    /// characters (less than a long brief), and a prompt that starts with <c>-</c> would be read as a flag.</remarks>
    /// <exception cref="ClaudeCodeProcessException">The process could not start or exited with an error.</exception>
    public static async IAsyncEnumerable<string> RunAsync(
        ClaudeCodeAgentOptions options, IReadOnlyList<string> arguments, string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (process, standardErrorTask) = Start(options, arguments, redirectStandardInput: true);
        using (process)
        {
            using var registration = cancellationToken.Register(() => TryKill(process));

            // Written while stdout is read, so neither side can block on a full pipe.
            var writing = WritePromptAsync(process, prompt);

            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                yield return line;
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await writing.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new ClaudeCodeProcessException(process.ExitCode, await standardErrorTask.ConfigureAwait(false));
            }
        }
    }

    private static async Task WritePromptAsync(Process process, string prompt)
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // It exited without reading everything; its exit code and stderr say why.
        }
    }

    /// <summary>Best-effort kill of the whole process tree (so a still-running child claude spawned by the
    /// CLI itself, e.g. a Bash tool call, doesn't survive its parent). Swallows every failure -- the process
    /// may have already exited between the <see cref="Process.HasExited"/> check and <see cref="Process.Kill"/>
    /// (benign race with normal completion), or disposal may already be underway.</summary>
    public static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort; see remarks above.
        }
    }
}