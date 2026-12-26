using RedStar.Base.Agents.ClaudeCode;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.ModelListing;

namespace RedStar.Base;

public sealed class RedStarOptions
{
    public const string SectionName = "RedStar";

    public string DbConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Which agent backend this run talks to -- one of <see cref="AgentNames"/>. Selects both the default
    /// <c>agentFactory</c>/<c>responseExtractor</c>/<c>modelsClientFactory</c> in
    /// <c>RedStar.Cli.ChatCommandHandler.RunAsync</c> (an explicit two-way switch there, not a registry --
    /// see the remarks on <see cref="AgentNames"/>) and which nested <see cref="Agents"/> section
    /// <see cref="ApplyOverrides"/> applies <c>baseUrl</c>/<c>apiKey</c>/<c>defaultModel</c> overrides to.
    /// Matched case-insensitively; an unrecognized value is treated the same as <see cref="AgentNames.Unsloth"/>
    /// rather than erroring, matching the CLI's generally permissive flag handling elsewhere.
    /// </summary>
    public string Agent { get; set; } = AgentNames.Unsloth;

    /// <summary>
    /// Per-agent settings, nested so agent-specific config (e.g. Unsloth's or LM Studio's connection/behavior
    /// settings) never reads as a global RedStar setting. See <see cref="AgentsOptions"/>.
    /// </summary>
    public AgentsOptions Agents { get; set; } = new();

    /// <summary>
    /// OpenTelemetry export settings (traces/logs/metrics to an OTLP collector, e.g. the standalone
    /// Aspire Dashboard). Config/env-only -- no CLI override. Stays top-level since it's genuinely
    /// agent-agnostic, not specific to any one agent under <see cref="Agents"/>.
    /// </summary>
    public OtelOptions Otel { get; set; } = new();

