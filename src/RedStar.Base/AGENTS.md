# AGENTS.md -- RedStar.Base

Scoped guide for `src/RedStar.Base`, the client library both apps build on. Read the root
[AGENTS.md](../../AGENTS.md) first. Tests for this project are in `src/RedStar.UnitTest`; see
[its guide](../RedStar.UnitTest/AGENTS.md).

## Layout

| Path / namespace | Contents |
| --- | --- |
| `RedStar.Base` (root) | Agent-agnostic core: `RedStarOptions` (+ nested option records), `AgentNames`, `ApiKeyEnvironment`, `ChatSession`, `IAgentResponseExtractor` / `WebSearchResult` |
| `Agents/<Provider>/` (`RedStar.Base.Agents.<Provider>`) | One folder per provider: `Unsloth`, `LMStudio`, `GoogleAI`, `OpenRouter`, `Kilo`, `IBMBob`, `ClaudeCode` |
| `ModelListing/` | `IModelsClient`, `ModelInfo`, `ModelSelector`, `ModelSelectionResult`, Unsloth's `ModelsClient`, shared `ConditionalAuthHandler` |
| `Persistence/` | Inference logging to Marten: `AgentPersistence.WithInferenceLogging`, `DbAIContextProvider` |
| `Telemetry/` | `RedStarTelemetry`: ambient `ActivitySource`, `Meter`, `ILoggerFactory`, source-generated log methods |

The core never names a provider. Anything provider-specific goes under `Agents/<Provider>/`. Each provider's
models client stays in its own folder; only Unsloth's `ModelsClient` lives in `ModelListing/`, for
historical reasons.

A provider folder normally holds:

- `<Provider>HttpClient`: a typed `HttpClient` wrapper the hosts register.
- `<Provider>AgentFactory`: a static `Create(...)` that returns an `AIAgent`.
- `<Provider>ModelsClient`: an `IModelsClient`.
- `<Provider>AgentResponseExtractor`: an `IAgentResponseExtractor`.

ClaudeCode is the exception: it is a subprocess, so it has no HttpClient.

## Options: `RedStarOptions`

Bound from the `RedStar` config section. Top-level members:

- **`Agent`:** the active provider. Default `Unsloth`; an unrecognized value is treated as Unsloth.
- **`Agents`:** one record per provider.
- **`Otel`:** OTLP export settings.
- **`DbConnectionString`:** Marten/Postgres connection for inference logging.

Each provider's section is a `record`: `UnslothAgentOptions`, `LMStudioAgentOptions`, `GoogleAIAgentOptions`,
`OpenRouterAgentOptions`, `KiloAgentOptions`, `IBMBobAgentOptions`, `ClaudeCodeAgentOptions`. Provider settings never sit flat on
`RedStarOptions`.

`ApplyOverrides(agent, baseUrl, apiKey, defaultModel, claudeCode, googleAI)` returns a copy with CLI overrides
applied:

- **Non-blank wins.** A null or blank argument means "no override".
- **One section only.** `agent` (or, when unset, the already-configured `Agent`) picks the single provider
  section that `baseUrl`/`apiKey`/`defaultModel` land on. Every other section is left untouched. For
  ClaudeCode, `baseUrl` is ignored.
- **Provider-specific flags come as objects.** `ClaudeCodeOverrides` and `GoogleAIOverrides` carry them rather
  than growing the positional parameter list.
- **Clone, don't rebuild.** It clones with `MemberwiseClone` and `with` expressions, so a property with no CLI
  flag (`Otel`, `Unsloth.EnabledTools`, `GoogleAI.HostedTools`, sampling knobs, ...) carries over automatically.
  An earlier field-by-field copy silently reset `WebSearchEnabled` on every CLI run.
  `ApplyOverrides_PreservesEnabledTools_WhichHasNoCliOverride` guards against that regression.

Adding a provider means a new record, a property on `AgentsOptions`, and a branch in `ApplyOverrides`. Update
its remarks too.

## No-auth mode and `ConditionalAuthHandler`

Some providers can run with an empty `ApiKey`:

