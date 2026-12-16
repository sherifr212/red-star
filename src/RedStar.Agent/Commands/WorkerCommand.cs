using System.ComponentModel;
using System.Text;

using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

/// <summary>
/// Settings of the hidden <c>worker</c> command. Like the main command it takes only the provider and its model:
/// the orchestrator passes the ones the sub-agent's task names (never its own), and everything else comes from the
/// same configuration (the sub-agent's tape name arrives as the <c>TapeAgent__Session</c> environment variable).
/// </summary>
internal sealed class WorkerSettings : CommandSettings
{
    [CommandOption("--agent")]
    [Description("Model provider (set by the orchestrator).")]
    public string? Agent { get; set; }

    [CommandOption("-m|--model")]
    [Description("The provider's model id (set by the orchestrator).")]
    public string? Model { get; set; }
}

/// <summary>
/// <c>redstar-agent worker</c>: a sub-agent process, started by an orchestrator (<see cref="ProcessSubAgentLauncher"/>),
/// never by hand. It serves one <see cref="SubAgentWorker"/> as an A2A agent on a loopback port
/// (<see cref="SubAgentHost"/>), announces the endpoint on stdout, and runs until its stdin closes.
/// </summary>
/// <remarks>
/// <c>Console.Out</c> is redirected to stderr before anything else runs, so the endpoint announcement is the only
/// thing that ever reaches stdout. Ctrl+C is ignored: the orchestrator owns this process's lifetime (it closes stdin,
/// or kills it). The endpoint requires the token the orchestrator put in
/// <see cref="SubAgentA2A.TokenEnvironmentVariable"/>; without one the worker refuses to start. A sub-agent never
/// orchestrates, whatever <c>TapeAgent:Orchestrate</c> says, so delegation is one level deep.
/// </remarks>
internal sealed class WorkerCommand(ProviderAgentBuilder providerAgentBuilder) : AsyncCommand<WorkerSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, WorkerSettings settings, CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var announce = new StreamWriter(System.Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        var lifetime = System.Console.OpenStandardInput();
        System.Console.SetError(new StreamWriter(System.Console.OpenStandardError(), utf8) { AutoFlush = true }); // the parent reads UTF-8
        System.Console.SetOut(System.Console.Error);
        System.Console.CancelKeyPress += (_, e) => e.Cancel = true;

        var err = System.Console.Error;
        try
        {
            var token = Environment.GetEnvironmentVariable(SubAgentA2A.TokenEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException($"the worker is started by an orchestrator, which sets {SubAgentA2A.TokenEnvironmentVariable}.");
            }

            var (options, tapeOptions) = AgentOptionsFactory.Build(new AgentOverrides(settings.Agent, settings.Model));
            ITapeStore store = tapeOptions.Ephemeral ? new InMemoryTapeStore() : new JsonlTapeStore(tapeOptions.ResolveTapeDirectory());
            var session = new TapeSession(store, tapeOptions.Session);
            var tools = new TapeTools(session, tapeOptions.AllowCrossSessionQuery, workspace: GrantedTools(tapeOptions));
            var instructions = AgentInstructions.Build(
                tapeOptions.SystemPrompt, tapeOptions.AllowCrossSessionQuery, AgentRole.SubAgent, tools.Workspace?.Granted);
            var provider = await providerAgentBuilder.BuildAsync(options, instructions, CancellationToken.None).ConfigureAwait(false);

            var runner = new TapeAgentRunner(provider.Agent, session, tools, tapeOptions);
            var worker = new SubAgentWorker(
                runner,
                tapeOptions.SubAgentReplyMaxChars,
                SubAgentWorker.HeartbeatFor(TimeSpan.FromSeconds(Math.Max(10, tapeOptions.SubAgentIdleTimeoutSeconds))));
            await using var host = await SubAgentHost.StartAsync(
                worker,
                new SubAgentCardInfo($"redstar sub-agent {session.Current.Name}", $"A RedStar tape agent on {provider.Provider} {provider.Model}."),
                token.Trim()).ConfigureAwait(false);
            await err.WriteLineAsync(
                $"sub-agent on {provider.Provider} {provider.Model} · tape {session.Current.Name} · tools {(tools.Workspace is { } w ? string.Join(", ", w.Granted) : "none")} · {host.Endpoint}")
                .ConfigureAwait(false);
            await announce.WriteLineAsync(SubAgentA2A.EndpointAnnouncement + host.Endpoint).ConfigureAwait(false);

            // Serve until the orchestrator closes our stdin (or dies, which closes it too).
            var buffer = new byte[256];
            while (await lifetime.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0)
            {
            }

            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException or IOException)
        {
            // The orchestrator sees the process exit before announcing an endpoint and reports this stderr line as the reason.
            await err.WriteLineAsync($"sub-agent failed to start: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    /// The workspace tools the orchestrator granted this sub-agent when it spawned it
    /// (<see cref="SubAgentA2A.ToolsEnvironmentVariable"/>), in the directory it was started in; null for none.
    /// </summary>
    /// <remarks>A grant can only name tools the configuration makes available, the same check the orchestrator ran.</remarks>
    internal static WorkspaceTools? GrantedTools(TapeAgentOptions tapeOptions, string? grant = null)
    {
        grant ??= Environment.GetEnvironmentVariable(SubAgentA2A.ToolsEnvironmentVariable) ?? "";
        var names = grant.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0)
        {
            return null;
        }

        var available = AgentCommand.AvailableTools(tapeOptions);
        return new WorkspaceTools(new Workspace(Environment.CurrentDirectory), WorkspaceTools.Normalize(names, [.. available]), tapeOptions.Tools);
    }
}
