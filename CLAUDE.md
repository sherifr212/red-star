# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

RedStar is a .NET CLI for chatting with a locally/self-hosted LLM server (Unsloth Studio or LM Studio
— see `RedStarOptions.Agent`) over its OpenAI-compatible `/v1` API. It's a thin client: `RedStar.Cli`
(the `redstar` executable) drives
`RedStar.Base` (the client library), which wraps the official `OpenAI` .NET SDK via the
Microsoft Agent Framework's `AIAgent` abstraction (`Microsoft.Agents.AI`) rather than talking HTTP
directly for chat. `AIAgent` itself wraps `Microsoft.Extensions.AI`'s `IChatClient` — RedStar builds
the `IChatClient` exactly as before and wraps it one layer higher instead of consuming it directly.

See [README.md](README.md) for user-facing docs (features, flags, config keys, project layout). This
file is the deeper architectural walkthrough — the non-obvious invariants and gotchas a change here
needs to respect.

## Commands

The solution file lives at `src/RedStar.slnx` (not the repo root) — run dotnet commands from `src/`.

```
dotnet build RedStar.slnx
dotnet test RedStar.slnx
dotnet test RedStar.slnx --filter "FullyQualifiedName~ChatSessionTests"   # single test class
dotnet test RedStar.slnx --filter "FullyQualifiedName~SendAsync_MergesInstructions_IntoChatOptions"  # single test
dotnet run --project RedStar.Cli -- chat -p "hello"                      # one-shot prompt
dotnet run --project RedStar.Cli -- models                               # list models on the server
```

`chat` (and the root command, which behaves identically) accepts every shared flag; `models` only
takes `--agent`/`--endpoint`/`--api-key`. Long form and short-alias form, all flags spelled out:

```
dotnet run --project RedStar.Cli -- chat --endpoint "http://127.0.0.1:8888/v1" --api-key "ab-..." --model "unsloth/gemma-4-E4B-it-GGUF" --prompt "hello" --system "be terse"

dotnet run --project RedStar.Cli -- chat --endpoint "http://127.0.0.1:8888/v1" --api-key "ab-..." -m "unsloth/gemma-4-E4B-it-GGUF" -p "hello" -s "be terse"

dotnet run --project RedStar.Cli -- chat --agent LMStudio -p "hello"
```