- **LM Studio:** auth is off by default.
- **Kilo:** free models are anonymous.
- **Unsloth:** only if the server allows it.

The OpenAI SDK refuses an empty credential, so these factories pass
`ConditionalAuthHandler.NoAuthPlaceholder` (`"not-needed"`) instead. `ConditionalAuthHandler`, a stateless
`DelegatingHandler` the hosts attach to the typed client, strips any `Authorization` header that carries
exactly that placeholder. **Don't "fix" this by passing a null or empty credential: the SDK throws.**

Providers that always need a key refuse to build without one, by throwing `InvalidOperationException`, and get
no handler:

- **GoogleAI:** the SDK sends `x-goog-api-key` itself.
- **OpenRouter:** both the factory and its models client throw.
- **IBMBob:** both throw too, after falling back to the `IBM_BOB_API_KEY` environment variable.

**Keys from named variables.** IBM Bob and Kilo have an `ApiKeyEnvironmentVariable` setting: when `ApiKey` is
blank, `ApiKeyEnvironment.Resolve` reads the key from the variable it names, at the moment the agent or models
client is built (Bob defaults to `IBM_BOB_API_KEY`; Kilo to none, keeping anonymous use). Factories and models
clients take an optional `getEnvironmentVariable` lookup, so tests never read the machine's variables.
`AgentsOptions.GetApiKeyEnvironmentVariables()` and `GetResolvedApiKeys()` list those names and every key the
configuration resolves to, for hosts that must keep keys away from commands they run (the agent's `shell_run`).
A provider that gains such a setting must be added to both.

## Model resolution (`ModelListing/`)

`ModelSelector.SelectDefault(models, configuredDefault, allowJitLoad)` decides which model a run uses and
returns a `ModelSelectionResult`. On success that is `Model`, `Source` (`Explicit`/`Implicit`/`PendingJitLoad`)
and an optional `InfoMessage`; on failure it is an `ErrorMessage`. There is no fallback: every failure means
"don't guess a model the user didn't ask for."

Embeddings models (`ModelInfo.Type == "embeddings"`, only reported by LM Studio) are ignored by every rule.
The rules, in order:

1. **JIT load (LM Studio only).** If `allowJitLoad` is set and the configured model is known but not loaded,
   it succeeds as `PendingJitLoad` and the server loads it on first use. Only LM Studio callers pass `true`.
2. **Nothing loaded.** No loaded chat model: fail.
3. **Configured model.** A configured model must be in the loaded list (`Explicit`). Otherwise fail, even if a
   different model is loaded.
4. **One loaded model.** No configured model and exactly one loaded: use it (`Implicit`, with an `InfoMessage`).
5. **Several loaded models.** No configured model and several loaded: fail as ambiguous.

Hosts list models and select one before building the agent, so a bad model id fails with a clear message.
Unsloth in particular silently drops the stream for an unknown model, which would otherwise surface as "no
response." The CLI does this for every HTTP provider. The agent does it for every provider except GoogleAI.

Hosted gateways (OpenRouter, Kilo, IBMBob) report every listed model as `Loaded: true`. ClaudeCode's models client is a
fixed alias catalog, and the CLI skips selection for it.

`ModelInfo`'s `Type`/`MaxContextLength`/`Quantization` are nullable. Null means "unknown", never "definitely
not embeddings".

## Two HTTP paths

- **Model listing:** a hand-rolled `HttpClient` + `System.Text.Json` client per provider (`ModelsClient`,
  `LMStudioModelsClient`, `GoogleAIModelsClient`, `OpenRouterModelsClient`, `KiloModelsClient`,
  `IBMBobModelsClient`). Listing isn't
  part of the `IChatClient` abstraction.
- **Chat:** factory, then provider SDK, then `IChatClient`, then `AIAgent`.

Decide which path a feature belongs to before touching code. Models clients set `BaseAddress` and default
headers on the `HttpClient` they're given, so they build their request URLs relative to it.

## Agent factories: shared shape

```
<Provider>AgentFactory.Create(<transport>, RedStarOptions options, string modelId, string? instructions = null,
                              ..., IDocumentStore? documentStore = null) -> AIAgent
```

- **`instructions` becomes the agent's `Instructions`.** `ChatClientAgent` merges it into
  `ChatOptions.Instructions` on every run. It is never added as a `ChatRole.System` message.
- **Request defaults live in the agent.** Per-request defaults (tools, reasoning, `Patch` fields) go in a
  `CreateChatOptions(...)` method, composed as the agent's default `ChatOptions` through
  `ChatClientAgentOptions`. Every run gets them without the caller passing anything.
- **Usage reporting.** Every OpenAI-SDK factory sets `stream_options.include_usage` via `Patch`. The SDK keeps
  `StreamOptions` internal, so the final `UsageContent` carrying output tokens arrives only this way. The CLI's
  token and speed footer depends on it.
- **Inference logging.** Always attach it through `ChatClientAgentOptions.WithInferenceLogging(documentStore)`.
  Never construct `DbAIContextProvider` directly. A null store means no logging.
- **Factories never construct transports.** The caller passes the `HttpClient`, or a `Func<HttpClient>` for
  GoogleAI.

## Per-provider notes

### Unsloth (`Agents/Unsloth`)

Unsloth extends the chat-completions schema with fields the OpenAI SDK doesn't model. They are set through
`ChatCompletionOptions.Patch` and passed via `ChatOptions.RawRepresentationFactory`.

When `Agents.Unsloth.EnabledTools` is non-empty, `UnslothAgentFactory.CreateChatOptions` sends
`enable_tools: true` and the list verbatim as `enabled_tools`.

`EnabledTools` is free-form, so a new server tool needs only config. `UnslothTools.Known` (`python`, `bash`,
`web_search`) exists only so the CLI's startup box can list every documented tool's state. It does not gate
what gets sent. Put new Unsloth fields in `CreateChatOptions`, never in `ChatSession`.

`UnslothAgentResponseExtractor` unwraps Unsloth's custom SSE events (`tool_status`, `tool_start`,
`tool_end`, ...) from `AgentResponseUpdate.RawRepresentation`. These events sit outside the OpenAI chunk
schema.