    /// <summary>
    /// Returns a copy with any non-blank overrides applied. <paramref name="agent"/> (if non-blank) is applied
    /// first and determines which single nested agent section under <see cref="Agents"/> the remaining
    /// overrides land on -- <see cref="AgentNames.LMStudio"/> (case-insensitive) routes to
    /// <see cref="AgentsOptions.LMStudio"/>, <see cref="AgentNames.GoogleAI"/> routes to
    /// <see cref="AgentsOptions.GoogleAI"/>, <see cref="AgentNames.Kilo"/> routes to <see cref="AgentsOptions.Kilo"/>, <see cref="AgentNames.IBMBob"/> routes to
    /// <see cref="AgentsOptions.IBMBob"/>, <see cref="AgentNames.ClaudeCode"/> routes to
    /// <see cref="AgentsOptions.ClaudeCode"/> (<paramref name="baseUrl"/> is meaningless there -- ClaudeCode is
    /// a subprocess agent, not an HTTP one -- and is silently ignored; <paramref name="claudeCode"/> carries
    /// its own extra overrides instead; <paramref name="googleAI"/> similarly carries
    /// <see cref="GoogleAIAgentOptions.ThinkingEffort"/>/<see cref="GoogleAIAgentOptions.IncludeThoughts"/>
    /// overrides for the GoogleAI branch), anything else (including no override, meaning whatever
    /// <see cref="Agent"/> already was) routes to <see cref="AgentsOptions.Unsloth"/>. Every other agent's
    /// section is left completely untouched. Clones via <see cref="MemberwiseClone"/> rather than a
    /// field-by-field object initializer so that properties with no CLI override (like <see cref="OtelOptions"/>
    /// or <see cref="UnslothAgentOptions.EnabledTools"/>) are carried over automatically instead of silently
    /// resetting to their default whenever a new property is added to this class or its nested option types.
    /// Only reassigns <see cref="Agents"/>/the targeted nested options record when at least one override is
    /// actually non-blank/non-null, so the clone stays aliased to the original's (record) instances -- same as
    /// <see cref="MemberwiseClone"/> already does for <see cref="Otel"/> -- rather than needing a deep clone up
    /// front.
    /// </summary>
    public RedStarOptions ApplyOverrides(
        string? agent = null, string? baseUrl = null, string? apiKey = null, string? defaultModel = null,
        ClaudeCodeOverrides? claudeCode = null, GoogleAIOverrides? googleAI = null)
    {
        var clone = (RedStarOptions)MemberwiseClone();

        if (!string.IsNullOrWhiteSpace(agent))
        {
            clone.Agent = agent;
        }

        var hasCommonOverride =
            !string.IsNullOrWhiteSpace(baseUrl) || !string.IsNullOrWhiteSpace(apiKey) || !string.IsNullOrWhiteSpace(defaultModel);
        var hasClaudeCodeOverride = claudeCode is not null && claudeCode.HasAny;
        var hasGoogleAIOverride = googleAI is not null && googleAI.HasAny;

        if (!hasCommonOverride && !hasClaudeCodeOverride && !hasGoogleAIOverride)
        {
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.GoogleAI, StringComparison.OrdinalIgnoreCase))
        {
            var googleAIOptions = clone.Agents.GoogleAI;
            var overriddenGoogleAI = googleAIOptions with
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? googleAIOptions.BaseUrl : baseUrl,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? googleAIOptions.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? googleAIOptions.DefaultModel : defaultModel,
                ThinkingEffort = googleAI?.ThinkingEffort is { Length: > 0 } thinkingEffort ? thinkingEffort : googleAIOptions.ThinkingEffort,
                IncludeThoughts = googleAI?.IncludeThoughts ?? googleAIOptions.IncludeThoughts,
            };
            clone.Agents = clone.Agents with { GoogleAI = overriddenGoogleAI };
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.OpenRouter, StringComparison.OrdinalIgnoreCase))
        {
            var openRouter = clone.Agents.OpenRouter;
            var overriddenOpenRouter = openRouter with
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? openRouter.BaseUrl : baseUrl,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? openRouter.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? openRouter.DefaultModel : defaultModel,
            };
            clone.Agents = clone.Agents with { OpenRouter = overriddenOpenRouter };
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.Kilo, StringComparison.OrdinalIgnoreCase))
        {
            var kilo = clone.Agents.Kilo;
            var overriddenKilo = kilo with
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? kilo.BaseUrl : baseUrl,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? kilo.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? kilo.DefaultModel : defaultModel,
            };
            clone.Agents = clone.Agents with { Kilo = overriddenKilo };
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.IBMBob, StringComparison.OrdinalIgnoreCase))
        {
            var bob = clone.Agents.IBMBob;
            var overriddenBob = bob with
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? bob.BaseUrl : baseUrl,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? bob.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? bob.DefaultModel : defaultModel,
            };
            clone.Agents = clone.Agents with { IBMBob = overriddenBob };
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.LMStudio, StringComparison.OrdinalIgnoreCase))
        {
            var lmStudio = clone.Agents.LMStudio;
            var overriddenLMStudio = lmStudio with
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? lmStudio.BaseUrl : baseUrl,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? lmStudio.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? lmStudio.DefaultModel : defaultModel,
            };
            clone.Agents = clone.Agents with { LMStudio = overriddenLMStudio };
            return clone;
        }

        if (string.Equals(clone.Agent, AgentNames.ClaudeCode, StringComparison.OrdinalIgnoreCase))
        {
            var claudeCodeOptions = clone.Agents.ClaudeCode;
            var overriddenClaudeCode = claudeCodeOptions with
            {
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? claudeCodeOptions.ApiKey : apiKey,
                DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? claudeCodeOptions.DefaultModel : defaultModel,
                CliPath = claudeCode?.CliPath is { Length: > 0 } cliPath ? cliPath : claudeCodeOptions.CliPath,
                AuthMode = claudeCode?.AuthMode is { Length: > 0 } authMode ? authMode : claudeCodeOptions.AuthMode,
                Bare = claudeCode?.Bare ?? claudeCodeOptions.Bare,
                ProcessMode = claudeCode?.ProcessMode is { Length: > 0 } processMode ? processMode : claudeCodeOptions.ProcessMode,
                WorkingDirectory = claudeCode?.WorkingDirectory is { Length: > 0 } workingDirectory
                    ? workingDirectory
                    : claudeCodeOptions.WorkingDirectory,
                AllowedTools = claudeCode?.AllowedTools is { Count: > 0 } allowedTools ? allowedTools.ToList() : claudeCodeOptions.AllowedTools,
                DisallowedTools = claudeCode?.DisallowedTools is { Count: > 0 } disallowedTools
                    ? disallowedTools.ToList()
                    : claudeCodeOptions.DisallowedTools,
                PermissionMode = claudeCode?.PermissionMode is { Length: > 0 } permissionMode
                    ? permissionMode
                    : claudeCodeOptions.PermissionMode,
                MaxBudgetUsd = claudeCode?.MaxBudgetUsd ?? claudeCodeOptions.MaxBudgetUsd,
            };
            clone.Agents = clone.Agents with { ClaudeCode = overriddenClaudeCode };
            return clone;
        }

        var unsloth = clone.Agents.Unsloth;
        var overriddenUnsloth = unsloth with
        {
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? unsloth.BaseUrl : baseUrl,
            ApiKey = string.IsNullOrWhiteSpace(apiKey) ? unsloth.ApiKey : apiKey,
            DefaultModel = string.IsNullOrWhiteSpace(defaultModel) ? unsloth.DefaultModel : defaultModel,
        };
        clone.Agents = clone.Agents with { Unsloth = overriddenUnsloth };

        return clone;
    }
}

