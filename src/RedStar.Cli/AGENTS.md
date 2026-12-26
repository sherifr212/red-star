# AGENTS.md -- RedStar.Cli (`redstar`)

Scoped guide for `src/RedStar.Cli`, the Spectre.Console chat CLI. Read the root [AGENTS.md](../../AGENTS.md)
first. For provider behavior, read [RedStar.Base's guide](../RedStar.Base/AGENTS.md). Tests for this project
are in `src/RedStar.UnitTest.Cli`; see [its guide](../RedStar.UnitTest.Cli/AGENTS.md).

## Layout

| File | Role |
| --- | --- |
| `Program.cs` | UTF-8 console setup, Ctrl+C, DI (typed HttpClients, Marten), telemetry bootstrap, `CommandApp<ChatCommand>` |
| `Commands/` | Thin Spectre glue: `ChatCommand`, `ModelsCommand`, and their settings `ChatSettings : CommonSettings` |
| `RedStarOptionsFactory.cs` | Builds `RedStarOptions`: `appsettings.json` -> `appsettings.local.json` -> env vars -> `ApplyOverrides(flags)` |
| `Infrastructure/AgentConfigurationResolver.cs` | Turns `RedStarOptions` into `ActiveAgentSettings` (name, endpoint, key, tools and known tools) for the active provider |
| `ChatCommandHandler.cs` | `chat`: picks the provider's factory, extractor and models client; resolves the model; prints the startup box; runs one-shot or the REPL |
| `ChatEngine.cs` | One turn: streams `ChatSession.SendAsync` into stage events and renders them as boxes |
| `ModelsCommandHandler.cs` | `models`: lists the active provider's models as a table |
| `Rendering/` | `StageBox`, `StageEvents` (`TurnStage`, `StageEvent`), console box helpers, the startup info box and per-provider renderers, model table renderers |
| `Telemetry/TelemetryBootstrapper.cs` | The only place OTel SDK, exporter and instrumentation packages are used |
| `ConsoleOutput.cs` | `ConsoleOutput.Error`: an `IAnsiConsole` on **stderr** |

Every type is `internal` and visible to `RedStar.UnitTest.Cli` through `AssemblyInfo.cs`.

## Commands and flags

`ChatCommand` is both the default command and `chat`, so `redstar -p hi` and `redstar chat -p hi` are the same.
`ModelsCommand` is `models`. Parsing is strict: an unknown flag is an error.

- **Shared (`CommonSettings`, both commands):** `--agent`, `--endpoint`, `--api-key`, `--run-id`.
- **`chat` only (`ChatSettings`):**
  - `-m|--model`, `-p|--prompt`, `-s|--system`.
  - ClaudeCode flags, collected into `ClaudeCodeOverrides`: `--claude-cli-path`, `--claude-auth-mode`,
    `--claude-bare`, `--claude-process-mode`, `--claude-working-dir`, `--claude-allowed-tools`,
    `--claude-disallowed-tools`, `--claude-permission-mode`, `--claude-max-budget-usd`.
  - GoogleAI flags, collected into `GoogleAIOverrides`: `--thinking-effort`, `--include-thoughts`.
- **Short aliases:** only `-m`, `-p` and `-s`.

Everything else (sampling knobs, `EnabledTools`, `HostedTools`, `Otel`, `DbConnectionString`, ...) is
config/env-only. Add a flag only for something a user flips per run. Each new flag goes through
`RedStarOptionsFactory.Build` into `ApplyOverrides`; never patch options after the fact.

The `*Command` classes only build options and call the handlers. **The handlers hold the logic and know nothing
about Spectre.Console.Cli.** Keep it that way so the handlers stay testable.

## Provider selection in the handlers

`ChatCommandHandler.RunAsync` and `ModelsCommandHandler.RunAsync` choose the provider's pieces with an explicit
ternary chain on the active agent name: the agent factory, the `IAgentResponseExtractor` and the
`IModelsClient` factory.

Each piece is also an optional parameter (`agentFactory`, `modelsClientFactory`, `responseExtractor`,
`documentStore`, `lmStudioMcpPluginSource`, `runId`). Production gets the real ones; tests inject fakes. The
typed HttpClient parameters are null only in tests, which always inject the factories, so the `!` in the
default lambdas is safe.

Chat run order:

1. **Root span.** Open the `redstar.chat` span tagged `run.correlation.id` (from `--run-id`, else
   `REDSTAR_RUN_ID`, else a new GUID).
2. **MCP check (LM Studio only, real factory only).** Resolve the MCP plugin ids. Print why MCP is off, or which
   plugins are on.
3. **Config warnings.** Unsloth with no key gets a hint. ClaudeCode gets an `ApiKey` mode without a key warning,
   and a `Bare` + `CliLogin` warning.
4. **Model.** ClaudeCode passes `DefaultModel` straight through, where empty means the CLI's own default. Every
   other provider goes through `ResolveModelAsync`, which **always lists models** and runs
   `ModelSelector.SelectDefault`, with `allowJitLoad` only for LM Studio. A failure prints the reason and exits 1.
5. **Startup box.** `ChatStartupConsole.PrintStartupInfoBox` shows agent, endpoint, whether a key is configured,
   the model and how it was picked, tools or hosted tools, and telemetry. The same facts go onto the span as
   `redstar.config.*` tags and into one log line. Per-provider rows come from `IAgentStartupInfoRenderer`
   implementations (Default, ClaudeCode, GoogleAI). **Never print or tag a key's value**; GoogleAI's config JSON
   is sanitized first.
6. **Run.** Build the agent and a `ChatSession`. With `-p`, run one turn and exit. Otherwise run the REPL until
   `exit`/`quit`, Ctrl+C, or stdin EOF. EOF is logged separately, with the idle time, to help diagnose sessions
   that drop silently.

## Rendering pipeline (`ChatEngine` + `Rendering/`)

A turn renders as a **sequence of boxes**, one per run of same-stage events, not one panel that keeps being
overwritten.

- **Producer** (`ProduceStageEventsAsync`): turns `ChatSession.SendAsync` callbacks into `StageEvent`s on an
  unbounded single-reader `Channel`:
  - `TextReasoningContent` becomes `Reasoning`.
  - Extractor tool status and search hits become `Searching`.
  - Answer text becomes `Generating`.
  - The trailing `UsageContent` is tagged with the last stage, so only the final box's footer shows tokens and
    speed.

  It completes the channel normally or with the exception.
- **Consumer** (`RenderStageBoxesAsync`): opens one `AnsiConsole.Live` region per stage run through `StageBox`.
  It seals the region when the stage changes, so Spectre leaves the last frame on screen. The first box is a
  plain `Other` spinner. One `Stopwatch` spans the whole turn, so footers show total elapsed time.
  `StageDuration` is recorded once per real stage change, not once per box.
- **Height overflow:** a growing box that would exceed `ChatEngineConsoleHelper.GetSafeBoxHeight()` (window
  height minus 3) seals and reopens as a same-stage "(cont'd)" box. Otherwise Spectre's `Live` silently crops
  it from the top.
- **Copy links:** a sealed box's footer has an OSC-8 "Copy" link to a temp `.txt` of its text. Terminals usually
  need Ctrl+Click; that is deliberate on their side, not a bug. A "(cont'd)" chain shares one file
  (`sharedCopyFilePath`/`priorChainText`), and each box rewrites it with the whole chain so far.
- **Markdown:** only the `Generating` box renders Markdown, with FIGlet headers and `#`-wrapping turned off.
- **Redirected stdout:** `AnsiConsole.Live` throws without a console (Spectre issue #1393), so each box is
  written once, fully formed, when its stage ends. `Program.cs` likewise guards `Console.OutputEncoding`.
- **Empty answer:** if no `Generating` text arrived, the CLI prints a hint. Usually a server-side tool failed and
  the server dropped the stream.

**Concurrency gotcha.** Three things touch the same `StageBox` `StringBuilder` and `LiveDisplayContext`
concurrently:

- `DrainStageAsync`, which appends events.
- `TickFooterAsync`, which redraws once a second.
- The live region's own redraw.

They all take one `SemaphoreSlim(1, 1)` (`gate`) around every mutation and every `UpdateTarget`/`Refresh`. It
has to be a semaphore because the holders `await` while holding it, and `lock` can't span an `await`.
Appending to the `StringBuilder` while another task calls `ToString()` corrupts it: `ArgumentOutOfRangeException`
"chunkLength". **Any new mutator of a box must take the same gate.**

## Output streams

The model's answer goes to stdout (`AnsiConsole`). Every warning, error and status line goes to
`ConsoleOutput.Error` (stderr), so streamed output and errors never interleave on one stream and stdout stays
pipeable.

## Dependency injection and hosting (`Program.cs`)

- **HttpClients.** Each HTTP provider has a typed client, `services.AddHttpClient<T>()`. `ConditionalAuthHandler`
  is attached for Unsloth, LM Studio and Kilo, the providers where an empty key is allowed. IBM Bob, like
  OpenRouter, has none: its key is required, and may come from the `IBM_BOB_API_KEY` environment variable.
- **Commands.** `ChatCommand` and `ModelsCommand` are transient; `TypeRegistrar` and `TypeResolver` bridge DI
  into Spectre.
- **Cancellation.** Ctrl+C cancels one `CancellationTokenSource`. Spectre (0.55+) passes that token to every
  `ExecuteAsync`, so commands need no wiring of their own.
- **Telemetry.** `TelemetryBootstrapper.Configure(options)` builds the tracer and meter providers and the logger
  factory from `RedStarOptions.Otel` (`Enabled`, default `true`; `Endpoint`, default `http://localhost:4317`),
  and sets `RedStarTelemetry.LoggerFactory`. It is held in a `using` around `app.RunAsync`, so data flushes on
  exit, exception or Ctrl+C. Telemetry exports only over OTLP (for example to the Aspire Dashboard), never to
  console or file, so the UI stays clean.
- **Marten.** It is registered from `RedStar:DbConnectionString` and injected into `ChatCommand` for inference
  logging. **`chat` therefore needs a reachable Postgres**: without one, the first turn fails with an Npgsql
  connection error. `models` doesn't resolve the store, so it works without a database.

## Configuration

`src/RedStar.Cli/appsettings.json` is the tracked template, with every provider section and its defaults. It
is copied to `build/` next to `RedStar.Cli.exe`, along with your git-ignored `appsettings.local.json`.

`RedStar:Agent` (default `Unsloth`) picks the provider when `--agent` isn't passed. A test project that
references this project gets the dev machine's `appsettings.local.json` copied into its output too; see the CLI
test guide for what that means for tests.

## Adding a provider to the CLI

This assumes the Base side is done; see [Adding a provider](../RedStar.Base/AGENTS.md#adding-a-provider).

1. In `Program.cs`, add `services.AddHttpClient<<Provider>HttpClient>()`, plus
   `.AddHttpMessageHandler(() => new ConditionalAuthHandler())` only if an empty key is allowed.
2. Inject the typed client into `ChatCommand` and `ModelsCommand` and pass it to the handlers.
3. In `ChatCommandHandler.RunAsync`:
   - Add the HttpClient parameter and an `is<Provider>` flag.
   - Add branches to the agent factory, extractor and models client chains.
   - Add a branch for the configured default model.
   - Exempt the provider from Unsloth's "no API key" warning (the `!is<Provider>` list).
4. In `ModelsCommandHandler.RunAsync`, add the HttpClient parameter and a models client branch (and a table
   renderer if the provider reports extra fields).
5. Add a branch in `AgentConfigurationResolver.Resolve`. Add an `IAgentStartupInfoRenderer` only if the
   provider needs custom startup rows.
6. Update the `--agent` description in `CommonSettings`, the `appsettings.json` template, and the README flag
   table.