### LM Studio (`Agents/LMStudio`)

There are two chat paths:

- **Default:** the OpenAI-compatible `/v1/chat/completions` through the OpenAI SDK.
- **MCP:** used when MCP plugin ids are passed to `Create`. The factory then builds `LMStudioNativeChatClient`
  over the native `POST /api/v1/chat`, the only endpoint that accepts `integrations`. The server runs the
  whole MCP tool loop. Conversation state stays server-side through `previous_response_id`, so only the newest
  user message is sent and RedStar's own history is a shadow copy. One client instance equals one
  conversation.

Plugin ids are worked out by `LMStudioAgentFactory.ResolveMcpPluginIds` via `ILMStudioMcpPluginSource`:

- **Where they come from.** The default source, `LMStudioMcpJsonPluginSource`, reads `~/.lmstudio/mcp.json`,
  so this works only when LM Studio runs on the same machine.
- **Requires a key.** It returns nothing when no API key is configured, because LM Studio refuses plugins
  without a token.
- **No config of its own.** `RedStarOptions` deliberately has no MCP settings.

`LMStudioAgentResponseExtractor` turns the native client's `tool_call.*` events (raw JSON strings) into
status labels. Everything from the OpenAI-compatible path yields null.

Model listing uses the native `GET /api/v0/models`, because `/v1/models` has no load state.
`LMStudioEndpoints.ServerRoot` strips the trailing `/v1` from `BaseUrl` to reach the native endpoints.

### Google AI (`Agents/GoogleAI`)

Built on the native `Google.GenAI` SDK (`Client.AsIChatClient`), not an OpenAI shim: Gemini-native features
like thinking mode don't survive an OpenAI-compatible endpoint. The transport is a `Func<HttpClient>` plugged
into `ClientOptions.HttpClientFactory`.