/// <summary>Per-agent config sections. See <see cref="RedStarOptions.Agents"/>.</summary>
public sealed record AgentsOptions
{
    public UnslothAgentOptions Unsloth { get; set; } = new();
    public LMStudioAgentOptions LMStudio { get; set; } = new();
    public ClaudeCodeAgentOptions ClaudeCode { get; set; } = new();
    public GoogleAIAgentOptions GoogleAI { get; set; } = new();
    public OpenRouterAgentOptions OpenRouter { get; set; } = new();
    public KiloAgentOptions Kilo { get; set; } = new();
    public IBMBobAgentOptions IBMBob { get; set; } = new();

    /// <summary>
    /// The non-blank, trimmed names of the environment variables providers read their keys from
    /// (<see cref="IBMBobAgentOptions.ApiKeyEnvironmentVariable"/>, <see cref="KiloAgentOptions.ApiKeyEnvironmentVariable"/>).
    /// Hosts that run commands hide these from the commands' environment.
    /// </summary>
    public IReadOnlyList<string> GetApiKeyEnvironmentVariables() =>
        [.. new[] { IBMBob.ApiKeyEnvironmentVariable, Kilo.ApiKeyEnvironmentVariable }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Every provider key this configuration resolves to, configured or read from a named variable, distinct and
    /// trimmed. Hosts that run commands use it to hide any variable holding one of these values, whatever its name.
    /// The values are secrets: compare against them, never log or print them.
    /// </summary>
    /// <param name="getEnvironmentVariable">Lookup override for tests; defaults to the process environment.</param>
    public IReadOnlyList<string> GetResolvedApiKeys(Func<string, string?>? getEnvironmentVariable = null) =>
        [.. new[]
            {
                Unsloth.ApiKey, LMStudio.ApiKey, ClaudeCode.ApiKey, GoogleAI.ApiKey, OpenRouter.ApiKey,
                ApiKeyEnvironment.Resolve(Kilo.ApiKey, Kilo.ApiKeyEnvironmentVariable, getEnvironmentVariable),
                ApiKeyEnvironment.Resolve(IBMBob.ApiKey, IBMBob.ApiKeyEnvironmentVariable, getEnvironmentVariable),
            }
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key!.Trim())
            .Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// OpenRouter agent connection settings, nested at <c>RedStar:Agents:OpenRouter:*</c>. A hosted
/// OpenAI-compatible gateway (see <see cref="RedStar.Base.Agents.OpenRouter.OpenRouterAgentFactory"/>), so
/// unlike LM Studio an API key is mandatory. Generate one at https://openrouter.ai/keys.
/// </summary>
public sealed record OpenRouterAgentOptions
{
    public string BaseUrl { get; set; } = "https://openrouter.ai/api/v1";

    /// <summary>Required -- OpenRouter has no no-auth mode.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// OpenRouter model slug (<c>vendor/model</c>, e.g. <c>openai/gpt-4o-mini</c>), checked against
    /// OpenRouter's model list before chatting. Defaults to <c>openrouter/auto</c>, OpenRouter's own
    /// router, so a fresh config works without choosing a model (leaving it empty would fail as
    /// "multiple models available").
    /// </summary>
    public string DefaultModel { get; set; } = "openrouter/auto";

    /// <summary>
    /// Sent as <c>HTTP-Referer</c> -- OpenRouter's app-attribution identifier (the app's URL becomes its id).
    /// Empty omits the header (and the two below are then meaningless, since OpenRouter requires the referer
    /// to attribute at all). See https://openrouter.ai/docs/app-attribution.
    /// </summary>
    public string AppUrl { get; set; } = "https://github.com/sherifr212/red-star";

    /// <summary>Sent as <c>X-OpenRouter-Title</c>, the app's display name in OpenRouter analytics.</summary>
    public string AppTitle { get; set; } = "RedStar";

    /// <summary>Sent as <c>X-OpenRouter-Categories</c> (comma-separated, lowercase-hyphenated, max 2 per
    /// request, e.g. <c>cli-agent</c>). Unrecognized values are dropped by OpenRouter.</summary>
    public string AppCategories { get; set; } = "cli-agent";
}

/// <summary>
/// Kilo Gateway agent settings, nested at <c>RedStar:Agents:Kilo:*</c>. A hosted OpenAI-compatible gateway
/// (see <see cref="RedStar.Base.Agents.Kilo.KiloAgentFactory"/>). Unlike OpenRouter the API key is optional:
/// Kilo serves its free models (<c>:free</c> ids and <c>kilo-auto/free</c>) anonymously, rate-limited per IP;
/// every other model needs a key. Get one at https://app.kilo.ai (Your Profile, bottom of the page).
/// </summary>
public sealed record KiloAgentOptions
{
    public string BaseUrl { get; set; } = "https://ai-gateway.kilo.ai/api/v1";

    /// <summary>
    /// Optional -- empty works for free models only (no Authorization header is sent). When empty, the key may come
    /// from the environment variable named by <see cref="ApiKeyEnvironmentVariable"/> instead.
    /// </summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Environment variable to read the key from when <see cref="ApiKey"/> is empty, read when the agent or models
    /// client is built (see <see cref="ApiKeyEnvironment"/>). Empty (the default) turns the fallback off, keeping
    /// anonymous free-model use. This names the variable, it never holds the key itself.
    /// </summary>
    public string ApiKeyEnvironmentVariable { get; set; } = "";

    /// <summary>
    /// Kilo model id: a <c>vendor/model</c> slug (e.g. <c>anthropic/claude-sonnet-4.5</c>) or a Kilo routing id
    /// (<c>kilo-auto/frontier</c>, <c>kilo-auto/balanced</c>, <c>kilo-auto/efficient</c>, <c>kilo-auto/small</c>,
    /// <c>kilo-auto/free</c>). Defaults to <c>kilo-auto/free</c> so a fresh config works without a key; note
    /// Kilo warns free routing may use providers that log prompts. Checked against Kilo's model list before
    /// chatting.
    /// </summary>
    public string DefaultModel { get; set; } = "kilo-auto/free";

    /// <summary>Sent as <c>X-KiloCode-OrganizationId</c> when set, scoping usage to a Kilo organization.</summary>
    public string OrganizationId { get; set; } = "";
}

/// <summary>
/// IBM Bob agent settings, nested at <c>RedStar:Agents:IBMBob:*</c>. Bob's inference API is an OpenAI-compatible
/// chat-completions endpoint (see <see cref="RedStar.Base.Agents.IBMBob.IBMBobAgentFactory"/>) that authenticates
/// with an API key created at https://bob.ibm.com (subscription instance, API key management). A key is required.
/// </summary>
public sealed record IBMBobAgentOptions
{
    /// <summary>The default for <see cref="ApiKeyEnvironmentVariable"/>.</summary>
    public const string DefaultApiKeyEnvironmentVariable = "IBM_BOB_API_KEY";

    public string BaseUrl { get; set; } = "https://api.us-east.bob.ibm.com/inference/v1";

    /// <summary>
    /// The API key. Leave it empty (the default) to read the key from the environment variable named by
    /// <see cref="ApiKeyEnvironmentVariable"/> at the moment the agent or models client is built, so the key never
    /// has to sit in a config file. Sent as <c>Authorization: Apikey &lt;key&gt;</c>; never logged.
    /// </summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Environment variable to read the key from when <see cref="ApiKey"/> is empty. Defaults to
    /// <c>IBM_BOB_API_KEY</c>, the name community Bob clients also use. Empty turns the fallback off. This names
    /// the variable, it never holds the key itself.
    /// </summary>
    public string ApiKeyEnvironmentVariable { get; set; } = DefaultApiKeyEnvironmentVariable;

    /// <summary>
    /// Bob model alias to chat with, checked against <see cref="RedStar.Base.Agents.IBMBob.IBMBobModelsClient"/>'s
    /// list before chatting. Defaults to <c>premium</c>, an alias community clients report working; if a key's
    /// catalog lacks it, model selection fails with a clear message and <c>models</c> shows the available ones.
    /// </summary>
    public string DefaultModel { get; set; } = "premium";

    /// <summary>
    /// Sent as <c>x-team-id</c> when set. IBM's docs say a <i>General</i> API key must name the team on inference
    /// requests; an <i>Inference</i> key is already scoped to one team and needs nothing here.
    /// </summary>
    public string TeamId { get; set; } = "";

    /// <summary>Sent as <c>x-instance-id</c> when set: the Bob subscription instance to route to. Optional.</summary>
    public string InstanceId { get; set; } = "";
}

/// <summary>Unsloth agent connection/behavior settings, nested at <c>RedStar:Agents:Unsloth:*</c>.</summary>
public sealed record UnslothAgentOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:8888/v1";
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Model used when a command doesn't specify one explicitly. Left empty, the server's
    /// currently loaded model is auto-detected instead (see <see cref="ModelSelector"/>).
    /// </summary>
    public string DefaultModel { get; set; } = "";

    /// <summary>
    /// Names of Unsloth server-side tools to opt into, sent verbatim as <c>enabled_tools</c> (e.g.
    /// <c>["web_search", "python"]</c>); <c>enable_tools</c> is only sent when this is non-empty. Free-form
    /// -- any name the server recognizes works via config alone, no code change required -- see
    /// <see cref="RedStar.Base.Agents.Unsloth.UnslothTools"/> for the documented names and
    /// <see cref="RedStar.Base.Agents.Unsloth.UnslothAgentFactory.CreateChatOptions"/> for how this is sent.
    /// Config/env-only, no CLI flag.
    /// </summary>
    public List<string> EnabledTools { get; set; } = [];
}

/// <summary>
/// LM Studio agent connection/behavior settings, nested at <c>RedStar:Agents:LMStudio:*</c>. No
/// <c>EnabledTools</c> equivalent -- LM Studio has no built-in server-side tools, unlike Unsloth.
/// Default <see cref="BaseUrl"/> matches LM Studio's default local server port (1234); LM Studio's
/// native REST endpoints (used by <see cref="RedStar.Base.Agents.LMStudio.LMStudioModelsClient"/> for
/// richer model listing) hang off the same host/port, under <c>/api/v0/*</c> instead of <c>/v1/*</c>.
/// </summary>
public sealed record LMStudioAgentOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:1234/v1";

