using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Terminal;
using RedStar.Agent.Tools;

using Spectre.Console;
using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// The main command: one-shot with <c>-p</c>, otherwise an interactive session on the session's tape. With
/// <c>TapeAgent:Orchestrate</c> on (the default) the agent is an orchestrator that delegates to sub-agent processes
/// (<see cref="WorkerCommand"/>); every live sub-agent is shut down when this command ends.
/// </summary>
internal sealed class AgentCommand(ProviderAgentBuilder providerAgentBuilder) : AsyncCommand<AgentSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, AgentSettings settings, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        await using var run = await AgentRun.StartAsync(
            providerAgentBuilder, new AgentOverrides(settings.Agent, settings.Model), err, subAgentObserver: null, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return 1;
        }

        var observer = new ConsoleRunObserver(showReasoning: run.TapeOptions.ShowReasoning);
        run.PrintBanner(err);

        if (!string.IsNullOrWhiteSpace(settings.Prompt))
        {
            return await RunTurnAsync(run.Runner, settings.Prompt, observer, cancellationToken).ConfigureAwait(false) ? 0 : 1;
        }

        return await RunInteractiveAsync(run.Runner, run.Session, run.Pool, observer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The workspace tools this run offers (<c>TapeAgent:Tools:Available</c>, every tool when empty), in canonical order.
    /// </summary>
    internal static IReadOnlyList<string> AvailableTools(TapeAgentOptions tapeOptions)
    {
        var configured = tapeOptions.Tools.Available.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        if (configured.Count == 0)
        {
            return WorkspaceTools.All;
        }

        try
        {
            var normalized = WorkspaceTools.Normalize(configured);
            return [.. WorkspaceTools.All.Where(normalized.Contains)];
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"TapeAgent:Tools:Available: {ex.Message}");
        }
    }

    /// <summary>
    /// The pool's limits from configuration. Connecting gets at least <see cref="ProcessSubAgentLauncher.StartupTimeout"/>
    /// plus a margin for reading the card, because a worker may list models before it listens, which is slower than
    /// the silence a short idle timeout is meant to catch.
    /// </summary>
    internal static SubAgentPoolOptions SubAgentOptions(TapeAgentOptions tapeOptions)
    {
        var idle = TimeSpan.FromSeconds(Math.Max(10, tapeOptions.SubAgentIdleTimeoutSeconds));
        var startup = ProcessSubAgentLauncher.StartupTimeout + TimeSpan.FromSeconds(30);
        return new SubAgentPoolOptions(
            tapeOptions.MaxSubAgents, tapeOptions.SubAgentReplyMaxChars, idle, ConnectTimeout: idle > startup ? idle : startup);
    }

    /// <summary>
    /// The built-in Claude Code sub-agent, when <c>TapeAgent:ClaudeCode:Enabled</c> is on and the <c>claude</c> CLI
    /// (<c>RedStar:Agents:ClaudeCode:CliPath</c>) is found; null otherwise.
    /// </summary>
    /// <exception cref="ArgumentException"><c>TapeAgent:ClaudeCode:WorkingDirectory</c> is outside the workspace: every
    /// sub-agent, Claude Code included, works only in the run's working directory and what is nested in it.</exception>
    internal static ClaudeCodeAgentConnector? ClaudeCode(TapeAgentOptions tapeOptions, RedStar.Base.RedStarOptions options, string? workspaceRoot = null)
    {
        if (!tapeOptions.ClaudeCode.Enabled || ClaudeCodeAgentConnector.FindCli(options.Agents.ClaudeCode.CliPath) is not { } cli)
        {
            return null;
        }

        var workspace = new Workspace(workspaceRoot ?? Environment.CurrentDirectory);
        if (tapeOptions.ClaudeCode.WorkingDirectory.Trim() is { Length: > 0 } directory
            && !workspace.Contains(Environment.ExpandEnvironmentVariables(directory)))
        {
            throw new ArgumentException(
                $"TapeAgent:ClaudeCode:WorkingDirectory '{directory}' is outside the workspace ({workspace.Root}); sub-agents may only work inside it.");
        }

        return new ClaudeCodeAgentConnector(tapeOptions.ClaudeCode, options.Agents.ClaudeCode, cli);
    }

    private static async Task<int> RunInteractiveAsync(
        TapeAgentRunner runner, TapeSession session, SubAgentPool? pool, ConsoleRunObserver observer, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        var commands = new ReplCommands(session, runner, pool);
        err.MarkupLine("[grey]Type a message, or ,help for tape commands. Ctrl+C stops a running turn; ,quit exits.[/]");

        while (!cancellationToken.IsCancellationRequested)
        {
            err.Markup($"[bold red]{Markup.Escape(session.Current.Name)}[/] [grey]>[/] ");
            var line = System.Console.ReadLine();
            if (line is null)
            {
                break; // stdin closed
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.TrimStart().StartsWith(ReplCommands.Prefix, StringComparison.Ordinal))
            {
                try
                {
                    if (!await commands.ExecuteAsync(line, cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                }

                continue;
            }

            await RunTurnAsync(runner, line, observer, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>Runs one turn; Ctrl+C cancels just this turn. Returns false on failure.</summary>
    private static async Task<bool> RunTurnAsync(
        TapeAgentRunner runner, string text, ConsoleRunObserver observer, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            turn.Cancel();
        };
        System.Console.CancelKeyPress += onCancel;

        try
        {
            var result = await runner.RunAsync(text, observer, turn.Token).ConfigureAwait(false);
            observer.EndLine();
            if (result.HitStepLimit)
            {
                err.MarkupLine($"[yellow]Stopped after {result.Steps} steps without a final answer (raise TapeAgent:MaxStepsPerRun in configuration).[/]");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            observer.EndLine();
            err.MarkupLine("[yellow]Turn cancelled. What was produced so far is on the tape.[/]");
            return false;
        }
        catch (Exception ex)
        {
            observer.EndLine();
            err.MarkupLine($"[red]Model call failed:[/] {Markup.Escape(ex.Message)}");
            return false;
        }
        finally
        {
            System.Console.CancelKeyPress -= onCancel;
        }
    }
}