- **Thinking.** `ThinkingEffort` (`None`/`Low`/`Medium`/`High`; blank means the model default) and
  `IncludeThoughts` (default `true`) map to `ChatOptions.Reasoning`. Thoughts arrive as `TextReasoningContent`,
  which the hosts render generically, so the extractor is a no-op.
- **Sampling knobs.** `Temperature`, `TopP`, `TopK`, `MaxOutputTokens`, penalties, `Seed` and `StopSequences`
  map straight to `ChatOptions`. They default to Gemini's documented values and are config-only.
- **Hosted tools.** `HostedTools` is a `Dictionary<string,bool>` built with **`StringComparer.OrdinalIgnoreCase`**,
  so camelCase config keys still match the pre-populated entries. That was a real bug. Each name maps through
  one of two tables on `GoogleAIHostedTools`:
  - `MappedTools` (`GoogleSearch`, `CodeExecution`) become `ChatOptions.Tools` entries.
  - `NativeOnlyTools` (`UrlContext`) go into the `GenerateContentConfig` returned by
    `ChatOptions.RawRepresentationFactory`.

  The SDK appends the mapped tools to that config, so the two compose. **`CreateChatOptions` is the only place
  allowed to set `RawRepresentationFactory`.** A future raw-config need must extend that same config, or it will
  drop the native-only tools.
- **Client tools.** The optional `tools` parameter takes `AIFunction`s. When non-empty, the client is wrapped
  with `UseFunctionInvocation()`. Gemini's thought signatures on function calls are preserved by the SDK
  itself, as long as history keeps every `AIContent`. `ChatSession` does keep them; don't strip
  `TextReasoningContent` from history.

### OpenRouter (`Agents/OpenRouter`)

OpenAI SDK against `https://openrouter.ai/api/v1`. A key is required. `OpenRouterAttribution` adds the
`HTTP-Referer`, `X-OpenRouter-Title` and `X-OpenRouter-Categories` headers through a pipeline policy (chat) and
default headers (models). A blank `AppUrl` sends none of them. `DefaultModel` is a `vendor/model` slug, default
`openrouter/auto`. The extractor is a no-op.

### Kilo (`Agents/Kilo`)

OpenAI SDK against the Kilo AI Gateway, `https://ai-gateway.kilo.ai/api/v1`. The default model is
`kilo-auto/free`; other auto-routing ids include `kilo-auto/balanced` and `kilo-auto/frontier`.

- **Key optional.** Free models are served anonymously, rate-limited per IP, using the no-auth placeholder.
  Paid models fail with Kilo's own 401.
- **Organization header.** `OrganizationId`, when set, is sent as `X-KiloCode-OrganizationId` by
  `KiloHeaders`.
- **Key from a variable.** `KiloHeaders.ResolveApiKey` takes `ApiKey`, or the variable named by
  `ApiKeyEnvironmentVariable` (empty by default). An API key and a personal access token both go out as `Bearer`.
- **Public listing.** `GET /models` is public; the Bearer header is sent only when a key is set.
- **Extractor.** A no-op.

### IBM Bob (`Agents/IBMBob`)

OpenAI SDK against Bob's inference API, `https://api.us-east.bob.ibm.com/inference/v1`. Both hosts
wire it up (`--agent IBMBob`), like OpenRouter: no `ConditionalAuthHandler`, and the model must be listed.

- **Key required, read late.** `IBMBobHeaders.ResolveApiKey` takes `ApiKey`, or, when that is blank, the
  environment variable named by `ApiKeyEnvironmentVariable` (default `IBM_BOB_API_KEY`). So the key never has to
  sit in a config file. Factory and models client throw `InvalidOperationException` when neither holds one.
  Both take an optional `getEnvironmentVariable` lookup so tests never read the real machine's variable.
- **`Apikey` auth scheme.** Bob rejects `Bearer`. The SDK always sends `Bearer`, so `IBMBobHeaders.AuthPolicy`
  overwrites `Authorization` with `Apikey <key>`. It is added at `PipelinePosition.BeforeTransport` so it runs
  after the SDK's per-try auth policy; `PerCall` would be overwritten.