    /// <summary>Empty by default -- LM Studio's server has authentication disabled out of the box, unlike
    /// Unsloth. Only needed if the user has explicitly enabled an API token in LM Studio's Server Settings.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Model used when a command doesn't specify one explicitly. Left empty, the server's currently loaded
    /// model is auto-detected the same way as Unsloth's (see <see cref="ModelSelector"/>) -- but unlike
    /// Unsloth, a configured value here that's known to the server but not currently loaded doesn't have to
    /// be a hard failure: LM Studio can load it on demand (see <see cref="ModelSelector.SelectDefault"/>'s
    /// <c>allowJitLoad</c> parameter).
    /// </summary>
    public string DefaultModel { get; set; } = "";
}

/// <summary>
/// Claude Code agent settings, nested at <c>RedStar:Agents:ClaudeCode:*</c>. Unlike
/// <see cref="UnslothAgentOptions"/>/<see cref="LMStudioAgentOptions"/>, this agent isn't an OpenAI-compatible
/// HTTP server -- there is no <c>BaseUrl</c> here at all. Every field instead configures how RedStar spawns
/// and drives the local <c>claude</c> CLI as a subprocess; see
/// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAgentFactory"/>.
/// </summary>
public sealed record ClaudeCodeAgentOptions
{
    /// <summary>Executable to spawn. Left as the bare command name, resolved via PATH, rather than an
    /// absolute path, so a per-machine install location never needs configuring.</summary>
    public string CliPath { get; set; } = "claude";