`-m`/`-p`/`-s` are the only flags with short aliases (`--agent`/`--endpoint`/`--api-key` are
long-only). `--agent` selects which agent backend `--endpoint`/`--api-key`/`--model` apply to
(`Unsloth`, the default, or `LMStudio` — see [Config resolution](#config-resolution)). Omit
`--prompt` for an interactive session instead of a one-shot exchange. Any flag left out falls back
through the config layering described in [Config resolution](#config-resolution).

### Tests

Tests are split across two xUnit projects by what they exercise, not just by source location:
`RedStar.UnitTest` references only `RedStar.Base` and covers everything agent-agnostic (`ChatSession`,
`RedStarOptions`, and — under the `RedStar.Base.ModelListing` namespace (see
[Model resolution](#model-resolution)) — `ModelSelector`, `ModelsClient`, `ConditionalAuthHandler`, plus
the Unsloth agent factory/extractor). `RedStar.UnitTest.Cli` references both `RedStar.Base` and
`RedStar.Cli` and covers
`ChatCommandHandler`'s one-shot path and model-resolution branching. Keep new tests in whichever
project matches what they construct — a test that never touches `RedStar.Cli` types belongs in
`RedStar.UnitTest`, not the other way around, so `RedStar.UnitTest` doesn't regain a `RedStar.Cli`
reference by accretion.

`RedStar.Cli`'s classes (`ChatCommandHandler`, `ModelsCommandHandler`, `RedStarOptionsFactory`, ...)
are `internal`, exposed to `RedStar.UnitTest.Cli` via
`[assembly: InternalsVisibleTo("RedStar.UnitTest.Cli")]` in `RedStar.Cli/AssemblyInfo.cs`.
`ChatCommandHandler.RunAsync`/`ModelsCommandHandler.RunAsync` take optional trailing factory delegates
(`agentFactory`, `modelsClientFactory`) that default to their real production construction
(`UnslothAgentFactory.Create`/`new ModelsClient(options)`, or their LM Studio equivalents, depending on
`RedStarOptions.Agent`) — tests substitute `FakeChatClient`/`FakeModelsClient` there instead. This only
covers the one-shot path and model-resolution branching; the interactive REPL loop
(`Console.ReadLine`-driven) has no tests, since it isn't cheaply testable without redirecting stdin.

`FakeChatClient` is duplicated (not shared via a project reference) between `RedStar.UnitTest/Fakes/`
and `RedStar.UnitTest.Cli/Fakes/`, since `ChatSessionTests` (Base) and `ChatCommandHandlerTests` (Cli)
both need it and neither test project should depend on the other.

One consequence worth knowing: referencing `RedStar.Cli` from a test project transitively copies its
`appsettings.local.json` (git-ignored, but on a dev machine it holds a live API key) into that project's build output too — harmless
since `bin/`/`obj/` are git-ignored, but it means `RedStar.UnitTest.Cli` can't assume a blank-slate
environment and must only assert override *precedence*, not absolute "no config present" defaults.
`RedStar.UnitTest` no longer references `RedStar.Cli`, so it doesn't have this constraint.

## Architecture

### Project layout

`src/`: `RedStar.Base` (client library) ← `RedStar.Cli` (Spectre.Console.Cli entry point),
`RedStar.UnitTest`, and `RedStar.UnitTest.Cli` all depend on it; `RedStar.UnitTest.Cli` additionally
depends on `RedStar.Cli`.
`RedStar.Agent` (the `redstar-agent` tape agent, see [`RedStar.Agent`](#redstaragent-tape-agent)) also
depends only on `RedStar.Base` -- never on `RedStar.Cli` -- and is tested by `RedStar.UnitTest.Agent`;
`src/RedStar.Agent.slnx` holds just those three projects.

`RedStar.Base` is meant to host multiple agents over time — agent-specific code lives under
`RedStar.Base/Agents/<AgentName>/` (e.g. `RedStar.Base/Agents/Unsloth/UnslothAgentFactory.cs`,
namespace `RedStar.Base.Agents.Unsloth`; `RedStar.Base/Agents/LMStudio/LMStudioAgentFactory.cs`,
namespace `RedStar.Base.Agents.LMStudio`), while `ChatSession`/`RedStarOptions`/telemetry stay in the
top-level `RedStar.Base` namespace since they're agent-agnostic (they only know about `AIAgent`,
never about any one agent's specifics). There are two concrete agents now (Unsloth, LM Studio), and
still no generic pluggable-agent interface/registry — that's deliberate, not an oversight left over
from when there was only one: `RedStarOptions.Agent` (see [Config resolution](#config-resolution))
selects between them via a plain string (`AgentNames.Unsloth`/`AgentNames.LMStudio`), and
`ChatCommandHandler`/`ModelsCommandHandler` pick the right factory/response-extractor/models-client
with an explicit two-way switch on that string. A third agent grows that switch to three arms; a
registry only becomes worth its indirection well past that.

### `RedStar.Cli` structure

`Program.cs` wires a Spectre.Console.Cli `CommandApp<ChatCommand>` — `ChatCommand`
(`Commands/ChatCommand.cs`) is both the app's default command and the `chat` subcommand (which is
why `redstar -p "hi"` and `redstar chat -p "hi"` behave identically), and `ModelsCommand` is the
`models` subcommand.

Each `*Command` class under `Commands/` is thin Spectre glue only: it resolves options via
`RedStarOptionsFactory.Build` and delegates straight to `ChatCommandHandler`/`ModelsCommandHandler`,
which hold all the actual logic and know nothing about Spectre.Console.Cli.
`RedStarOptionsFactory.Build` centralizes the `appsettings.json` → `appsettings.local.json` → env
vars → `RedStarOptions.ApplyOverrides` layering (see [Config resolution](#config-resolution)) — both
commands call it instead of duplicating it.

`ConsoleOutput.Error` is a markup-capable `IAnsiConsole` pointed at stderr (`AnsiConsole`'s default
console only writes stdout), used for every warning/error message so streamed model output and error
text can't interleave on the same stream.

`Program.cs` hooks `Ctrl+C` into a `CancellationTokenSource` once at startup and passes its token into
`app.RunAsync(args, token)`; Spectre.Console.Cli (0.55.0+) forwards that same token into every
`AsyncCommand<T>.ExecuteAsync`'s `CancellationToken` parameter automatically, so commands don't need
their own cancellation wiring.

### Interactive chat rendering

`ChatCommandHandler` draws each turn as a sequence of boxed panels, not a single overwritten panel.

- **User turns**: `PrintUserMessageBox`/`ReadUserMessageBoxed` draw a box (top border, a `>` prompt,
  bottom border).
- **Assistant turns are multi-box**: `ProduceStageEventsAsync` translates a streamed
  `ChatSession.SendAsync` call into `StageEvent`s (reasoning text, tool-status labels, web-search hits,
  answer text chunks) on an unbounded `Channel`, each tagged with a `TurnStage`
  (`Other`/`Reasoning`/`Searching`/`Generating`). `RenderStageBoxesAsync` reads that channel and opens
  one `AnsiConsole.Live` region per run of same-stage events via `StageBox`, sealing it and opening the
  next once the stage changes — see the "Multi-box rendering" remarks there. Tool-status labels and
  web-search hits come from an injected `IAgentResponseExtractor` (`RunAsync`'s `responseExtractor`
  parameter, defaulting to `UnslothAgentResponseExtractor`) rather than `ProduceStageEventsAsync`
  calling a concrete agent's extraction statics directly — see
  [Agent response extraction](#agent-response-extraction).
- **Height overflow**: a still-growing box that would exceed `GetSafeBoxHeight()` (console height minus
  a margin) seals early and reopens as a same-stage "(cont'd)" continuation instead of letting
  Spectre's `Live` region silently crop it from the top once it overflows the console (see the remarks
  on `GetSafeBoxHeight`/`StageBox.EstimatedBodyLines`).
- **Copy links**: a sealed box's footer gets a "Copy" link to a temp `.txt` file of its raw text
  (`StageBox.EnsureCopyFileUri`) — it's a real OSC-8 terminal hyperlink, so most terminals (Windows
  Terminal included) require Ctrl+Click to open it, not a plain click; that's the terminal
  deliberately guarding against a click during text selection, not a bug. Continuation boxes in the
  same "(cont'd)" chain share one such file/URI (threaded through as `StageBox`'s
  `sharedCopyFilePath`/`priorChainText` constructor args, tracked across the chain by
  `RenderStageBoxesAsync`'s `chainCopyFilePath`/`chainText`), each rewriting it with the whole chain's
  text so far — otherwise every continuation box's Copy link would resolve to only its own fragment
  instead of the full message the height split cut apart.

**Concurrency gotcha**: `DrainStageAsync` (draining events into the current box), `TickFooterAsync`
(the once-a-second elapsed-time redraw), and the live-region's own redraw callback all read/write the
same `StageBox`'s internal `StringBuilder` and the same `LiveDisplayContext`, so they share one
`SemaphoreSlim(1, 1)` (`gate`) acquired via `WaitAsync`/`Release` around every mutation and every
`ctx.UpdateTarget`/`ctx.Refresh()` call — a plain `lock` doesn't work here since these call sites need
to hold it across `await`s (`Monitor` is thread-affine and can't cross an `await`). Skipping the gate
around a `StringBuilder.Append` while another task concurrently calls `.ToString()` corrupts its
internal chunk list and throws `ArgumentOutOfRangeException` ("chunkLength") out of
`StringBuilder.ToString()` — don't add a fourth mutator of a box's text/panel without taking the same
gate.

### Config resolution

`RedStarOptions`, bound from the `RedStar` section, is layered as `appsettings.json` →
`appsettings.local.json` → environment variables (`RedStar__*`) → CLI flags (`--agent`, `--endpoint`,
`--api-key`, `--model`), each layer overriding the last. `appsettings.json` is the checked-in template
listing every key with its default; `appsettings.local.json` holds the real API key/model for local
dev. Every `*.local.json` is git-ignored (`.gitignore`), in `src/` and in `build/` alike, because these
files hold real API keys -- never force-add one. `appsettings.json` is the tracked template; a tracked
reference for a local file, when there is one, is named `appsettings.local.sample.json` (copy it to
`appsettings.local.json`) and must never contain a real key. Add an `LMStudio`/`OpenRouter`/... section to
your local file, following `appsettings.json`'s template, to persist provider settings instead of passing
them as flags every run.

`RedStarOptions.Agent` (config key `RedStar:Agent`, env var `RedStar__Agent`, CLI flag `--agent`,
default `AgentNames.Unsloth`) selects which agent backend a run talks to — see
[Project layout](#project-layout) for how that selection is consumed. `RedStarOptions` is treated as a
"mega project" config root rather than a flat bag of Unsloth settings: agent-specific settings
(`BaseUrl`, `ApiKey`, `DefaultModel`, plus Unsloth's own `EnabledTools`) are nested under
`RedStarOptions.Agents.Unsloth`/`RedStarOptions.Agents.LMStudio` (`UnslothAgentOptions`/
`LMStudioAgentOptions` records, config keys `RedStar:Agents:Unsloth:*`/`RedStar:Agents:LMStudio:*`,
env vars `RedStar__Agents__Unsloth__*`/`RedStar__Agents__LMStudio__*`) instead of living flat on
`RedStarOptions` as if they were global. `RedStarOptions.ApplyOverrides`'s `agent`/`baseUrl`/`apiKey`/
`defaultModel` parameters apply the latter three to whichever single agent section `agent` (or,
unspecified, the already-configured `Agent`) resolves to — the other agent's section is always left
untouched by a given call. `Otel` stays top-level (`RedStarOptions.Otel`) since telemetry export is
genuinely agent-agnostic, not specific to any one agent.

`AgentsOptions`/`UnslothAgentOptions`/`LMStudioAgentOptions` are `record`s (not classes) specifically so
`RedStarOptions.ApplyOverrides` can rebuild them with `with` expressions rather than a deep-clone by
hand. `RedStarOptions.ApplyOverrides` implements the CLI-flags-win-if-non-blank step against whichever
single agent's section the resolved `Agent` points at (`Agents.Unsloth`'s three overridable fields, or
`Agents.LMStudio`'s); `Unsloth.EnabledTools` has no CLI flag (config/env-only), but
`ApplyOverrides` must still carry its value through into the new instance it returns — this list's
predecessor, a single `WebSearchEnabled` bool, was dropped (silently reset to `false`) for a while
because the method only copied the three overridable fields, and every CLI run rebuilds
`RedStarOptions` via `ApplyOverrides`. See the
`ApplyOverrides_PreservesEnabledTools_WhichHasNoCliOverride` test.

### Telemetry

`RedStarTelemetry` (`RedStar.Base`) is the ambient surface library code uses (`ActivitySource`,
`Meter`, a mutable `ILoggerFactory` defaulting to a no-op) — it references no OTel SDK package, only
BCL (`System.Diagnostics`) and `Microsoft.Extensions.Logging.Abstractions`, so
`ActivitySource.StartActivity` calls return `null` harmlessly (and logging is silently dropped) in
unit tests or any path that never runs the bootstrapper.

`RedStar.Cli/Telemetry/TelemetryBootstrapper.Configure` is the *only* place the OTel SDK/exporter/
instrumentation packages are referenced — it builds the `TracerProvider`/`MeterProvider`/
`ILoggerFactory` from `RedStarOptions.Otel` (`Enabled`, default `true`; `Endpoint`, default
`http://localhost:4317` — config/env-only like `EnabledTools`, no CLI flag) and assigns the logger
factory to `RedStarTelemetry.LoggerFactory`. `Program.cs` holds it in a `using` around `app.RunAsync`
so providers flush on normal exit, an unhandled exception, or Ctrl+C.

Each command (`chat`/`models`) opens its own root `Activity` inside
`ChatCommandHandler.RunAsync`/`ModelsCommandHandler.RunAsync` (not in `Program.cs`, since only
Spectre's parsed `CommandSettings` has the `--run-id` value) tagged `run.correlation.id` — from
`--run-id`, else the `REDSTAR_RUN_ID` env var, else a generated GUID — so every child span/log for that
invocation (chat turns, outbound HTTP calls via `AddHttpClientInstrumentation`) shares one trace ID.

Traces, metrics, and structured logs export to an OTLP collector (e.g. the standalone Aspire Dashboard
container) — never to the console or a file, so the boxed chat UI stays untouched.

### No-auth mode

An empty `ApiKey` (`RedStarOptions.Agents.Unsloth.ApiKey` or `Agents.LMStudio.ApiKey`) means "talk to a
server with no auth" — the default and expected state for LM Studio, which has authentication disabled
out of the box; Unsloth requires a bearer token, so this is the exceptional case there. Either way, the
OpenAI SDK requires a non-empty credential object, so `UnslothAgentFactory.Create`/
`LMStudioAgentFactory.Create` always pass a placeholder credential and rely on `ConditionalAuthHandler`
(a `DelegatingHandler`, `RedStar.Base.ModelListing` namespace — shared by both factories, plus attached
to the same named `HttpClient` in `Program.cs` that backs each agent's models client)
to strip the `Authorization` header from outgoing requests when no real key is configured. Don't try to
"fix" this by passing a null/empty credential to the SDK — it throws.

### Model resolution

`IModelsClient`/`ModelInfo`/`ModelSelector`/`ModelSelectionResult`/`ModelsClient` (Unsloth's
`IModelsClient` implementation) all live under `RedStar.Base.ModelListing` — pulled out of
`RedStar.Base`'s top-level namespace since model listing/selection is a distinct concern from the
agent-agnostic core (`ChatSession`/`RedStarOptions`). `ConditionalAuthHandler` lives there too (see
[No-auth mode](#no-auth-mode)) even though its own consumers (`Program.cs`'s DI registration,
`UnslothAgentFactory`/`LMStudioAgentFactory`'s placeholder credential) aren't exclusively
model-listing code — it was grouped with the models clients rather than left at `RedStar.Base`'s top
level or split per-agent, since it's shared infrastructure with no agent-specific logic of its own.
Each other agent's `IModelsClient` implementation (`LMStudioModelsClient`, `GoogleAIModelsClient`,
`ClaudeCodeModelsClient`) stays under its own `RedStar.Base.Agents.<AgentName>` namespace (see
[Project layout](#project-layout)) rather than moving into `ModelListing` too — only the
agent-agnostic pieces (the interface/records/selector) and Unsloth's own client live there.

`ChatCommandHandler.ResolveModelAsync` always lists models (via whichever `IModelsClient` the active
agent defaults to — see [Two HTTP paths, not one](#two-http-paths-not-one)) before building the chat
client, whether or not a default model is configured, so a bad model id is caught here — with a clear
error — instead of surfacing later as a misleading "the model returned no response" once the chat
stream unexpectedly ends empty (Unsloth just silently drops the connection for an unloaded/nonexistent
model rather than erroring).

Every outcome requires at least one model to be currently *loaded* — an id the server merely knows
about but hasn't loaded isn't usable — unless the caller opts into `allowJitLoad` (below), which only
`ChatCommandHandler` does for the LM Studio agent. `ModelSelector.SelectDefault` also excludes
embeddings-type models (`ModelInfo.Type == "embeddings"`, only ever populated by
`LMStudioModelsClient`; always null and therefore never excluded for Unsloth) from every rule below —
an embeddings model can't serve a chat request, so it must never be auto-selected or count toward
"multiple models loaded". Resolves in order:

1. **`allowJitLoad` is true and the configured default names a chat-capable model the server knows
   about but hasn't loaded** → succeeds immediately (`ModelSelectionSource.PendingJitLoad`), trusting
   the server to load it on the first request instead of failing. This is LM Studio's just-in-time
   loading; `ChatCommandHandler` passes `allowJitLoad: true` only when `RedStarOptions.Agent` is
   `AgentNames.LMStudio` — Unsloth has no equivalent capability, so this rule never fires for it.
2. **Zero (chat-capable) models loaded anywhere** → hard failure (graceful error, `ChatCommandHandler`
   exits 1).
3. **A configured default model, non-blank** → it must be one of the currently-loaded models, or
   resolution fails even though some *other* model is loaded — silently substituting a
   different model than the one configured would be misleading, so there's no fallback here, only an
   error+exit (`ModelSelectionSource.Explicit` on success).
4. **No default configured and exactly one (chat-capable) model is loaded** → that model is used
   (`ModelSelectionSource.Implicit`), with an informational message surfaced at startup and in
   telemetry, since it wasn't asked for by name.
5. **No default configured and multiple (chat-capable) models are loaded** → ambiguous, hard failure.

`ModelSelector.SelectDefault` returns a `ModelSelectionResult` (`Model`/`Source`/`InfoMessage` on
success, `ErrorMessage` on failure) rather than a bare model/`null`, so callers can distinguish *why*
resolution failed and which of the three success paths was taken.

`ChatCommandHandler.PrintStartupInfoBox` prints a boxed summary of the run's effective configuration
(which agent, endpoint, whether an API key is configured, the resolved model plus how it was picked,
every documented Unsloth tool's enabled/disabled state (via `UnslothTools.Known`, see
[Unsloth-specific request fields via `Patch`](#unsloth-specific-request-fields-via-patch)) when the
active agent has such a concept, telemetry export) once per run before any chat request goes out,
and mirrors the same fields
onto the run's OTel activity as `redstar.config.*` tags plus one structured log line, so the resolved
configuration is recoverable from telemetry too.

### Unsloth-specific request fields via `Patch`

Unsloth's API extends OpenAI's chat-completions schema with fields the OpenAI SDK doesn't model
(`enable_thinking`, `enable_tools`, `enabled_tools`, `session_id`). These get attached through
`OpenAI.Chat.ChatCompletionOptions`'s experimental `Patch` property
(`System.ClientModel.Primitives.JsonPatch`, gated behind diagnostic `SCME0001` — suppress locally with
a scoped `#pragma`, don't blanket-suppress project-wide), then handed to `Microsoft.Extensions.AI` via
`ChatOptions.RawRepresentationFactory`. See `UnslothAgentFactory.CreateChatOptions` for the current
example: whenever `RedStarOptions.Agents.Unsloth.EnabledTools` is non-empty, it sends `enable_tools:
true` and `enabled_tools` as that list verbatim. `EnabledTools` is free-form (any string Unsloth's
server recognizes works, not just the documented `python`/`bash`/`web_search` three catalogued in
`RedStar.Base.Agents.Unsloth.UnslothTools.Known`) — adding a newly-documented Unsloth tool needs no
code change here, only a config value; `UnslothTools.Known` only exists so
`ChatCommandHandler.PrintStartupInfoBox` (see [Model resolution](#model-resolution)) can enumerate
every documented tool's on/off state at startup, not to gate what `CreateChatOptions` will send.

`Create` composes that `ChatOptions` as the built agent's *default* `ChatOptions` (via
`ChatClientAgentOptions`), so it applies to every run automatically instead of every call site having
to remember to pass it alongside `SendAsync`.

Extending to other Unsloth-specific fields follows the same pattern: build/extend the
`ChatCompletionOptions` inside `CreateChatOptions`, not inside `ChatSession`, which stays
agent-agnostic (it only knows about `AIAgent`, never about Unsloth or HTTP).

### Agent response extraction

`IAgentResponseExtractor` (`RedStar.Base/IAgentResponseExtractor.cs`, top-level namespace —
agent-agnostic like `ChatSession`/`RedStarOptions`) is the seam for pulling provider-specific
side-channel data out of a streamed `AgentResponseUpdate`: `TryGetToolStatus` (a human-readable
tool-activity label) and `TryGetWebSearchResults` (a completed search-hit list, `WebSearchResult`
records). `RedStar.Base.Agents.Unsloth.UnslothAgentResponseExtractor` unwraps Unsloth's custom
`tool_status`/`tool_end` SSE events, which sit outside the OpenAI chat-completions chunk schema, from
`AgentResponseUpdate.RawRepresentation`. `RedStar.Base.Agents.LMStudio.LMStudioAgentResponseExtractor`
is a deliberate no-op (both methods always return null) — LM Studio's OpenAI-compatible streaming
carries no equivalent custom SSE events, so there's nothing to unwrap; see
[LM Studio agent](#lm-studio-agent).

`ChatCommandHandler.RunAsync` takes an optional `responseExtractor` parameter (same
inject-for-tests pattern as `agentFactory`/`modelsClientFactory`), defaulting to
`new UnslothAgentResponseExtractor()` or `new LMStudioAgentResponseExtractor()` depending on
`RedStarOptions.Agent`; `ProduceStageEventsAsync` calls the interface, never a concrete agent's type,
so each agent plugs in its own extractor without any agent-type branching below
`ChatCommandHandler.RunAsync` itself. Tests substitute `FakeAgentResponseExtractor`
(`RedStar.UnitTest.Cli/Fakes/`) here instead of depending on real Unsloth SSE JSON shapes.

### LM Studio agent

`RedStar.Base.Agents.LMStudio.LMStudioAgentFactory.Create` builds the LM Studio agent the same way
`UnslothAgentFactory.Create` builds Unsloth's — same `OpenAIClient`/`ConditionalAuthHandler` shape,
default endpoint `http://127.0.0.1:1234/v1` (LM Studio's default local server port) — but with no
`CreateChatOptions`/`Patch` step: LM Studio's tool-calling/structured-output/streaming all use the
standard OpenAI schema that the OpenAI SDK/`Microsoft.Extensions.AI` already model directly, unlike
Unsloth's `enable_tools`/`enabled_tools` extension (see
[Unsloth-specific request fields via `Patch`](#unsloth-specific-request-fields-via-patch)).

Model listing goes through `LMStudioModelsClient`, not a config of the shared `ModelsClient` —
LM Studio's OpenAI-compatible `GET /v1/models` (what `ModelsClient` calls for Unsloth) reports no
load-state field at all, so `LMStudioModelsClient` instead calls LM Studio's *native*
`GET /api/v0/models`, which reports `state` (loaded/not-loaded), `type` (llm/vlm/embeddings),
`max_context_length`, and `quantization` per model. That endpoint hangs off the server root rather
than the `/v1` OpenAI-compat prefix `LMStudioAgentOptions.BaseUrl` is configured with, so
`LMStudioModelsClient` derives the root by stripping a trailing `/v1`. These extra fields are why
`ModelInfo` grew nullable `Type`/`MaxContextLength`/`Quantization` properties (always null from
Unsloth's `ModelsClient`, which has no equivalent JSON to populate them from) — `Type` feeds
`ModelSelector`'s embeddings-model exclusion (see [Model resolution](#model-resolution)), and all
three surface as an extra "Details" column in `redstar models`'s output.

LM Studio can load a downloaded-but-not-currently-loaded model on demand when a request references it
(just-in-time loading) instead of requiring it pre-loaded like Unsloth does — `ChatCommandHandler`
passes `allowJitLoad: true` to `ModelSelector.SelectDefault` only for this agent, see
[Model resolution](#model-resolution) for the resulting `ModelSelectionSource.PendingJitLoad` outcome.
LM Studio's server also has authentication disabled by default (unlike Unsloth, which requires a
bearer token) — `ChatCommandHandler` skips the "no API key configured" warning entirely for this
agent rather than printing Unsloth's wording, which would be actively wrong here.

### Google AI agent

`RedStar.Base.Agents.GoogleAI.GoogleAIAgentFactory.Create` builds the Gemini agent on the native
`Google.GenAI` .NET SDK (`Client.AsIChatClient(modelId)`, `Microsoft.Extensions.AI.GoogleGenAIExtensions`)
rather than the OpenAI SDK Unsloth/LMStudio use — Microsoft Agent Framework's OpenAI-shaped
abstractions don't cleanly cover Gemini/Gemma-family quirks (role handling, tool-declaration format,
and especially "thinking mode": Gemma's reasoning trace is supposed to come back as a distinct block,
but that separation isn't reliable through an OpenAI-compatible shim). `Google.GenAI`'s own
`IChatClient` implementation maps `ChatOptions.Reasoning` directly onto Gemini's native
`ThinkingConfig` and emits thought text as a distinct `TextReasoningContent` (vs. plain `TextContent`
for the answer) — `RedStar.Cli.ChatEngine`'s existing `TextReasoningContent` handling (added for
Unsloth but agent-agnostic) picks this up for free, so no `ChatEngine`/`IAgentResponseExtractor`
changes were needed to wire thinking mode up; `GoogleAIAgentResponseExtractor` stays a no-op, same as
`LMStudioAgentResponseExtractor`.

`GoogleAIAgentFactory.Create` still takes the caller's named `HttpClient` (same
`IHttpClientFactory` pipeline as Unsloth/LMStudio), but plugs it into `Google.GenAI.Types.ClientOptions
.HttpClientFactory` (a `Func<HttpClient>`, lazily invoked and cached by the SDK's `ApiClient`) instead
of `OpenAIClientOptions.Transport`/`HttpClientPipelineTransport`. No `ConditionalAuthHandler` is
registered on this agent's named client (`Program.cs`) — unlike Unsloth/LMStudio's optional no-auth
mode, Gemini always requires a real API key, and the SDK sets its own `x-goog-api-key` header
directly rather than via a `DelegatingHandler`; `GoogleAIAgentFactory.Create` throws
`InvalidOperationException` up front when `Agents.GoogleAI.ApiKey` is empty rather than silently
sending an unauthenticated request.

`Agents.GoogleAI.ThinkingEffort` (one of `Microsoft.Extensions.AI.ReasoningEffort`'s
`None`/`Low`/`Medium`/`High`, matched case-insensitively; blank/unrecognized means "don't set it,
let the model default apply") and `Agents.GoogleAI.IncludeThoughts` (default `true`) are mapped onto
`ChatOptions.Reasoning` by `GoogleAIAgentFactory.CreateChatOptions`. Unlike every other GoogleAI
tunable, these two **do** have CLI flags (`--thinking-effort`/`--include-thoughts` on `ChatSettings`,
threaded through `ChatCommand` → `RedStarOptionsFactory.Build` → `RedStarOptions.ApplyOverrides` via a
`GoogleAIOverrides` record — the same "extra per-agent overrides object" pattern as
`ClaudeCodeOverrides`) since thinking mode is the one Gemini-specific knob users are expected to flip
per-run rather than leave pinned in config; the inference-sampling knobs below stay config/env-only,
same precedent as `UnslothAgentOptions.EnabledTools`. `IncludeThoughts` defaulting to `true` is
deliberate: silently losing thinking-mode output is exactly the bug this SDK swap fixes, so the safe
default surfaces it rather than dropping it.

`GoogleAIAgentFactory.Create` also takes an optional `tools` parameter (`IEnumerable<AITool>`) — a
pure injection point, not wired to any concrete tool today. When non-empty, `CreateChatOptions` sets
`ChatOptions.Tools` and `Create` wraps the built `IChatClient` with `.AsBuilder().UseFunctionInvocation()
.Build()` so the framework drives the multi-turn tool-calling loop (`FunctionCallContent`/
`FunctionResultContent`) automatically instead of RedStar hand-rolling dispatch. Gemini requires a
"thought signature" on any function-call part sent back to it, and — per the *Gemma-specific tricks*
called out in the original Google.GenAI-adoption issue — that signature needs to survive across turns
when a tool call is involved but shouldn't need manual stripping/preserving logic elsewhere: this is
already handled entirely inside the `Google.GenAI` SDK's own message-to-request conversion (verified
against its source), which looks for the `TextReasoningContent` immediately following a
`FunctionCallContent` in history and reuses its `ProtectedData` as the signature, or substitutes its
own "skip validation" placeholder when none is present (e.g. `IncludeThoughts = false`). RedStar's
only obligation is to not break that: `ChatSession` already preserves every `AIContent` the model
returns (including `TextReasoningContent`) verbatim in history (see its remarks), so no extra
stripping/preserving code was needed in this codebase — a future tool just needs to be built as an
`AIFunction` and passed through this `tools` parameter.

`Agents.GoogleAI.HostedTools` (`Dictionary<string, bool>`, keyed by `GoogleAIHostedTools`'
`GoogleSearch`/`CodeExecution`/`UrlContext` constants, every key pre-populated `false` via
`GoogleAIHostedTools.Known`, **constructed with `StringComparer.OrdinalIgnoreCase`** so a config author
writing the natural camelCase spelling still matches -- see the property's remarks for the bug this
fixed) turns on Gemini's built-in, server-side tools -- unlike the `tools` injection point above, these
execute entirely on Google's side and never round-trip a `FunctionCallContent`/`FunctionResultContent`
back through RedStar, so they need no `UseFunctionInvocation()` wrapping. Which mechanism a given hosted
tool uses is looked up from two tables on `GoogleAIHostedTools` rather than hardcoded per-tool branches
in `CreateChatOptions`: `MappedTools` (`GoogleSearch`/`CodeExecution` today) holds a
`Func<AITool>` per name, translated by the `Google.GenAI` SDK's `IChatClient` into Gemini's native
`googleSearch`/`codeExecution` tool entries and merged into the same `ChatOptions.Tools` list as any
client-injected `tools`; `NativeOnlyTools` (`UrlContext` today) holds a `Func<Google.GenAI.Types.Tool>`
per name for tools with no `Microsoft.Extensions.AI`-modeled equivalent -- `CreateChatOptions` collects
every enabled one into a single list and hands it to `ChatOptions.RawRepresentationFactory` as a
`GenerateContentConfig`. The SDK's `CreateRequest` starts from whatever that factory returns and
*appends* the `ChatOptions.Tools`-derived entries to its already-non-null `Tools` list, so the two
mechanisms compose safely rather than one clobbering the other. **`CreateChatOptions` is the only place
in the GoogleAI agent that sets `ChatOptions.RawRepresentationFactory`** -- any future raw-config need
(e.g. safety settings) must extend the same accumulated `NativeOnlyTools` list rather than overwrite the
factory outright, or it will silently drop whichever native-only hosted tools were also requested.
Extending to a future Gemini-native tool is a one-line addition to whichever table fits, not a new
branch: a newly-`Microsoft.Extensions.AI`-modeled one goes in `MappedTools`, everything else in
`NativeOnlyTools`. The `Dictionary<string, bool>` shape (rather than `UnslothAgentOptions.EnabledTools`'s
free-form empty list) is deliberate: the checked-in config template lists every known hosted tool with
its own explicit switch, so enabling one never requires knowing its exact key name up front. (Gemini's
own docs describe built-in tools and custom function declarations as combinable in recent model
versions via "tool context circulation" -- `CreateChatOptions` does not block combining `HostedTools`
with the `tools` injection point, which matches that.)

`GoogleAIAgentOptions` also carries Gemini's inference-sampling knobs --
`Temperature`/`TopP`/`TopK`/`MaxOutputTokens`/`FrequencyPenalty`/`PresencePenalty`/`Seed`/
`StopSequences` -- which `CreateChatOptions` copies straight onto the matching `ChatOptions` property
(`ChatOptions.Temperature`/`.TopP`/etc. are all natively modeled by `Microsoft.Extensions.AI`, so
unlike Unsloth's `enable_tools` there's no `Patch`/`RawRepresentationFactory` step needed -- the
`Google.GenAI` SDK's `IChatClient` maps them into Gemini's `GenerateContentConfig` itself). These
default to Gemini's own documented values (`Temperature = 1.0`, `TopP = 0.95`, `TopK = 40`,
`MaxOutputTokens = 8192`) rather than being left unset, so the checked-in config template shows real
tunable starting points instead of blank knobs; `FrequencyPenalty`/`PresencePenalty` default to `0.0`
(no penalty, since Gemini has no non-zero documented default) and `Seed` defaults to `null`
(non-deterministic sampling, since there's no reasonable fixed seed to default to). All
config/env-only, no CLI flags, same precedent as `ThinkingEffort` above.

`GoogleAIModelsClient` is unaffected by this SDK swap — it already talks to Gemini's native
`GET v1beta/models` REST endpoint by hand (never went through the OpenAI SDK), so it needs no change;
see [Two HTTP paths, not one](#two-http-paths-not-one).

### OpenRouter agent

`RedStar.Base.Agents.OpenRouter` (`--agent OpenRouter`, `AgentNames.OpenRouter`) is a hosted OpenAI-compatible
gateway (default `https://openrouter.ai/api/v1`). `OpenRouterAgentFactory.Create` mirrors
`LMStudioAgentFactory` (OpenAI SDK, `stream_options.include_usage` via `Patch`) but, like GoogleAI, has no
no-auth mode: both the factory and `OpenRouterModelsClient` throw `InvalidOperationException` on an empty
`Agents.OpenRouter.ApiKey`, and no `ConditionalAuthHandler` is attached to `OpenRouterHttpClient`.
Config: `RedStar:Agents:OpenRouter:{BaseUrl,ApiKey,DefaultModel}` (`DefaultModel` is a `vendor/model` slug,
default `openrouter/auto`). `OpenRouterModelsClient` lists `GET /models`, reporting every model as loaded.
The response extractor is a no-op.

### Kilo agent

`RedStar.Base.Agents.Kilo` (`--agent Kilo`, `AgentNames.Kilo`) is the hosted Kilo AI Gateway, OpenAI-compatible
(default `https://ai-gateway.kilo.ai/api/v1`). `KiloAgentFactory.Create` mirrors `OpenRouterAgentFactory`
(OpenAI SDK, `include_usage` via `Patch`), but **unlike OpenRouter it has a no-auth mode**: the gateway serves
free models (`:free` ids, `kilo-auto/free` -- the default `DefaultModel`) anonymously, rate-limited per IP, so
an empty `Agents.Kilo.ApiKey` uses the same placeholder-credential + `ConditionalAuthHandler` pattern as LM Studio
(see [No-auth mode](#no-auth-mode)); `KiloHttpClient` gets the handler in both `Program.cs`s. `KiloModelsClient`
lists the public `GET /models` (Bearer only when a key is set), reporting every model as loaded.
`Agents.Kilo.OrganizationId`, when set, is sent as `X-KiloCode-OrganizationId` on chat requests (`KiloHeaders`).
Config: `RedStar:Agents:Kilo:{BaseUrl,ApiKey,DefaultModel,OrganizationId}`. The response extractor is a no-op.

### Inference logging (`RedStar.Base.Persistence`)

`DbAIContextProvider` (an `AIContextProvider`) writes an `InferenceRequestPart` before and an
`InferenceResponsePart` after every agent run to Marten's `IDocumentStore` (Postgres, registered in
`RedStar.Cli/Program.cs` from `RedStarOptions.DbConnectionString`). Every agent factory takes an optional
`IDocumentStore? documentStore` and attaches the provider through the single
`ChatClientAgentOptions.WithInferenceLogging(documentStore)` extension -- don't construct
`DbAIContextProvider` in a factory directly. A `null` store means no logging (the provider is simply not
attached), which is what unit tests rely on; tests that want to assert what gets persisted use
`RedStar.UnitTest/Fakes/InMemoryDocumentStore` (a `DispatchProxy`-based fake that records inserted
documents in a list on `SaveChangesAsync`).

### Two HTTP paths, not one

`ModelsClient` (Unsloth, `GET /v1/models`) and `LMStudioModelsClient` (LM Studio, `GET /api/v0/models`
— see [LM Studio agent](#lm-studio-agent) for why a different endpoint) are both plain hand-rolled
`HttpClient`/`System.Text.Json` clients — neither goes through the OpenAI SDK, the `Google.GenAI` SDK,
or `IChatClient`, because model listing isn't part of that abstraction (`GoogleAIModelsClient` follows
the same pattern — see [Google AI agent](#google-ai-agent)). Chat completions go through
`UnslothAgentFactory`/`LMStudioAgentFactory` → OpenAI SDK → `IChatClient` → `AIAgent`, or
`GoogleAIAgentFactory` → `Google.GenAI` SDK → `IChatClient` → `AIAgent`. Keep that split in mind when
adding features: "does this belong on the models endpoint or the chat endpoint" determines which
client it touches.

### `ChatSession`

Binds to a single `AIAgent` (passed in its constructor) and represents one conversation with it. It
lazily creates the framework's `AgentSession` on the first `SendAsync` call and lets the agent's chat
history provider (`InMemoryChatHistoryProvider` by default) own message history — `ChatSession` no
longer tracks messages itself; `Messages` reads them back via
`AgentSessionExtensions.TryGetInMemoryChatHistory`.

The system prompt is no longer a runtime `ChatSession` call: it's supplied once as `instructions` to
`UnslothAgentFactory.Create`, which becomes the agent's `Instructions` and is merged into
`ChatOptions.Instructions` on every run by `ChatClientAgent` — it is *not* injected as a
`ChatRole.System` message.

History is only committed after a successful response (nothing is persisted, on either side of the
turn, if the call throws). Tests fake the underlying model with `FakeChatClient`
(`RedStar.UnitTest/Fakes/`, still a plain `IChatClient`) wrapped in a real `ChatClientAgent`, and
assert via `FakeChatClient.LastMessages`/`LastOptions` plus `ChatSession.Messages`.

### `RedStar.Agent` (tape agent)

A separate console app (`redstar-agent`, built to `build/agent/` so its `appsettings*.json` don't collide
with `redstar`'s in `build/`) implementing [tape.systems](https://tape.systems/)' tape/anchor/handoff model
on top of `RedStar.Base`'s GoogleAI/LMStudio/OpenRouter/Kilo factories. See `src/RedStar.Agent/README.md` for the concept
mapping. Invariants a change must keep:

- **The tape is append-only.** `ITapeStore` has no update/delete; `SeedAsync` only writes into an empty
  tape (fork start). Corrections, merges and compactions are all *new* entries. `TapeEntry.Payload`/`Meta`
  are `JsonElement`s precisely so a read entry can't be mutated.
- **The runner owns the loop, not the framework.** `TapeAgentRunner` passes tape tools per call as
  `AIFunctionFactory.CreateDeclaration` declarations (never `AIFunction`s, never through the factories'
  `tools` parameter), so `ChatClientAgent`'s built-in `FunctionInvokingChatClient` hands every
  `FunctionCallContent` back instead of invoking it. That is what lets each call/result be recorded and
  the view be rebuilt from the tape before every step (a `tape_handoff` mid-run moves the origin for the
  very next step). Every model call runs with `session: null`: the agent's own chat history provider is
  deliberately unused -- the tape is the only history.
- **Views are derived.** `ViewAssembler` reads strictly after the latest anchor, drops `meta.context=false`
  entries, opens with the anchor's inherited state as a user-role note, keeps only tool calls whose result
  is also in view (a handoff splits a call from its result across the anchor), defers correction/anchor
  notes past open tool batches, and guarantees a leading user turn.
- **The command line sets only the provider and its model.** `AgentSettings` has `--agent`, `--model` and
  `-p` (the turn's input) and nothing else -- endpoints, keys, thinking/sampling and every `TapeAgent:*`
  setting are configuration-only by design; don't add flags for them. `AgentOptionsFactory` binds the same
  `RedStar:Agents:{GoogleAI,LMStudio,OpenRouter,Kilo}` sections as `redstar` but ignores `RedStar:Agent` (so a
  `RedStar__Agent=Unsloth` set for the CLI can't leak in). Provider precedence is `--agent` >
  `TapeAgent:DefaultProvider` (the agent's own key) > GoogleAI; an unsupported value in either is an error
  naming its source. A new provider = an entry in `SupportedAgents`, a branch in `ProviderAgentBuilder`, and a
  typed `HttpClient` registration in the agent's `Program.cs`.
- `src/RedStar.Agent.slnx` is the agent-only solution (Base, Agent, `RedStar.UnitTest.Agent`); keep it in step
  with `RedStar.Agent`'s project references.
- No `IDocumentStore` is passed to the factories (no Marten/Postgres dependency); the tape is the record.