- **Routing headers.** `TeamId`/`InstanceId` are sent as `x-team-id`/`x-instance-id` when set. A General key
  needs the team; an Inference key doesn't.
- **Listing.** `GET /model/info` (LiteLLM shape: `model_name` + `model_info`). Hidden (`exposed: false`) and
  `completion_only` routes are dropped, and `mode: "embedding"` maps to `Type` `embeddings`. Every listed model is
  `Loaded: true`. A 403 with an HTML body is Cloudflare blocking the network, and is reported as such rather
  than as a bad key.
- **Partly verified wire facts.** IBM doesn't document the inference API. The routing header names and the
  `/model/info` and chat payload shapes still come from community clients (no successful response has been seen
  yet); check them against a real call before building more on them.
- **What a curl probe confirmed (December 2026).** Bob's origin answers `Bearer` with "invalid jwt string" and
  parses `Apikey`, so the scheme is right. `api.jp-tok.bob.ibm.com` reaches the origin on `/inference/v1/models`,
  `/model/info` and `/chat/completions` and answered a us-east key with "instance cannot be used in this
  region", so those paths exist and a key only works on its own instance's regional host. Point `BaseUrl` at
  that host.
- **User-Agent and the Cloudflare WAF.** `IBMBobHttpClient` adds `User-Agent: RedStar/<version>` when none is
  set, since `HttpClient` sends none. The us-east and eu-de hosts put a WAF rule ("Attention Required! / You are
  unable to access bob.ibm.com") in front of `/inference/*` and `/model/info` that some networks hit whatever the
  request carries, key or no key, while `/health` on the same host reaches the origin. Don't work around it by
  imitating a browser or IBM's own client; the fix is on IBM's side (allowlisting) or another network.
- **Extractor.** A no-op.

### Claude Code (`Agents/ClaudeCode`)

Not HTTP at all: `ClaudeCodeChatClient` drives the local `claude` CLI through an `IClaudeCodeProcessRunner`,
speaking its stream-json protocol, parsed by the pure `ClaudeCodeStreamJsonParser`.

- **Process modes.**
  - `PerTurn` (default): one process per turn, with `--session-id`, then `--resume`.
  - `LongLived`: one process fed stream-json over stdin.
- **Newest message only.** Only the newest user message is sent. The CLI's own session carries history, so
  RedStar's copy is a shadow.
- **Auth and flags.** `AuthMode` is `CliLogin` (keychain) or `ApiKey` (`ANTHROPIC_API_KEY`). `Bare` skips
  keychain reads, so `Bare` + `CliLogin` can never authenticate; the CLI warns about it. `StrictMcpConfig` passes
  `--strict-mcp-config` with no `--mcp-config`, so no MCP servers load, the user's claude.ai connectors included,
  and auth, hooks and CLAUDE.md are untouched.
- **Tool and budget settings.** `AllowedTools`, `DisallowedTools`, `PermissionMode` and `MaxBudgetUsd` pass
  straight through.
- **As a plain model.** `ClaudeCodeModelChatClient` (`ClaudeCodeAgentFactory.CreateModel`) is for a host that owns the
  history and the tool loop (`redstar-agent`). Each call is one `StatelessClaudeCodeProcessRunner` run with the whole
  conversation and the tool declarations on stdin, no built-in tools, no MCP and no session, in an empty folder.
  - Tool calls come back as a `<tool_calls>[...]</tool_calls>` text block; an invalid one is asked for once more.
  - `--settings` denies `Read`, because Claude Code otherwise attaches any file an `@path` in the prompt names, even
    with `--tools ""`. Don't drop it: tool output is part of the prompt.
  - Images (`DataContent`, JPEG/PNG/GIF/WebP) switch the run to `--input-format stream-json`, one user message with a text
    block and base64 image blocks. Other media, audio included, throws. The other two runners refuse images.
- **Failures.** A `result` line with `is_error` becomes `ClaudeCodeProcessException.FromResult`. Being signed out arrives
  that way (subtype `success`, text "Please run /login"), so the message adds `claude auth login`.
- **Prompts go over stdin** (`ClaudeCodeProcessLauncher.RunAsync`), never as an argument: Windows caps a command line at
  32,767 characters, and a leading `-` would be read as a flag.
- **Facts are captured, not guessed.** Wire-format facts (flags, JSON shapes) were captured from a real
  `claude` run (noted in the remarks with the CLI version). Re-verify against the real CLI before changing
  them.

## `ChatSession`

One conversation over one `AIAgent`:

- **History.** It lazily creates the framework `AgentSession` on the first `SendAsync`. The agent's chat history
  provider (`InMemoryChatHistoryProvider`) owns history; `Messages` reads it back.
- **Streaming.** `SendAsync(userText, onTextChunk, onUpdate, ct)` streams the turn. `onTextChunk` gets the
  answer text; `onUpdate` gets every raw `AgentResponseUpdate`, including reasoning, usage and tool events.
- **Failure handling.** History is committed only on success. If the call throws, neither side of the turn is
  stored.

`ChatSession` stays provider-agnostic. Provider behavior goes in factories and extractors.

## Response extraction

`IAgentResponseExtractor` (`TryGetToolStatus`, `TryGetWebSearchResults`) is how a host pulls provider-specific
side-channel data out of a streamed update without branching on the provider. Unsloth and LM Studio's native
path have real implementations; the others return null.

Reasoning text is **not** an extractor concern: it arrives as `TextReasoningContent` for every provider that
supports it.

## Telemetry

`RedStarTelemetry` is the only telemetry surface library code uses:

- **What it exposes.** `ActivitySource`, `Meter` (with `RequestCount`, `RequestDuration`, `StageDuration`), a
  settable `LoggerFactory` (default no-op), and `[LoggerMessage]` source-generated log methods.
- **No exporters here.** Library code only creates spans, metrics and logs. The hosts decide whether anything
  listens: the CLI's `TelemetryBootstrapper` builds the providers and exporters, and the agent configures none.
  With no listener, `StartActivity` returns null harmlessly, which is what tests rely on.
- **Package note.** The project file does reference `OpenTelemetry.Extensions.Hosting`, but no Base code uses
  it. Don't build on it here. The project also pins `System.Text.Json` (see "Framework versions move together"
  in the root guide); it is a security pin, not a feature dependency.