    /// <summary>One of <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes"/>. Matched
    /// case-insensitively; an unrecognized value is treated the same as
    /// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes.CliLogin"/>.</summary>
    public string AuthMode { get; set; } = RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes.CliLogin;

    /// <summary>Only used when <see cref="AuthMode"/> is
    /// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes.ApiKey"/> -- set as the spawned process's
    /// <c>ANTHROPIC_API_KEY</c> environment variable, never as a CLI flag (the <c>claude</c> CLI has none for
    /// this). Ignored entirely in <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes.CliLogin"/>
    /// mode.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Passes <c>--bare</c> when true, which skips hooks/plugins/CLAUDE.md auto-discovery and -- critically --
    /// skips OAuth keychain reads entirely, leaving <c>ANTHROPIC_API_KEY</c>/third-party-provider credentials
    /// as the only usable auth. Combining this with <see cref="AuthMode"/> ==
    /// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeAuthModes.CliLogin"/> leaves the spawned process
    /// with no working credential at all -- <c>ChatCommandHandler</c> warns at startup for that combination
    /// rather than silently spawning a process that can only fail. Independent of <see cref="AuthMode"/>
    /// otherwise: it also affects auto-discovery, not just auth.
    /// </summary>
    public bool Bare { get; set; }

    /// <summary>
    /// Passes <c>--strict-mcp-config</c> when true: the spawned CLI loads no MCP servers at all (RedStar passes no
    /// <c>--mcp-config</c>), neither the user's own nor their claude.ai account connectors. Those connectors otherwise
    /// arrive mid-session as long system reminders (tool lists, OAuth notices, server instructions) -- noise for a
    /// session that can't use them, and enough to derail a small model's answer. Unlike <see cref="Bare"/> it leaves
    /// auth, hooks and CLAUDE.md alone. Off by default; <c>redstar-agent</c>'s Claude Code sub-agent turns it on
    /// unless its allowed tools name an MCP tool.
    /// </summary>
    public bool StrictMcpConfig { get; set; }

