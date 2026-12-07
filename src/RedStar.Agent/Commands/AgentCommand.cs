using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Terminal;
using RedStar.Agent.Tools;

using Spectre.Console;
using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>The (only) command: one-shot with <c>-p</c>, otherwise an interactive session on the session's tape.</summary>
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

        var tools = new TapeTools(session, tapeOptions.AllowCrossSessionQuery);
        var instructions = AgentInstructions.Build(tapeOptions.SystemPrompt, tapeOptions.AllowCrossSessionQuery);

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

        var runner = new TapeAgentRunner(provider.Agent, session, tools, tapeOptions);
        var observer = new ConsoleRunObserver(showReasoning: tapeOptions.ShowReasoning);

        PrintBanner(err, provider, session, store, tapeOptions, tapeOptions.Ephemeral);

        if (!string.IsNullOrWhiteSpace(settings.Prompt))
        {
            return await RunTurnAsync(runner, settings.Prompt, observer, cancellationToken).ConfigureAwait(false) ? 0 : 1;
        }

        return await RunInteractiveAsync(runner, session, observer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunInteractiveAsync(
        TapeAgentRunner runner, TapeSession session, ConsoleRunObserver observer, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        var commands = new ReplCommands(session, runner);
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
                err.MarkupLine($"[yellow]Stopped after {result.Steps} steps without a final answer (raise --max-steps).[/]");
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
        if (provider.ModelNote is { Length: > 0 } note)
        {
            err.MarkupLine($"[grey]{Markup.Escape(note)}[/]");
        }
    }
}