## Inference logging

`DbAIContextProvider`, an `AIContextProvider`, writes an `InferenceRequestPart` before and an
`InferenceResponsePart` after each run to Marten's `IDocumentStore`. Only the CLI registers Marten (from
`DbConnectionString`). The agent passes no store, and tests use a null store or the `InMemoryDocumentStore` fake.

## Adding a provider

This checklist covers all three projects.

**Base:**

1. Add the name to `AgentNames`.
2. Add the `<Provider>AgentOptions` record, the `AgentsOptions` property and the `ApplyOverrides` branch.
3. Create `Agents/<Provider>/` with the HttpClient, factory (`include_usage` + `WithInferenceLogging`), models
   client and extractor.
4. Add tests in `RedStar.UnitTest`, mirroring `OpenRouterTests`/`KiloTests`.

**CLI** (see [its guide](../RedStar.Cli/AGENTS.md#adding-a-provider-to-the-cli)):

5. Register the typed client in `Program.cs`, with `ConditionalAuthHandler` only if no-auth is allowed.
6. Add the branches in `ChatCommandHandler`, `ModelsCommandHandler` and `AgentConfigurationResolver`.
7. Inject the client in `ChatCommand` and `ModelsCommand`.
8. Update the `--agent` description in `CommonSettings` and the config template.

**Agent** (optional; see [its guide](../RedStar.Agent/AGENTS.md#adding-a-provider)):

9. Add the provider to `SupportedAgents`.
10. Add the `ProviderAgentBuilder` branch and the `Program.cs` registration.
11. Update the config, sample, and the launch.json picker.

**Docs:**

12. Update the root `AGENTS.md` providers table, both READMEs, and this file's per-provider notes.