    /// <summary>
    /// Model used when a command doesn't specify one explicitly -- passed as <c>--model</c> verbatim (a short
    /// alias like <c>sonnet</c>/<c>opus</c>/<c>fable</c> or a full model id). Unlike
    /// <see cref="UnslothAgentOptions.DefaultModel"/>/<see cref="LMStudioAgentOptions.DefaultModel"/>, this is
    /// never resolved against a server's loaded-model list first -- ClaudeCode has no such concept, so
    /// <see cref="ModelSelector"/> is bypassed entirely for this agent. Left empty, no <c>--model</c> flag is
    /// passed and the CLI's own configured default is used.
    /// </summary>
    public string DefaultModel { get; set; } = "";

    /// <summary>One of <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeProcessModes"/>. Matched
    /// case-insensitively; an unrecognized value is treated the same as
    /// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeProcessModes.PerTurn"/>.</summary>
    public string ProcessMode { get; set; } = RedStar.Base.Agents.ClaudeCode.ClaudeCodeProcessModes.PerTurn;

    /// <summary>Working directory for the spawned process. Left empty, RedStar's own current directory is
    /// inherited (the .NET default for a child process with no explicit
    /// <see cref="System.Diagnostics.ProcessStartInfo.WorkingDirectory"/>) -- deliberately not defaulted to
    /// anything else, since a tool-enabled ClaudeCode session (<see cref="AllowedTools"/>) gets real
    /// filesystem/shell access scoped to whatever this resolves to, and RedStar's own repo would be a
    /// dangerous silent default for that.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>
    /// Tool names to pass via <c>--allowedTools</c> (e.g. <c>["Read", "Grep", "Bash(git *)"]</c>). Empty by
    /// default -- deliberately opt-in, same philosophy as
    /// <see cref="UnslothAgentOptions.EnabledTools"/>: ClaudeCode's <c>Bash</c>/<c>Edit</c>/<c>Write</c> tools
    /// run with real filesystem/shell access on the machine running RedStar (unlike Unsloth's sandboxed
    /// server-side tools), so nothing is enabled until explicitly configured. See
    /// <see cref="RedStar.Base.Agents.ClaudeCode.ClaudeCodeTools.Known"/> for the names
    /// <c>ChatCommandHandler.PrintStartupInfoBox</c> always lists the on/off state of.
    /// </summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>Tool names to pass via <c>--disallowedTools</c>, same syntax as <see cref="AllowedTools"/>.</summary>
    public List<string> DisallowedTools { get; set; } = [];

    /// <summary>Passed as <c>--permission-mode</c> when non-empty (one of the CLI's own choices:
    /// <c>acceptEdits</c>/<c>auto</c>/<c>bypassPermissions</c>/<c>manual</c>/<c>dontAsk</c>/<c>plan</c> -- there
    /// is deliberately no "default" value here to fall back to: the CLI accepts no such literal, so leaving
    /// this empty means the flag is omitted entirely rather than passed with a bogus value).</summary>
    public string PermissionMode { get; set; } = "";

    /// <summary>Passed as <c>--max-budget-usd</c> when set. Null means no flag is passed (no budget cap).</summary>
    public double? MaxBudgetUsd { get; set; }
}

/// <summary>
/// The subset of <see cref="ClaudeCodeAgentOptions"/> that's only settable via CLI flag/config -- never
/// resolved against a server's model list, so unlike <c>baseUrl</c>/<c>apiKey</c>/<c>defaultModel</c> (shared
/// with Unsloth/LMStudio in <see cref="RedStarOptions.ApplyOverrides"/>'s signature) these have no meaning for
/// any other agent. Every field null/empty/default means "no override" -- see
/// <see cref="RedStarOptions.ApplyOverrides"/>. Kept as a separate parameter object rather than growing
/// <see cref="RedStarOptions.ApplyOverrides"/>'s own parameter list by nine more positional parameters.
/// </summary>
public sealed record ClaudeCodeOverrides(
    string? CliPath = null,
    string? AuthMode = null,
    bool? Bare = null,
    string? ProcessMode = null,
    string? WorkingDirectory = null,
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DisallowedTools = null,
    string? PermissionMode = null,
    double? MaxBudgetUsd = null)
{
    /// <summary>Whether at least one field here actually carries an override -- used by
    /// <see cref="RedStarOptions.ApplyOverrides"/> to decide whether the ClaudeCode section needs
    /// reassigning at all.</summary>
    public bool HasAny =>
        CliPath is { Length: > 0 } || AuthMode is { Length: > 0 } || Bare is not null ||
        ProcessMode is { Length: > 0 } || WorkingDirectory is { Length: > 0 } ||
        AllowedTools is { Count: > 0 } || DisallowedTools is { Count: > 0 } ||
        PermissionMode is { Length: > 0 } || MaxBudgetUsd is not null;
}

