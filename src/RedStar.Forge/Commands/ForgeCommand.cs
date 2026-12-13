using RedStar.Forge.Configuration;
using RedStar.Forge.Journal;
using RedStar.Forge.Policy;
using RedStar.Forge.Runtime;
using RedStar.Forge.Terminal;
using RedStar.Forge.Tools;
using RedStar.Forge.Workspace;

using Spectre.Console;
using Spectre.Console.Cli;

namespace RedStar.Forge.Commands;

/// <summary>The (only) command: one task with <c>-p</c>, otherwise an interactive session in the workspace.</summary>
internal sealed class ForgeCommand(ProviderAgentBuilder providerAgentBuilder) : AsyncCommand<ForgeSettings>
{
    public const string ReplPrefix = ",";

    protected override async Task<int> ExecuteAsync(CommandContext context, ForgeSettings settings, CancellationToken cancellationToken)
    {
        var err = ConsoleForgeObserver.Error;

        ForgeSetup setup;
        WorkspaceRoot workspace;
        try
        {
            setup = ForgeOptionsFactory.Build(new ForgeOverrides(settings.Agent, settings.Model, settings.Mode, settings.Workspace));
            workspace = new WorkspaceRoot(setup.Workspace);
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var forge = setup.Forge;
        var shell = ShellSpec.Detect(forge.Shell);
        var limits = new ToolLimits(forge.MaxToolOutputChars, forge.MaxReadLines, forge.CommandTimeoutSeconds);
        var toolbox = ForgeToolbox.CreateDefault(workspace, limits, shell);
        var instructions = ForgeInstructions.Build(workspace, setup.Mode, shell, forge.SystemPrompt);

        ProviderAgent provider;
        try
        {
            provider = await providerAgentBuilder.BuildAsync(setup.Options, instructions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or ArgumentException)
        {
            err.MarkupLine($"[red]Could not start the {Markup.Escape(setup.Options.Agent)} provider:[/] {Markup.Escape(ex.Message)}");
            err.MarkupLine(
                $"[grey]redstar-forge reads provider settings from configuration: RedStar:Agents:{Markup.Escape(setup.Options.Agent)}:* " +
                $"in appsettings.local.json, or RedStar__Agents__{Markup.Escape(setup.Options.Agent)}__* environment variables.[/]");
            return 1;
        }

        IForgeJournal journal = forge.Journal
            ? new JsonlJournal(forge.ResolveJournalDirectory(), $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}")
            : NullJournal.Instance;
        await journal.AppendAsync(JournalKinds.SessionStart, new Dictionary<string, object?>
        {
            ["provider"] = provider.Provider,
            ["model"] = provider.Model,
            ["workspace"] = workspace.Root,
            ["mode"] = setup.Mode.ToString(),
        }, cancellationToken).ConfigureAwait(false);

        var loop = new ForgeLoop(provider.Agent, toolbox, setup.Mode, new ConsoleApprovalGate(), journal, forge.MaxStepsPerRun);
        var observer = new ConsoleForgeObserver(forge.ShowReasoning);

        PrintBanner(err, provider, workspace, setup.Mode, journal, ForgeInstructions.LoadProjectMemory(workspace)?.File);

        if (!string.IsNullOrWhiteSpace(settings.Prompt))
        {
            return await RunTurnAsync(loop, settings.Prompt, observer, cancellationToken).ConfigureAwait(false) ? 0 : 1;
        }

        return await RunInteractiveAsync(loop, observer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunInteractiveAsync(ForgeLoop loop, ConsoleForgeObserver observer, CancellationToken cancellationToken)
    {
        var err = ConsoleForgeObserver.Error;
        err.MarkupLine("[grey]Describe a task, or ,help for commands. Ctrl+C stops a running turn; ,quit exits.[/]");

        while (!cancellationToken.IsCancellationRequested)
        {
            err.Markup($"[bold red]forge[/] [grey]({loop.Mode})>[/] ");
            var line = System.Console.ReadLine();
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.TrimStart().StartsWith(ReplPrefix, StringComparison.Ordinal))
            {
                if (!HandleReplCommand(loop, line.Trim()[ReplPrefix.Length..].Trim()))
                {
                    break;
                }

                continue;
            }

            await RunTurnAsync(loop, line, observer, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>Runs a REPL command; returns false to quit.</summary>
    internal static bool HandleReplCommand(ForgeLoop loop, string command)
    {
        var err = ConsoleForgeObserver.Error;
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        switch (parts.FirstOrDefault()?.ToLowerInvariant())
        {
            case "quit" or "exit" or "q":
                return false;
            case "mode" when parts.Length == 2:
                if (PermissionPolicy.TryParseMode(parts[1], out var mode))
                {
                    loop.Mode = mode;
                    err.MarkupLine($"[grey]permission mode is now[/] {mode}");
                }
                else
                {
                    err.MarkupLine("[red]Unknown mode.[/] Use ReadOnly, Ask, AcceptEdits or Auto.");
                }

                break;
            case "mode":
                err.MarkupLine($"[grey]permission mode:[/] {loop.Mode}");
                break;
            case "clear":
                loop.Reset();
                err.MarkupLine("[grey]Conversation and session approvals cleared.[/]");
                break;
            default:
                err.MarkupLine("[grey],mode [[ReadOnly|Ask|AcceptEdits|Auto]]  show or change the permission mode[/]");
                err.MarkupLine("[grey],clear                               forget the conversation and \"always\" approvals[/]");
                err.MarkupLine("[grey],quit                                exit[/]");
                break;
        }

        return true;
    }

    private static async Task<bool> RunTurnAsync(ForgeLoop loop, string text, ConsoleForgeObserver observer, CancellationToken cancellationToken)
    {
        var err = ConsoleForgeObserver.Error;
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            turn.Cancel();
        };
        System.Console.CancelKeyPress += onCancel;

        try
        {
            var result = await loop.RunAsync(text, observer, turn.Token).ConfigureAwait(false);
            observer.EndLine();
            if (result.HitStepLimit)
            {
                err.MarkupLine($"[yellow]Stopped after {result.Steps} steps without a final report (Forge:MaxStepsPerRun).[/]");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            observer.EndLine();
            err.MarkupLine("[yellow]Turn cancelled.[/]");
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
        IAnsiConsole err, ProviderAgent provider, WorkspaceRoot workspace, PermissionMode mode, IForgeJournal journal, string? memoryFile)
    {
        err.MarkupLine(
            $"[bold red]RedStar Forge[/] · [bold]{Markup.Escape(provider.Provider)}[/] {Markup.Escape(provider.Model)} " +
            $"[grey]({Markup.Escape(provider.Endpoint)})[/]");
        err.MarkupLine(
            $"[grey]workspace[/] {Markup.Escape(workspace.Root)} [grey]· mode[/] {mode}" +
            (memoryFile is null ? "" : $" [grey]· memory[/] {Markup.Escape(memoryFile)}") +
            (journal is JsonlJournal j ? $" [grey]· journal {Markup.Escape(j.FilePath)}[/]" : ""));
        if (mode == PermissionMode.Auto)
        {
            err.MarkupLine("[bold red]Auto mode: commands and writes run without asking. Use only in a trusted or sandboxed workspace.[/]");
        }

        if (provider.ModelNote is { Length: > 0 } note)
        {
            err.MarkupLine($"[grey]{Markup.Escape(note)}[/]");
        }
    }
}