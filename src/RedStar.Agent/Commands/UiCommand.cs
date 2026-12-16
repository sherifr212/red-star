using System.ComponentModel;
using System.Diagnostics;

using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Terminal;
using RedStar.Agent.Ui;

using Spectre.Console;
using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>Options of <see cref="UiCommand"/>: the provider and its model, as for the console run.</summary>
internal sealed class UiSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider: \"GoogleAI\", \"LMStudio\", \"OpenRouter\" or \"Kilo\". Default: TapeAgent:DefaultProvider from configuration, else GoogleAI.")]
    public string? Agent { get; set; }

    [CommandOption("-m|--model")]
    [Description("The provider's model id. Overrides RedStar:Agents:<Agent>:DefaultModel.")]
    public string? Model { get; set; }
}

/// <summary>
/// <c>redstar-agent ui</c>: one parent agent run with its own web UI. The run (tape, sub-agents, workspace) is the
/// same as the console's; its turns come from the page, and everything the run and its sub-agents do streams to
/// that page and only there (<see cref="AgUiHost"/>). Each <c>ui</c> process is its own run, on its own port with
/// its own token. Ctrl+C stops it and every sub-agent.
/// </summary>
internal sealed class UiCommand(ProviderAgentBuilder providerAgentBuilder) : AsyncCommand<UiSettings>
{
    public const string Name = "ui";

    protected override async Task<int> ExecuteAsync(CommandContext context, UiSettings settings, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        var bridge = new AgUiEventBridge();
        await using var run = await AgentRun.StartAsync(
            providerAgentBuilder, new AgentOverrides(settings.Agent, settings.Model), err, bridge, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return 1;
        }

        run.PrintBanner(err);
        AgUiHost host;
        try
        {
            host = await AgUiHost.StartAsync(
                    new AgUiRunContext(run.Runner, run.Session, run.Pool, run.Workspace, $"{run.Provider.Provider} {run.Provider.Model}"),
                    bridge, run.TapeOptions.Ui.Port, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            err.MarkupLine($"[red]Could not start the UI on port {run.TapeOptions.Ui.Port}:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        await using (host.ConfigureAwait(false))
        {
            // The token is this run's own, made for this process; it grants access to this UI and nothing else.
            err.MarkupLine($"[bold]UI[/] {Markup.Escape(host.PageUri.ToString())}");
            err.MarkupLine("[grey]Ctrl+C stops the run and its sub-agents.[/]");
            if (run.TapeOptions.Ui.OpenBrowser)
            {
                OpenBrowser(host.PageUri, err);
            }

            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                e.Cancel = true;
                stopped.TrySetResult();
            };
            System.Console.CancelKeyPress += onCancel;
            try
            {
                await stopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                System.Console.CancelKeyPress -= onCancel;
            }

            err.MarkupLine("[grey]stopping...[/]");
        }

        return 0;
    }

    private static void OpenBrowser(Uri page, IAnsiConsole err)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(page.ToString()) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            err.MarkupLine($"[grey]Could not open a browser ({Markup.Escape(ex.Message)}); open the address above.[/]");
        }
    }
}