/// <summary>
/// The subset of <see cref="GoogleAIAgentOptions"/> that's settable via CLI flag, mirroring
/// <see cref="ClaudeCodeOverrides"/>'s role for ClaudeCode -- kept as a separate parameter object
/// rather than growing <see cref="RedStarOptions.ApplyOverrides"/>'s own parameter list further. Only
/// covers <see cref="GoogleAIAgentOptions.ThinkingEffort"/>/<see cref="GoogleAIAgentOptions.IncludeThoughts"/>
/// today -- the inference-sampling knobs (<c>Temperature</c>/<c>TopP</c>/etc.) stay config/env-only, no
/// CLI flag, same as <see cref="UnslothAgentOptions.EnabledTools"/>. Every field null/empty means "no
/// override" -- see <see cref="RedStarOptions.ApplyOverrides"/>.
/// </summary>
public sealed record GoogleAIOverrides(string? ThinkingEffort = null, bool? IncludeThoughts = null)
{
    /// <summary>Whether at least one field here actually carries an override -- used by
    /// <see cref="RedStarOptions.ApplyOverrides"/> to decide whether the GoogleAI section needs
    /// reassigning even when <c>baseUrl</c>/<c>apiKey</c>/<c>defaultModel</c> are all blank.</summary>
    public bool HasAny => ThinkingEffort is { Length: > 0 } || IncludeThoughts is not null;
}

/// <summary>
/// Google AI agent connection/behavior settings, nested at <c>RedStar:Agents:GoogleAI:*</c>. Backed by
/// the native <c>Google.GenAI</c> SDK (<see cref="RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory"/>)
/// talking to Gemini's own API, not an OpenAI-compatible shim -- see that factory's remarks for why.
/// </summary>
public sealed record GoogleAIAgentOptions
{
    /// <summary>
    /// Base URL for Gemini's native API. The default points to the official Google AI Studio
    /// (Gemini Developer API) endpoint. This can be customized if using a compatible endpoint.
    /// </summary>
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/";

    /// <summary>
    /// API key for Google AI Studio. Required to use the Google AI agent.
    /// Generate from https://aistudio.google.com/app/apikey
    /// </summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Model used when a command doesn't specify one explicitly. Other available models can be
    /// listed with the `models` command when the GoogleAI agent is active.
    /// </summary>
    public string DefaultModel { get; set; } = "gemini-2.0-flash";

    /// <summary>
    /// One of <see cref="Microsoft.Extensions.AI.ReasoningEffort"/>'s well-known values
    /// (<c>None</c>/<c>Low</c>/<c>Medium</c>/<c>High</c>), matched case-insensitively. Maps to
    /// Gemini's "thinking mode" via <c>ChatOptions.Reasoning.Effort</c> -- see
    /// <see cref="RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory.CreateChatOptions"/>. Empty (the
    /// default) means don't set it at all, leaving the model's own default thinking budget in effect;
    /// an unrecognized value is treated the same as empty, matching <see cref="RedStarOptions.Agent"/>'s
    /// permissive-parsing precedent. Config/env-only, no CLI flag -- same rationale as
    /// <see cref="UnslothAgentOptions.EnabledTools"/>.
    /// </summary>
    public string ThinkingEffort { get; set; } = "";

    /// <summary>
    /// Whether Gemini's thought/reasoning trace should be requested and surfaced as a distinct
    /// <c>TextReasoningContent</c> block (rendered as its own "Reasoning" stage box by
    /// <c>RedStar.Cli.ChatEngine</c>) rather than silently dropped. Defaults to <c>true</c> -- losing
    /// thinking-mode output by default is the exact gap this agent's SDK swap closes (see
    /// <see cref="RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory.CreateChatOptions"/>). Config/env-only,
    /// no CLI flag.
    /// </summary>
    public bool IncludeThoughts { get; set; } = true;

    /// <summary>
    /// Sampling temperature, forwarded to <c>ChatOptions.Temperature</c>. Higher values (up to 2.0)
    /// make output more random, lower values more deterministic. Defaults to Gemini's own documented
    /// default for its 2.x model family (see https://ai.google.dev/gemini-api/docs/models) rather than
    /// being left unset, so the config file shows a real starting point to tune instead of a blank
    /// knob. Config/env-only, no CLI flag -- same rationale as <see cref="ThinkingEffort"/>.
    /// </summary>
    public double? Temperature { get; set; } = 1.0;

    /// <summary>
    /// Nucleus sampling threshold, forwarded to <c>ChatOptions.TopP</c>. Defaults to Gemini's own
    /// documented default. Config/env-only, no CLI flag.
    /// </summary>
    public double? TopP { get; set; } = 0.95;

