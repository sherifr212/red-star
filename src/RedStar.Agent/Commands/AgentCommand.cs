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

        RedStar.Base.RedStarOptions options;
        TapeAgentOptions tapeOptions;
        try
        {
            (options, tapeOptions) = AgentOptionsFactory.Build(new AgentOverrides(settings.Agent, settings.Model));
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        ITapeStore store = tapeOptions.Ephemeral ? new InMemoryTapeStore() : new JsonlTapeStore(tapeOptions.ResolveTapeDirectory());
        TapeSession session;
        try
        {
            session = new TapeSession(store, tapeOptions.Session);
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var role = tapeOptions.Orchestrate ? AgentRole.Orchestrator : AgentRole.Solo;
        var instructions = AgentInstructions.Build(tapeOptions.SystemPrompt, tapeOptions.AllowCrossSessionQuery, role);

        ProviderAgent provider;
        try
        {
            provider = await providerAgentBuilder.BuildAsync(options, instructions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or ArgumentException)
        {
            err.MarkupLine($"[red]Could not start the {Markup.Escape(options.Agent)} provider:[/] {Markup.Escape(ex.Message)}");
            err.MarkupLine(
                $"[grey]redstar-agent reads provider settings from configuration only: RedStar:Agents:{Markup.Escape(options.Agent)}:* " +
                $"in appsettings.local.json, or RedStar__Agents__{Markup.Escape(options.Agent)}__* environment variables.[/]");
            return 1;
        }

        RemoteAgentConnector? remoteAgents;
        try
        {
            remoteAgents = role == AgentRole.Orchestrator && tapeOptions.RemoteAgents.Count > 0 ? new RemoteAgentConnector(tapeOptions.RemoteAgents) : null;
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        using var remoteAgentsLifetime = remoteAgents;

        // Sub-agents run on the orchestrator's resolved provider and model, so they can't drift to another default.
        await using var pool = role == AgentRole.Orchestrator
            ? new SubAgentPool(
                new ProcessSubAgentLauncher(provider.Provider, provider.Model),
                store,
                () => session.Current.Name,
                SubAgentOptions(tapeOptions),
                ConsoleRunObserver.SubAgentLog,
                remoteAgents)
            : null;

        var tools = new TapeTools(session, tapeOptions.AllowCrossSessionQuery, pool is null ? null : new SubAgentTools(pool));
        var runner = new TapeAgentRunner(provider.Agent, session, tools, tapeOptions);
        var observer = new ConsoleRunObserver(showReasoning: tapeOptions.ShowReasoning);

        PrintBanner(err, provider, session, store, tapeOptions, tapeOptions.Ephemeral);

        if (!string.IsNullOrWhiteSpace(settings.Prompt))
        {
            return await RunTurnAsync(runner, settings.Prompt, observer, cancellationToken).ConfigureAwait(false) ? 0 : 1;
        }

        return await RunInteractiveAsync(runner, session, pool, observer, cancellationToken).ConfigureAwait(false);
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

    private static void PrintBanner(
        IAnsiConsole err, ProviderAgent provider, TapeSession session, ITapeStore store, TapeAgentOptions tape, bool ephemeral)
    {
        var where = ephemeral ? "memory (ephemeral)" : store is JsonlTapeStore jsonl ? jsonl.RootDirectory : "?";
        err.MarkupLine(
            $"[bold red]RedStar agent[/] · [bold]{Markup.Escape(provider.Provider)}[/] {Markup.Escape(provider.Model)} " +
            $"[grey]({Markup.Escape(provider.Endpoint)})[/]");
        err.MarkupLine(
            $"[grey]tape[/] {Markup.Escape(session.Current.Name)} [grey]in[/] {Markup.Escape(where)} " +
            $"[grey]· budget ~{tape.ContextBudgetTokens} tokens · auto-handoff {(tape.AutoHandoff ? "on" : "off")} · max {tape.MaxStepsPerRun} steps[/]");
        err.MarkupLine(
            tape.Orchestrate
                ? $"[grey]orchestrator: delegates over A2A to up to {tape.MaxSubAgents} sub-agents · replies capped at {tape.SubAgentReplyMaxChars} chars" +
                  (tape.RemoteAgents.Count > 0 ? $" · external agents: {Markup.Escape(string.Join(", ", tape.RemoteAgents.Select(a => a.Name)))}" : "") + "[/]"
                : "[grey]solo agent (TapeAgent:Orchestrate is off)[/]");
        if (provider.ModelNote is { Length: > 0 } note)
        {
            err.MarkupLine($"[grey]{Markup.Escape(note)}[/]");
        }
    }
}