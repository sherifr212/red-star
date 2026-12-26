using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Agent.Runtime;
using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;

namespace RedStar.Agent.Orchestration;

/// <summary>
/// The built-in Claude Code sub-agent: the <c>claude</c> CLI, offered under <see cref="ClaudeCodeSubAgentOptions.Name"/>
/// next to the configured external agents. Each sub-agent is one Claude Code session; each turn is one
/// <c>claude --print</c> run (<c>--resume</c> for a follow-up), driven through RedStar.Base's
/// <see cref="ClaudeCodeChatClient"/> wrapped in MAF's <see cref="ChatClientAgent"/>.
/// </summary>
/// <remarks>
/// <para><b>Why not over A2A, and why not MAF's harness.</b> The <c>claude</c> CLI speaks its own stream-json, not
/// A2A, and Microsoft Agent Framework has no Claude Code agent (its <c>Microsoft.Agents.AI.Anthropic</c> is the
/// Messages API, its <c>HarnessAgent</c> an in-process agent over an <c>IChatClient</c> that runs its own tool loop
/// and history). So this is a sub-agent with its own connection type, reusing the CLI driver the <c>redstar</c> CLI
/// already has. To the pool it is an external agent: no tape, an id from the same sequence, the same brief, reply
/// backstop and follow-ups.</para>
/// <para><b>What comes back.</b> With partial messages on, Claude's text deltas include its narration between tool
/// calls ("I'll read the file..."), so they are streamed to the orchestrator's observers as activity (the user sees
/// them), never used as the reply. The reply is the final <c>result</c> line's text: exactly Claude's last message.
/// Each <c>tool_use</c> becomes a progress note (<c>→ Read</c>) and a tool-call activity. A run that ends in a Claude
/// error (budget, permissions, a CLI failure) fails only that turn: the session can still be resumed.</para>
/// </remarks>
/// <remarks>
/// Implements <see cref="IDisposable"/> so <see cref="AgentRun"/> can call <c>Dispose</c> for forward
/// compatibility. Currently no disposable resources are held directly by this class; they live in each
/// <see cref="Connection"/> and are released there.
/// </remarks>
internal sealed class ClaudeCodeAgentConnector : IRemoteAgentConnector, IDisposable
{
    private readonly ClaudeCodeAgentOptions _cli;
    private readonly string _name;
    private readonly Func<ClaudeCodeAgentOptions, string, IClaudeCodeProcessRunner> _createRunner;

