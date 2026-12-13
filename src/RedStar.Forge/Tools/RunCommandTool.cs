using System.Diagnostics;
using System.Text;

using Microsoft.Extensions.AI;

using RedStar.Forge.Policy;
using RedStar.Forge.Workspace;

namespace RedStar.Forge.Tools;

/// <summary>The shell <c>run_command</c> uses: an executable and the argument that precedes the command text.</summary>
internal sealed record ShellSpec(string FileName, string CommandSwitch)
{
    /// <summary><c>cmd.exe /c</c> on Windows, else <c>bash -c</c> when bash exists, else <c>sh -c</c>.</summary>
    public static ShellSpec Detect(string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return new ShellSpec(configured.Trim(), OperatingSystem.IsWindows() && configured.Contains("cmd", StringComparison.OrdinalIgnoreCase) ? "/c" : "-c");
        }

        if (OperatingSystem.IsWindows())
        {
            return new ShellSpec("cmd.exe", "/c");
        }

        return File.Exists("/bin/bash") ? new ShellSpec("/bin/bash", "-c") : new ShellSpec("/bin/sh", "-c");
    }
}

/// <summary>
/// <c>run_command</c>: runs one shell command in the workspace root and returns its exit code and combined output.
/// The command is killed (whole process tree) on timeout or when the turn is cancelled.
/// </summary>
internal sealed class RunCommandTool(WorkspaceRoot workspace, ToolLimits limits, ShellSpec shell) : IForgeTool
{
    public const string ToolName = "run_command";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Execute;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        $"Run a shell command ({shell.FileName}) in the workspace root and return its exit code and output. " +
        "Use it to build, test, run git, and so on. Not interactive: commands must not wait for input.",
        ToolSchema.Object(
            new ToolParameter("command", "string", "The command line to run.", Required: true),
            new ToolParameter("timeout_seconds", "integer", $"Kill the command after this many seconds. Default {limits.CommandTimeoutSeconds}.")));

    public string Summarize(ToolArguments args) => $"$ {args.GetString("command")}";

    public async Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var command = args.RequireString("command");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args.GetInt("timeout_seconds") ?? limits.CommandTimeoutSeconds, 1, 3600));

        var startInfo = new ProcessStartInfo(shell.FileName)
        {
            WorkingDirectory = workspace.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(shell.CommandSwitch);
        startInfo.ArgumentList.Add(command);

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        var gate = new object();
        void Append(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                // Hard cap while collecting, so a runaway command can't exhaust memory; the final limit trims further.
                if (output.Length < limits.MaxOutputChars * 8)
                {
                    output.AppendLine(line);
                }
            }
        }

        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ToolOutcome.Error($"could not start {shell.FileName}: {ex.Message}");
        }

        process.StandardInput.Close(); // non-interactive: anything reading stdin sees EOF instead of hanging
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            timedOut = true;
        }

        // Drain the async readers (WaitForExit without a timeout waits for EOF on redirected streams).
        if (!timedOut)
        {
            process.WaitForExit();
        }

        string text;
        lock (gate)
        {
            text = output.ToString();
        }

        var body = OutputLimiter.Limit(text.TrimEnd(), limits.MaxOutputChars);
        if (timedOut)
        {
            return new ToolOutcome($"timed out after {timeout.TotalSeconds:0}s and was killed.\n{body}", IsError: true);
        }

        var header = $"exit code {process.ExitCode}";
        return new ToolOutcome(body.Length == 0 ? $"{header} (no output)" : $"{header}\n{body}", IsError: process.ExitCode != 0);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }
}