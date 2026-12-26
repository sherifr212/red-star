using RedStar.Agent.Configuration;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Terminal;
using RedStar.Agent.Tools;
using RedStar.Base;

using Spectre.Console;

namespace RedStar.Agent.Commands;

/// <summary>
/// Everything one run of the parent agent needs, built the same way for the console (<see cref="AgentCommand"/>) and
/// the web UI (<see cref="UiCommand"/>): configuration, the tape session, the provider, the workspace tools, the
/// sub-agent pool and the runner. Disposing it shuts every live sub-agent down.
/// </summary>
internal sealed class AgentRun : IAsyncDisposable
{
    private readonly RemoteAgentConnector? _remoteAgents;
    private readonly ClaudeCodeAgentConnector? _claudeCodeForDispose;

    private AgentRun(
        RedStar.Base.RedStarOptions options, TapeAgentOptions tapeOptions, ITapeStore store, TapeSession session, ProviderAgent provider,
        AgentRole role, WorkspaceTools? workspace, SubAgentPool? pool, TapeTools tools, TapeAgentRunner runner,
        ClaudeCodeAgentConnector? claudeCode, RemoteAgentConnector? remoteAgents)
    {
        Options = options;
        TapeOptions = tapeOptions;
        Store = store;
        Session = session;
        Provider = provider;
        Role = role;
        Workspace = workspace;
        Pool = pool;
        Tools = tools;
        Runner = runner;
        ClaudeCode = claudeCode;
        _remoteAgents = remoteAgents;
        _claudeCodeForDispose = claudeCode; // keep a typed ref so IDisposable is called if ClaudeCodeAgentConnector ever grows resources
    }

    public RedStar.Base.RedStarOptions Options { get; }

    public TapeAgentOptions TapeOptions { get; }

    public ITapeStore Store { get; }

    public TapeSession Session { get; }

    public ProviderAgent Provider { get; }

    public AgentRole Role { get; }

    /// <summary>The parent's workspace tools; null when none are available.</summary>
    public WorkspaceTools? Workspace { get; }

    public SubAgentPool? Pool { get; }

    public TapeTools Tools { get; }

    public TapeAgentRunner Runner { get; }

    public ClaudeCodeAgentConnector? ClaudeCode { get; }

    /// <summary>
    /// Builds the run, or prints why it can't start to <paramref name="err"/> and returns null.
    /// </summary>
    /// <param name="subAgentObserver">Watches the sub-agents besides the console log (the UI); null for none.</param>
    public static async Task<AgentRun?> StartAsync(
        ProviderAgentBuilder providerAgentBuilder, AgentOverrides overrides, IAnsiConsole err, ISubAgentObserver? subAgentObserver,
        CancellationToken cancellationToken)
    {
        RedStar.Base.RedStarOptions options;
        TapeAgentOptions tapeOptions;
        try
        {
            (options, tapeOptions) = AgentOptionsFactory.Build(overrides);
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return null;
        }

        ITapeStore store = tapeOptions.Ephemeral ? new InMemoryTapeStore() : new JsonlTapeStore(tapeOptions.ResolveTapeDirectory());
        TapeSession session;
        WorkspaceTools? workspace;
        try
        {
            session = new TapeSession(store, tapeOptions.Session);
            var available = AgentCommand.AvailableTools(tapeOptions);
            workspace = available.Count == 0 ? null : new WorkspaceTools(new Workspace(Environment.CurrentDirectory), available, tapeOptions.Tools);
        }
        catch (ArgumentException ex)
        {
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return null;
        }

        var role = tapeOptions.Orchestrate ? AgentRole.Orchestrator : AgentRole.Solo;
        var instructions = AgentInstructions.Build(tapeOptions.SystemPrompt, tapeOptions.AllowCrossSessionQuery, role, workspace?.Granted);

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
            // Build from the canonical per-provider properties so we don't need a hand-rolled switch that
            // has to be updated whenever a new provider gains a key variable.
            var providerKeyVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [AgentNames.Kilo] = options.Agents.Kilo.ApiKeyEnvironmentVariable,
                [AgentNames.IBMBob] = options.Agents.IBMBob.ApiKeyEnvironmentVariable,
            };
            providerKeyVars.TryGetValue(options.Agent, out var keyVariable);
            if (!string.IsNullOrWhiteSpace(keyVariable))
            {
                // Names the variable only; its value is never printed.
                err.MarkupLine(
                    $"[grey]The {Markup.Escape(options.Agent)} key may also come from the {Markup.Escape(keyVariable.Trim())} " +
                    $"environment variable (RedStar:Agents:{Markup.Escape(options.Agent)}:ApiKeyEnvironmentVariable).[/]");
            }

            if (string.Equals(options.Agent, AgentNames.ClaudeCode, StringComparison.OrdinalIgnoreCase))
            {
                // The default provider, so this may be the first thing a new user sees: say there are others.
                var others = AgentOptionsFactory.SupportedAgents.Where(a => a != AgentNames.ClaudeCode);
                err.MarkupLine($"[grey]To run without Claude Code, pick another provider with --agent or TapeAgent:DefaultProvider: {string.Join(", ", others)}.[/]");
            }