    /// <summary>
    /// Top-k sampling cutoff, forwarded to <c>ChatOptions.TopK</c>. Defaults to Gemini's own
    /// documented default. Config/env-only, no CLI flag.
    /// </summary>
    public int? TopK { get; set; } = 40;

    /// <summary>
    /// Maximum tokens to generate per response, forwarded to <c>ChatOptions.MaxOutputTokens</c>.
    /// Defaults to a value comfortably under every current Gemini 2.x model's output-token ceiling.
    /// Config/env-only, no CLI flag.
    /// </summary>
    public int? MaxOutputTokens { get; set; } = 8192;

    /// <summary>
    /// Penalizes tokens proportional to how often they've already appeared, forwarded to
    /// <c>ChatOptions.FrequencyPenalty</c>. Defaults to <c>0.0</c> (no penalty) -- unlike
    /// <see cref="Temperature"/>/<see cref="TopP"/>/<see cref="TopK"/>, Gemini has no non-zero
    /// documented default here, so "no penalty" is the reasonable starting value. Config/env-only,
    /// no CLI flag.
    /// </summary>
    public double? FrequencyPenalty { get; set; } = 0.0;

    /// <summary>
    /// Penalizes tokens that have already appeared at all, forwarded to
    /// <c>ChatOptions.PresencePenalty</c>. Defaults to <c>0.0</c> (no penalty), same rationale as
    /// <see cref="FrequencyPenalty"/>. Config/env-only, no CLI flag.
    /// </summary>
    public double? PresencePenalty { get; set; } = 0.0;

    /// <summary>
    /// Fixed sampling seed, forwarded to <c>ChatOptions.Seed</c>. Left <c>null</c> by default --
    /// unlike the sampling knobs above, there is no "reasonable" fixed seed to default to; null means
    /// non-deterministic sampling, which is what most users want out of the box. Config/env-only, no
    /// CLI flag.
    /// </summary>
    public long? Seed { get; set; }

    /// <summary>
    /// Strings that stop generation when produced, forwarded to <c>ChatOptions.StopSequences</c>.
    /// Empty by default -- same "opt-in, not a blank knob that silently does nothing" precedent as
    /// <see cref="UnslothAgentOptions.EnabledTools"/>. Config/env-only, no CLI flag.
    /// </summary>
    public List<string> StopSequences { get; set; } = [];

    /// <summary>
    /// Which of Gemini's built-in, server-side "hosted" tools (<see cref="GoogleAIHostedTools"/>) are
    /// enabled, keyed by name and pre-populated with every known one (see
    /// <see cref="GoogleAIHostedTools.Known"/>) set to <c>false</c> -- unlike
    /// <see cref="UnslothAgentOptions.EnabledTools"/>'s free-form empty-by-default list, this dictionary
    /// shape means the checked-in config template always shows every available hosted tool with its own
    /// explicit on/off switch, so choosing one doesn't require knowing its exact name up front. An
    /// unrecognized key is silently ignored by
    /// <see cref="RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory.CreateChatOptions"/> rather than
    /// erroring, matching this codebase's generally permissive config-parsing precedent. Config/env-only,
    /// no CLI flag.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="StringComparer.OrdinalIgnoreCase"/> so a config author writing the natural camelCase
    /// spelling (<c>"googleSearch"</c>, matching Gemini's own REST field naming) still matches the
    /// PascalCase key this dictionary is pre-populated with (<c>"GoogleSearch"</c>), rather than silently
    /// creating an unrelated second entry that <see cref="RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory.CreateChatOptions"/>
    /// never looks up -- every other config value matched by name in this codebase
    /// (<see cref="RedStarOptions.Agent"/>, <see cref="ThinkingEffort"/>, ClaudeCode's <c>AuthMode</c>/
    /// <c>ProcessMode</c>) is already case-insensitive; this dictionary is not an exception to that.
    /// <c>Microsoft.Extensions.Configuration</c>'s binder mutates this existing dictionary instance in place
    /// (rather than constructing a fresh one), so the comparer set here is preserved through binding.
    /// </remarks>
    public Dictionary<string, bool> HostedTools { get; set; } =
        GoogleAIHostedTools.Known.ToDictionary(name => name, _ => false, StringComparer.OrdinalIgnoreCase);
}

/// <summary>OpenTelemetry OTLP export settings. See <see cref="RedStarOptions.Otel"/>.</summary>
public sealed class OtelOptions
{
    /// <summary>On by default -- points at a local OTLP collector (e.g. the Aspire Dashboard) unless disabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>OTLP gRPC endpoint. Default matches the Aspire Dashboard's default OTLP intake port.</summary>
    public string Endpoint { get; set; } = "http://localhost:4317";
}