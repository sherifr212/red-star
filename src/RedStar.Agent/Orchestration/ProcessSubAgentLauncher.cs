using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

using A2A;

using Microsoft.Agents.AI;
using Microsoft.Agents.AI.A2A;

using RedStar.Base;

namespace RedStar.Agent.Orchestration;

/// <summary>A connected sub-agent: the A2A client for it plus lifetime control.</summary>
internal interface ISubAgentConnection : IAsyncDisposable
{
    /// <summary>MAF's A2A client for the sub-agent.</summary>
    AIAgent Agent { get; }

    /// <summary>The OS process id, when the sub-agent is a local process (for markers only).</summary>
    int? ProcessId { get; }

    /// <summary>What to tell the user when the sub-agent fails: exit code and last stderr lines, or its URL.</summary>
    string Diagnostics { get; }

    /// <summary>
    /// Abandons the sub-agent's work at once (timeout, cancellation, a broken turn): kills a local process, or asks an
    /// external A2A agent to cancel its running task. Never throws, never waits.
    /// </summary>
    void Kill();

    /// <summary>What one streamed update means. A2A agents use <see cref="SubAgentUpdate.Classify"/>.</summary>
    SubAgentUpdate Classify(AgentResponseUpdate update) => SubAgentUpdate.Classify(update);

    /// <summary>
    /// The reason, when <paramref name="exception"/> means only this turn failed and the sub-agent can take a
    /// follow-up; null when the sub-agent itself is lost (the default: an A2A agent reports a failed turn as a
    /// failed task instead of throwing).
    /// </summary>
    string? TurnFailure(Exception exception) => null;

    /// <summary>
    /// Returns a token that is cancelled when <paramref name="poolToken"/> is cancelled OR when <see cref="Kill"/>
    /// is called. Use it as the cancellation token for <c>RunStreamingAsync</c> so that <see cref="Kill"/> can
    /// stop an in-flight turn even when the pool's own token has not been cancelled. The default implementation
    /// returns <paramref name="poolToken"/> unchanged (suitable for process-based connections, where
    /// <see cref="Kill"/> sends SIGTERM/TerminateProcess directly).
    /// </summary>
    CancellationToken TurnToken(CancellationToken poolToken) => poolToken;
}

/// <summary>Starts local sub-agents. Production starts child processes; tests host workers in memory.</summary>
/// <remarks>
/// If a launcher implementation does NOT support tool grants (e.g. in-memory test launchers), it must override
/// <see cref="SupportsTools"/> to return <see langword="false"/>. The default <see cref="LaunchAsync"/> overload
/// with an <c>IReadOnlyList&lt;string&gt; tools</c> parameter throws for any non-empty grant, so an implementation
/// that accepts grants must also override that overload. Always check <see cref="SupportsTools"/> at startup
/// before passing any grants rather than relying on a runtime exception.
/// </remarks>
internal interface ISubAgentLauncher
{
    /// <summary>
    /// Whether this launcher accepts a non-empty <c>tools</c> list in <see cref="LaunchAsync"/>. Defaults to
    /// <see langword="true"/> (overridden to <see langword="false"/> by implementations that cannot forward
    /// grants, e.g. the in-memory test launcher). Check this before passing any grants.
    /// </summary>
    bool SupportsTools => true;