    /// <param name="subAgent">The sub-agent's settings (<c>TapeAgent:ClaudeCode</c>).</param>
    /// <param name="cli">The CLI's settings (<c>RedStar:Agents:ClaudeCode</c>).</param>
    /// <param name="cliPath">The CLI's resolved path (<see cref="FindCli"/>).</param>
    /// <param name="createRunner">Starts a session's CLI driver; tests script it. Null for a per-turn <c>claude</c> process.</param>
    public ClaudeCodeAgentConnector(
        ClaudeCodeSubAgentOptions subAgent, ClaudeCodeAgentOptions cli, string cliPath,
        Func<ClaudeCodeAgentOptions, string, IClaudeCodeProcessRunner>? createRunner = null)
    {
        ArgumentNullException.ThrowIfNull(subAgent);
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        _name = string.IsNullOrWhiteSpace(subAgent.Name) ? ClaudeCodeSubAgentOptions.DefaultName : subAgent.Name.Trim();
        List<string> allowedTools = subAgent.AllowedTools.Count > 0 ? [.. subAgent.AllowedTools] : [.. ClaudeCodeSubAgentOptions.ReadOnlyTools];
        _cli = cli with
        {
            CliPath = cliPath,
            ProcessMode = ClaudeCodeProcessModes.PerTurn,
            WorkingDirectory = subAgent.WorkingDirectory.Trim() is { Length: > 0 } directory
                ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory))
                : Environment.CurrentDirectory,
            AllowedTools = allowedTools,
            StrictMcpConfig = cli.StrictMcpConfig || !allowedTools.Any(IsMcpTool),
            DisallowedTools = [.. cli.DisallowedTools],
            PermissionMode = subAgent.PermissionMode.Trim() is { Length: > 0 } mode ? mode : cli.PermissionMode,
            MaxBudgetUsd = subAgent.MaxBudgetUsd ?? cli.MaxBudgetUsd,
        };
        _createRunner = createRunner ?? ((options, modelId) => new PerTurnClaudeCodeProcessRunner(options, modelId));
        var description = subAgent.Description.Trim() is { Length: > 0 } configured
            ? configured
            : $"Claude Code, a coding agent with its own tools ({string.Join(", ", _cli.AllowedTools)}) working in {_cli.WorkingDirectory}; " +
              "give it work on those files";
        Agents = [new RemoteAgentInfo(_name, description, ModelHint)];
    }

    public void Dispose() { } // no owned resources today; here for forward compatibility (see remarks above)

    /// <summary>Whether <paramref name="tool"/> names an MCP server's tool (<c>mcp__server__tool</c>, or a whole server).</summary>
    /// <remarks>
    /// A sub-agent loads MCP servers only when its allowed tools name one of theirs. It runs unattended with an
    /// explicit tool list, so it can't use any other MCP tool, and the user's servers and claude.ai connectors would
    /// only add their long instructions and OAuth notices to its context mid-turn, which was enough to make haiku
    /// misreport a number it had just read correctly (see <see cref="ClaudeCodeAgentOptions.StrictMcpConfig"/>).
    /// </remarks>
    internal static bool IsMcpTool(string tool) => tool.Trim().StartsWith("mcp__", StringComparison.OrdinalIgnoreCase);

    /// <summary>What the orchestrator is told a Claude Code task's <c>model</c> may be.</summary>
    public static string ModelHint =>
        $"a Claude model alias ({string.Join(", ", ClaudeCodeModelsClient.KnownModelAliases)}) or a full Claude model id";

    public IReadOnlyList<RemoteAgentInfo> Agents { get; }

    /// <summary>The CLI settings each session runs with (the sub-agent's settings over the CLI's).</summary>
    public ClaudeCodeAgentOptions EffectiveOptions => _cli;

    /// <param name="name">The sub-agent's name.</param>
    /// <param name="model">The task's model: the orchestrator always names one (see <see cref="ModelHint"/>).</param>
    /// <param name="cancellationToken">Unused: connecting starts nothing; the first turn starts <c>claude</c>.</param>
    public Task<ISubAgentConnection> ConnectAsync(string name, string model, CancellationToken cancellationToken)
    {
        if (!string.Equals(name?.Trim(), _name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"No external agent '{name}'. Configured: {_name}.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var runner = _createRunner(_cli with { DefaultModel = model.Trim() }, model.Trim());
        var agent = new ClaudeCodeChatClient(runner).AsAIAgent(new ChatClientAgentOptions
        {
            Name = _name,
            ChatOptions = new ChatOptions { Instructions = AgentInstructions.ClaudeCodeSubAgent },
        });
        return Task.FromResult<ISubAgentConnection>(new Connection(agent, runner, _cli with { DefaultModel = model.Trim() }));
    }

    /// <summary>
    /// The CLI's full path: <paramref name="cliPath"/> itself when it is a path to a file, else the first match on
    /// <paramref name="path"/> (PATH by default), trying each <c>PATHEXT</c> extension on Windows. Null when absent.
    /// </summary>
    /// <remarks>
    /// The plain name <c>claude</c> is also looked for in <c>~/.local/bin</c>, after PATH: Claude Code's native installer
    /// puts it there and, on Windows, leaves adding that folder to PATH to the user.
    /// </remarks>
    /// <param name="cliPath">A name or a path; blank means <c>claude</c>.</param>
    /// <param name="path">Replaces PATH, for tests; the home folder is then searched only when <paramref name="home"/> is given.</param>
    /// <param name="pathExtensions">Replaces <c>PATHEXT</c>, for tests.</param>
    /// <param name="home">Replaces the user's home folder, for tests.</param>
    public static string? FindCli(string? cliPath, string? path = null, string? pathExtensions = null, string? home = null)
    {
        var name = string.IsNullOrWhiteSpace(cliPath) ? "claude" : Environment.ExpandEnvironmentVariables(cliPath.Trim());
        var extensions = OperatingSystem.IsWindows() && !Path.HasExtension(name)
            ? (pathExtensions ?? Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        string[] candidates = [name, .. extensions.Select(e => name + e)];

        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        }

        home ??= path is null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "";
        string[] installed = home.Length > 0 && string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
            ? [Path.Combine(home, ".local", "bin")]
            : [];
        return (path ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(installed)
            .SelectMany(directory => candidates.Select(candidate => SafeCombine(directory, candidate)))
            .FirstOrDefault(file => file is not null && File.Exists(file));
    }

    private static string? SafeCombine(string directory, string file)
    {
        try
        {
            return Path.Combine(directory.Trim('"'), file);
        }
        catch (ArgumentException)
        {
            return null; // a malformed PATH entry
        }
    }

    private sealed class Connection(AIAgent agent, IClaudeCodeProcessRunner runner, ClaudeCodeAgentOptions cli) : ISubAgentConnection
    {
        /// <summary>
        /// Cancelled by <see cref="Kill"/> so the in-flight <c>claude</c> process receives a stop signal even
        /// when the pool kills the connection outside the normal cancellation flow (eviction, disposal, timeout
        /// without an already-fired outer token). The token is linked into <see cref="AIAgent.RunStreamingAsync"/>
        /// via <see cref="KillToken"/>; <see cref="PerTurnClaudeCodeProcessRunner"/> registers it to kill the
        /// subprocess. The source is disposed in <see cref="DisposeAsync"/> once the runner has finished.
        /// </summary>
        private readonly CancellationTokenSource _killSource = new();

        public AIAgent Agent { get; } = agent;

        /// <summary>Token to pass as the cancellation token for the turn; cancelled by <see cref="Kill"/>.</summary>
        public CancellationToken KillToken => _killSource.Token;

        public int? ProcessId => null; // a new claude process per turn

        public string Diagnostics => $"Claude Code CLI {cli.CliPath}, model {cli.DefaultModel}, in {cli.WorkingDirectory}";

        /// <summary>
        /// Signals the in-flight <c>claude</c> process to stop. <see cref="PerTurnClaudeCodeProcessRunner"/>
        /// registers the cancellation token to kill the subprocess, so this is effective even when the pool's
        /// outer turn token has not been cancelled (eviction, disposal, or a mid-turn pool shutdown).
        /// </summary>
        public void Kill()
        {
            try { _killSource.Cancel(); } catch (ObjectDisposedException) { }
        }

        public SubAgentUpdate Classify(AgentResponseUpdate update)
        {
            var line = update.RawRepresentation is ChatResponseUpdate { RawRepresentation: string raw }
                ? ClaudeCodeStreamJsonParser.TryParseLine(raw)
                : null;
            return line switch
            {
                { Result: { } result } => new(SubAgentUpdateKind.Final, result.ResultText ?? ""),
                { ToolUseName: { Length: > 0 } tool } => new(
                    SubAgentUpdateKind.Progress, "→ " + tool, Activity: new SubAgentActivity(SubAgentActivityTypes.ToolCall, "", ToolName: tool)),
                { TextDelta: { Length: > 0 } delta } => new(
                    SubAgentUpdateKind.Progress, "", Activity: new SubAgentActivity(SubAgentActivityTypes.Text, delta)),
                _ => new(SubAgentUpdateKind.Progress, ""), // anything else: liveness only
            };
        }

        /// <summary>
        /// Links <paramref name="poolToken"/> with <see cref="KillToken"/> so that either cancellation or a
        /// direct <see cref="Kill"/> call stops the in-flight <c>claude</c> subprocess.
        /// </summary>
        public CancellationToken TurnToken(CancellationToken poolToken) =>
            CancellationTokenSource.CreateLinkedTokenSource(poolToken, KillToken).Token;

        public string? TurnFailure(Exception exception) =>
            exception is ClaudeCodeProcessException failure
                ? $"Claude Code's run failed: {FirstLine(failure.Message)}"
                : null;

        public async ValueTask DisposeAsync()
        {
            await runner.DisposeAsync().ConfigureAwait(false);
            _killSource.Dispose();
        }

        private static string FirstLine(string text)
        {
            var line = text.Trim().Split('\n', 2)[0].Trim();
            return line.Length <= 500 ? line : line[..500];
        }
    }
}

/// <summary>Several <see cref="IRemoteAgentConnector"/>s as one: the configured A2A agents and the built-in ones.</summary>
internal sealed class CompositeAgentConnector : IRemoteAgentConnector
{
    private readonly Dictionary<string, IRemoteAgentConnector> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <exception cref="ArgumentException">Two connectors offer the same agent name.</exception>
    public CompositeAgentConnector(IEnumerable<IRemoteAgentConnector?> connectors)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        var agents = new List<RemoteAgentInfo>();
        foreach (var connector in connectors.OfType<IRemoteAgentConnector>())
        {
            foreach (var agent in connector.Agents)
            {
                if (!_byName.TryAdd(agent.Name, connector))
                {
                    throw new ArgumentException(
                        $"The agent name '{agent.Name}' is used twice (TapeAgent:RemoteAgents and TapeAgent:ClaudeCode:Name must differ).");
                }

                agents.Add(agent);
            }
        }

        Agents = agents;
    }

    public IReadOnlyList<RemoteAgentInfo> Agents { get; }

    public Task<ISubAgentConnection> ConnectAsync(string name, string model, CancellationToken cancellationToken) =>
        _byName.TryGetValue(name?.Trim() ?? "", out var connector)
            ? connector.ConnectAsync(name!, model, cancellationToken)
            : throw new ArgumentException($"No external agent '{name}'. Configured: {string.Join(", ", Agents.Select(a => a.Name))}.");
}