            return null;
        }

        RemoteAgentConnector? remoteAgents = null;
        ClaudeCodeAgentConnector? claudeCode = null;
        IRemoteAgentConnector? externalAgents = null;
        try
        {
            if (role == AgentRole.Orchestrator)
            {
                remoteAgents = tapeOptions.RemoteAgents.Count > 0 ? new RemoteAgentConnector(tapeOptions.RemoteAgents) : null;
                claudeCode = AgentCommand.ClaudeCode(tapeOptions, options);
                externalAgents = remoteAgents is null && claudeCode is null ? null : new CompositeAgentConnector([remoteAgents, claudeCode]);
            }
        }
        catch (ArgumentException ex)
        {
            remoteAgents?.Dispose();
            err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return null;
        }

        // Each task names the provider, model and tools its sub-agent gets: nothing is inherited from the orchestrator.
        // Pass the orchestrator's hidden-key lists so each child's environment is pre-scrubbed before it starts.
        var launcher = role == AgentRole.Orchestrator
            ? new ProcessSubAgentLauncher(
                hiddenEnvironmentVariables: tapeOptions.Tools.HiddenEnvironmentVariables,
                hiddenEnvironmentValues: tapeOptions.Tools.HiddenEnvironmentValues)
            : null;
        var pool = role == AgentRole.Orchestrator
            ? new SubAgentPool(
                launcher!,
                store,
                () => session.Current.Name,
                AgentCommand.SubAgentOptions(tapeOptions) with
                {
                    Host = $"{provider.Provider} {provider.Model}",
                    GrantableTools = workspace?.Granted ?? [],
                },
                ConsoleRunObserver.SubAgentLog,
                externalAgents,
                subAgentObserver)
            : null;

        var tools = new TapeTools(
            session, tapeOptions.AllowCrossSessionQuery, pool is null ? null : new SubAgentTools(pool), workspace, plan: role == AgentRole.Orchestrator);
        var runner = new TapeAgentRunner(provider.Agent, session, tools, tapeOptions);
        return new AgentRun(options, tapeOptions, store, session, provider, role, workspace, pool, tools, runner, claudeCode, remoteAgents);
    }

    public void PrintBanner(IAnsiConsole err)
    {
        var tape = TapeOptions;
        var where = tape.Ephemeral ? "memory (ephemeral)" : Store is JsonlTapeStore jsonl ? jsonl.RootDirectory : "?";
        err.MarkupLine(
            $"[bold red]RedStar agent[/] · [bold]{Markup.Escape(Provider.Provider)}[/] {Markup.Escape(Provider.Model)} " +
            $"[grey]({Markup.Escape(Provider.Endpoint)})[/]");
        err.MarkupLine(
            $"[grey]tape[/] {Markup.Escape(Session.Current.Name)} [grey]in[/] {Markup.Escape(where)} " +
            $"[grey]· budget ~{tape.ContextBudgetTokens} tokens · auto-handoff {(tape.AutoHandoff ? "on" : "off")} · max {tape.MaxStepsPerRun} steps[/]");
        err.MarkupLine(
            Workspace is not null
                ? $"[grey]workspace[/] {Markup.Escape(Workspace.Workspace.Root)} [grey]· tools {Markup.Escape(string.Join(", ", Workspace.Granted))} · no approvals (bypass)[/]"
                : "[grey]workspace tools: none (TapeAgent:Tools:Available)[/]");
        err.MarkupLine(
            Pool is not null
                ? $"[grey]orchestrator: delegates to up to {tape.MaxSubAgents} sub-agents, each on the provider, model and tools its task names · " +
                  $"replies capped at {tape.SubAgentReplyMaxChars} chars" +
                  (Pool.RemoteAgents.Count > 0 ? $" · external agents: {Markup.Escape(string.Join(", ", Pool.RemoteAgents.Select(a => a.Name)))}" : "") + "[/]"
                : "[grey]solo agent (TapeAgent:Orchestrate is off)[/]");
        if (ClaudeCode is not null)
        {
            var cli = ClaudeCode.EffectiveOptions;
            err.MarkupLine(
                $"[grey]Claude Code sub-agent: {Markup.Escape(cli.CliPath)} · tools {Markup.Escape(string.Join(", ", cli.AllowedTools))} · " +
                $"in {Markup.Escape(cli.WorkingDirectory)}[/]");
        }
        else if (Pool is not null && tape.ClaudeCode.Enabled)
        {
            err.MarkupLine("[grey]Claude Code sub-agent: off (the claude CLI was not found; see RedStar:Agents:ClaudeCode:CliPath)[/]");
        }

        if (Provider.ModelNote is { Length: > 0 } note)
        {
            err.MarkupLine($"[grey]{Markup.Escape(note)}[/]");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Pool is not null)
        {
            await Pool.DisposeAsync().ConfigureAwait(false);
        }

        _remoteAgents?.Dispose();
        // ClaudeCodeAgentConnector currently holds only in-memory data, but implementing IDisposable here
        // ensures that any future resource additions (HTTP clients, background tasks) are cleaned up.
        (_claudeCodeForDispose as IDisposable)?.Dispose();
    }
}