    /// <summary>Starts a sub-agent that records to <paramref name="tapeName"/>, on the task's provider and model, and connects to it.</summary>
    Task<ISubAgentConnection> LaunchAsync(string tapeName, string provider, string model, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a sub-agent with the workspace tools its orchestrator grants it (fixed for its life). A launcher that
    /// can't grant tools (<see cref="SupportsTools"/> is <see langword="false"/>) refuses any non-empty list.
    /// <para><b>Implementations that support grants must override this.</b> The default throws for a non-empty list;
    /// it does not call the overload above.</para>
    /// </summary>
    Task<ISubAgentConnection> LaunchAsync(
        string tapeName, string provider, string model, IReadOnlyList<string> tools, CancellationToken cancellationToken) =>
        tools.Count == 0
            ? LaunchAsync(tapeName, provider, model, cancellationToken)
            : throw new InvalidOperationException("This launcher cannot grant workspace tools; check SupportsTools before passing a non-empty grant.");
}

/// <summary>
/// Starts each sub-agent as a child process of this same executable, running the hidden <c>worker</c> command
/// (<c>redstar-agent worker --agent &lt;provider&gt; --model &lt;model&gt;</c>), and connects to the A2A endpoint it
/// announces on stdout.
/// </summary>
/// <remarks>
/// <para>The child reads the same <c>appsettings*.json</c> and inherits the environment, so it uses the same
/// provider settings and the same <c>TapeAgent:*</c> settings (tape directory, <c>Ephemeral</c>, ...). It gets
/// the provider and model its task names as flags (<see cref="LaunchAsync"/>'s <c>provider</c> and <c>model</c>):
/// a sub-agent never inherits the orchestrator's, and the flags override any <c>DefaultProvider</c> or
/// <c>DefaultModel</c> in the shared configuration. Its tape name goes in as <c>TapeAgent__Session</c>, the ordinary config
/// key, so every sub-agent records to its own tape and "one process per tape" still holds. A fresh random token in
/// <see cref="SubAgentA2A.TokenEnvironmentVariable"/> guards its endpoint.</para>
/// <para>Stdin carries nothing but the child's lifetime: the child exits when it closes, so it can't outlive an
/// orchestrator that dies, and <see cref="IAsyncDisposable.DisposeAsync"/> closes it for a clean shutdown. The
/// child ignores Ctrl+C; the orchestrator kills it when a turn is cancelled.</para>
/// <para>Each child gets its own <see cref="HttpClient"/> (not the factory's): it carries that child's token, has no
/// overall timeout (the pool's idle timeout bounds a turn) and bypasses any proxy, since the endpoint is
/// loopback.</para>
/// <para>The orchestrator always starts its own executable. <paramref name="executablePath"/> and
/// <paramref name="environment"/> exist for hosts that are not <c>redstar-agent</c> itself -- the process tests, whose
/// process is <c>testhost</c> -- to name the RedStar executable and add settings for its children.</para>
/// <para><b>Key scrubbing.</b> <paramref name="hiddenEnvironmentVariables"/> and <paramref name="hiddenEnvironmentValues"/>
/// (from the orchestrator's <see cref="Configuration.WorkspaceToolOptions"/>) are used to strip provider key
/// variables from the child's inherited environment before the child starts, so a key that lives in an ambient
/// variable of any name (e.g. <c>KILO_PAT_KEY</c>) cannot be echoed by the child's <c>shell_run</c>. The child
/// then rebuilds its own lists from its own config, completing the guarantee.</para>
/// </remarks>
/// <param name="executablePath">The RedStar executable to start (an apphost, or an app <c>.dll</c> run through the
/// <c>dotnet</c> muxer); null for this process's own.</param>
/// <param name="environment">Extra environment variables for every child, on top of the inherited ones; null for none.</param>
/// <param name="hiddenEnvironmentVariables">Provider key variable names to strip from each child's environment.</param>
/// <param name="hiddenEnvironmentValues">Provider key values: any variable whose value matches one is also stripped.</param>
internal sealed class ProcessSubAgentLauncher(
    string? executablePath = null, IReadOnlyDictionary<string, string?>? environment = null,
    IReadOnlyList<string>? hiddenEnvironmentVariables = null, IReadOnlyList<string>? hiddenEnvironmentValues = null) : ISubAgentLauncher
{
    public const string WorkerCommandName = "worker";

    /// <summary>How long a child may take to start listening (building the provider may list models first).</summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(90);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public Task<ISubAgentConnection> LaunchAsync(string tapeName, string provider, string model, CancellationToken cancellationToken) =>
        LaunchAsync(tapeName, provider, model, [], cancellationToken);

    public async Task<ISubAgentConnection> LaunchAsync(
        string tapeName, string provider, string model, IReadOnlyList<string> tools, CancellationToken cancellationToken)
    {
        var (processPath, entryAssemblyPath) = ResolveExecutable(executablePath);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var startInfo = BuildStartInfo(processPath, entryAssemblyPath, provider, model,
            hiddenEnvironmentVariables, hiddenEnvironmentValues);

        // Apply caller-supplied extra variables (test overrides, provider environment) first; the fixed values below
        // are non-overridable and must be written last. The original mistake was writing TapeAgent__Session and the
        // token inside BuildStartInfo too: BuildStartInfo is a pure setup helper with no knowledge of a specific
        // launch; the non-overridable values belong here, once, after the override loop.
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            startInfo.Environment[name] = value;
        }

        // These three are written here and only here: after the override loop so no caller can replace them.
        startInfo.Environment["TapeAgent__Session"] = tapeName; // never overridable: one tape per child
        startInfo.Environment[SubAgentA2A.TokenEnvironmentVariable] = token;
        startInfo.Environment[SubAgentA2A.ToolsEnvironmentVariable] = string.Join(",", tools); // never inherited: only what this spawn grants
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The sub-agent process did not start.");
        var child = new ChildProcess(process);
        try
        {
            var endpoint = await child.ReadEndpointAsync(cancellationToken).ConfigureAwait(false);
            var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            child.Http = http;
#pragma warning disable MAAI001 // experimental in MAF 1.29; plain http is right for a loopback child we started
            var agentOptions = new A2AAgentOptions { Name = tapeName, AllowAgentCardHostsInsecureHttp = true };
#pragma warning restore MAAI001
            child.Agent = await new A2ACardResolver(endpoint, http).GetAIAgentAsync(
                [endpoint.Authority],
                agentOptions,
                http,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return child;
        }
        catch
        {
            child.Kill();
            await child.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The process to start and, when that is the <c>dotnet</c> muxer, the app <c>.dll</c> it runs.</summary>
    internal static (string ProcessPath, string? EntryAssemblyPath) ResolveExecutable(string? executablePath)
    {
        if (executablePath is null)
        {
            return (Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate this executable to start a sub-agent."),
                Assembly.GetEntryAssembly()?.Location);
        }

        if (!string.Equals(Path.GetExtension(executablePath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return (executablePath, null);
        }

        var muxer = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
        return (muxer, executablePath);
    }

    /// <remarks>
    /// Sets up the process, its arguments and its inherited environment. The fixed per-launch values
    /// (<c>TapeAgent__Session</c>, <c>REDSTAR_SUBAGENT_TOKEN</c>, <c>REDSTAR_SUBAGENT_TOOLS</c>) are intentionally
    /// NOT written here; they are written in <see cref="LaunchAsync"/> after the caller's override loop, so they
    /// are always non-overridable and never duplicated. If you add a new per-launch variable, add it there too.
    ///
    /// <para>Key scrubbing: any variable whose name is in <paramref name="hiddenVariables"/> or whose trimmed value
    /// is in <paramref name="hiddenValues"/> (and is at least <see cref="Tools.WorkspaceTools.MinHiddenValueLength"/>
    /// characters) is removed from the child's environment. This closes the gap where a key in an ambient variable
    /// of any name (e.g. <c>KILO_PAT_KEY</c>) survives into the child and can be echoed by its <c>shell_run</c>;
    /// the child's own <see cref="Configuration.AgentOptionsFactory.Build"/> then completes the guarantee by
    /// re-resolving its own provider keys.</para>
    /// </remarks>
    internal static ProcessStartInfo BuildStartInfo(
        string processPath, string? entryAssemblyPath, string provider, string model,
        IReadOnlyList<string>? hiddenVariables = null, IReadOnlyList<string>? hiddenValues = null)
    {
        var startInfo = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            WorkingDirectory = Environment.CurrentDirectory,
        };

        // Hosted by the dotnet muxer (`dotnet RedStar.Agent.dll`): the app's dll is the first argument.
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(entryAssemblyPath))
            {
                throw new InvalidOperationException("Running under 'dotnet' but the entry assembly's path is unknown.");
            }

            startInfo.ArgumentList.Add(entryAssemblyPath);
        }

        startInfo.ArgumentList.Add(WorkerCommandName);
        startInfo.ArgumentList.Add("--agent");
        startInfo.ArgumentList.Add(provider);
        if (!string.IsNullOrWhiteSpace(model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(model);
        }

        // Scrub provider keys from the inherited environment before the child starts. This prevents an ambient
        // variable of any name that holds a key value from being echoed by the child's shell_run before the
        // child's own AgentOptionsFactory can rebuild its own hidden-values list from config.
        var hiddenVarSet = new HashSet<string>(hiddenVariables ?? [], StringComparer.OrdinalIgnoreCase)
        {
            IBMBobAgentOptions.DefaultApiKeyEnvironmentVariable,
        };
        var minLen = Tools.WorkspaceTools.MinHiddenValueLength;
        var secretSet = new HashSet<string>(
            (hiddenValues ?? []).Where(v => v is not null).Select(v => v.Trim()).Where(v => v.Length >= minLen),
            StringComparer.Ordinal);
        foreach (var (name, value) in startInfo.Environment.ToList())
        {
            if (name.StartsWith("RedStar__", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("REDSTAR_", StringComparison.OrdinalIgnoreCase)
                || hiddenVarSet.Contains(name)
                || (value is not null && secretSet.Contains(value.Trim())))
            {
                startInfo.Environment.Remove(name);
            }
        }

        return startInfo;
    }

    private sealed class ChildProcess : ISubAgentConnection
    {
        private const int DiagnosticLines = 20;

        private readonly Process _process;
        private readonly Queue<string> _stderr = new();

        public ChildProcess(Process process)
        {
            _process = process;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    return;
                }

                lock (_stderr)
                {
                    _stderr.Enqueue(e.Data);
                    while (_stderr.Count > DiagnosticLines)
                    {
                        _stderr.Dequeue();
                    }
                }
            };
            process.BeginErrorReadLine(); // always drained, so a chatty child can never block on a full stderr pipe
        }

        public AIAgent Agent { get; set; } = null!;

        public HttpClient? Http { get; set; }

        public int? ProcessId => _process.Id;

        public string Diagnostics
        {
            get
            {
                string exit;
                try
                {
                    exit = _process.HasExited ? $"exit code {_process.ExitCode}" : "still running";
                }
                catch (InvalidOperationException)
                {
                    exit = "process released"; // disposed already (the pool shut it down); this text is all that's wanted
                }

                lock (_stderr)
                {
                    return _stderr.Count == 0 ? exit : $"{exit}; stderr: {string.Join(" | ", _stderr)}";
                }
            }
        }

        /// <summary>Reads stdout up to the endpoint announcement, then keeps draining it in the background.</summary>
        public async Task<Uri> ReadEndpointAsync(CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(StartupTimeout);
            try
            {
                while (await _process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith(SubAgentA2A.EndpointAnnouncement, StringComparison.Ordinal)
                        && Uri.TryCreate(line[SubAgentA2A.EndpointAnnouncement.Length..].Trim(), UriKind.Absolute, out var endpoint))
                    {
                        _ = _process.StandardOutput.ReadToEndAsync(CancellationToken.None); // never let stdout fill up
                        return endpoint;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The sub-agent did not start listening within {StartupTimeout.TotalSeconds:0}s ({Diagnostics}).");
            }

            try
            {
                await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            throw new InvalidOperationException($"The sub-agent exited before it was ready ({Diagnostics}).");
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _process.StandardInput.Close(); // EOF: the worker stops its endpoint and exits on its own
            }
            catch (IOException)
            {
            }

            try
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Kill();
            }

            Http?.Dispose();
            _process.Dispose();
        }
    }
}