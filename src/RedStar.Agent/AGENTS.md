# AGENTS.md -- RedStar.Agent (`redstar-agent`)

Scoped guide for `src/RedStar.Agent`, a console agent built on [tape.systems](https://tape.systems/)' tape,
anchor and handoff model of context. Read the root [AGENTS.md](../../AGENTS.md) first.

- **Concept mapping and usage:** the user-facing [README.md](README.md) in this folder.
- **Provider factories it calls:** [RedStar.Base's guide](../RedStar.Base/AGENTS.md).
- **Tests:** `src/RedStar.UnitTest.Agent`; see [its guide](../RedStar.UnitTest.Agent/AGENTS.md).

This app depends only on `RedStar.Base`. It never references `RedStar.Cli`, even where the two look alike (both
have a `TypeRegistrar`, for example). Duplicating that small glue is preferred to a shared dependency.

## Layout

| Folder (namespace `RedStar.Agent.*`) | Contents |
| --- | --- |
| `Tapes/` | `TapeEntry` (+ kinds, origins, event names, `AnchorState`), `ITapeStore`, `JsonlTapeStore`, `InMemoryTapeStore`, `TapeNames`, `Tape` (append helpers, handoff, correct, fork/merge), `TapeJson` |
| `Context/` | `ViewAssembler` (`ViewOrigin`, `TapeView`), `TapeProjection` |
| `Runtime/` | `TapeAgentRunner` (the loop), `TapeSession`, `ProviderAgentBuilder`, `AgentInstructions`, `IRunObserver` |
| `Tools/` | `TapeTools` (model-callable tools as declarations), `ToolArguments` |
| `Terminal/` | `ConsoleRunObserver` (rendering), `ReplCommands` (`,help`, `,handoff`, `,fork`, ...) |
| `Configuration/` | `AgentOptionsFactory`, `TapeAgentOptions` |
| `Commands/` | `AgentCommand` (the only command), `AgentSettings` |

The folder is named `Terminal`, not `Console`: a `RedStar.Agent.Console` namespace would shadow `System.Console`.

## Invariants

These hold the design together. A change that breaks one is wrong even if the tests pass.

- **The tape is append-only.** `ITapeStore` has `AppendAsync`, `ReadAsync`, `ListTapes`, and `SeedAsync`, which
  only writes into an *empty* tape to start a fork. There is no update or delete.
  - Corrections, merges and compactions are all new entries.
  - `TapeEntry.Payload`/`Meta` are `JsonElement`s precisely so that an entry, once read, can't be changed.
  - Entry kinds are plain strings, so a tape written by a newer build still reads back; unknown kinds are just
    never projected.
- **The runner owns the loop, not the framework.** `TapeAgentRunner` offers the tape tools on every call as
  `AIFunctionFactory.CreateDeclaration` declarations. They are never `AIFunction`s and never pass through the
  factories' `tools` parameter. `ChatClientAgent`'s `FunctionInvokingChatClient` therefore hands every
  `FunctionCallContent` back. The runner records the call, runs it, records the result, and **rebuilds the view
  from the tape before the next step**, so a `tape_handoff` mid-run moves the origin for the very next call.
- **The tape is the only history.** Every model call runs with `session: null`; the agent's own chat history
  provider is deliberately unused. The runner keeps no message list.
- **Views are derived.** `ViewAssembler`:
  - reads strictly after the origin anchor (the latest by default), and drops `meta.context=false` entries;
  - opens with the anchor's inherited state as a user-role note, a *hint* that cites `source_ids`;
  - keeps only tool calls whose result is also in view, and the reverse (a handoff can split them);
  - defers correction and anchor notes until an open tool batch closes;
  - merges adjacent user turns and guarantees a leading user turn.

  Rebuilding a view never changes the tape.
- **Interrupted runs are repaired by appending.** At the start of a run, any tool call a previous run left
  without a result gets an appended error result. Ctrl+C cancels only the current turn, and what was already
  produced stays on the tape.
- **Compaction is a handoff, not a deletion.** When a view's estimated size (characters / 4) exceeds
  `ContextBudgetTokens` and `AutoHandoff` is on, the runner asks the model for a summary. It appends an
  `auto_handoff/context_budget` anchor and reassembles.
- **Fork and merge append deltas only.** A fork seeds a new `<parent>__fork__<n>` tape (the first free `n`) with the parent's prefix.
  A merge appends only the fork's new entries to the parent, tagged `meta.merged_from`. An empty delta writes
  nothing.
- **One process per tape.** `JsonlTapeStore` serializes appends within one process and tolerates a torn last
  line. There is no cross-process lock, so two `redstar-agent` processes must not share a session.

## Command line vs configuration

**The command line sets only the provider and its model.** `AgentSettings` has `--agent`, `-m|--model`, and
`-p|--prompt` (the turn's input, not configuration), and nothing else. Endpoints, keys, thinking and sampling,
and every `TapeAgent:*` setting are configuration-only by design. Don't add flags for them; that was an explicit
decision.

`AgentOptionsFactory.Build`:

- **Sources.** It binds `appsettings.json`, then `appsettings.local.json`, then env vars, using the same
  `RedStar:Agents:{GoogleAI,LMStudio,OpenRouter,Kilo}` sections as `redstar`.
- **`RedStar:Agent` is ignored,** so a `RedStar__Agent=Unsloth` set for the CLI can't leak in.
- **Provider precedence:** `--agent`, then `TapeAgent:DefaultProvider`, then GoogleAI. Values are matched
  case-insensitively against `SupportedAgents`. An unsupported value is an `ArgumentException` that names its
  source (the flag or the config key); there is never a silent fallback. A valid flag wins even when the config
  key is invalid.
- **Model override.** `--model` overrides only the chosen provider's `DefaultModel`, via `ApplyOverrides`.

`TapeAgentOptions` (`TapeAgent` section) has these keys:

- `DefaultProvider`, `TapeDirectory` (default `%LOCALAPPDATA%/RedStar/tapes`), `Session` (default `default`).
- `MaxStepsPerRun` (24), `ContextBudgetTokens` (32000), `AutoHandoff`, `AllowCrossSessionQuery` (adds the
  read-only `session_query` tool).
- `SystemPrompt` (appended to `AgentInstructions`), `ShowReasoning`, `Ephemeral` (in-memory tape).

Config files: `appsettings.json` is the tracked template. `appsettings.local.sample.json` is the tracked,
commented reference that users copy to the git-ignored `appsettings.local.json`. **When a key changes, update
the template and the sample (and your own local file).** A test checks that both tracked files parse and list
every supported provider and `TapeAgent:DefaultProvider`.

## Providers (`ProviderAgentBuilder`)

The single place that switches on the provider. The runtime above it sees only an `AIAgent`.

| Provider | Model resolution | Notes |
| --- | --- | --- |
| GoogleAI | none: `DefaultModel` must be non-blank | factory throws without an API key |
| LMStudio | list via `LMStudioModelsClient`, then `SelectDefault(allowJitLoad: true)` | MCP plugins are never enabled here (no plugin ids passed) |
| OpenRouter | list, then `SelectDefault`; model must be listed | key required |
| Kilo | list, then `SelectDefault`; model must be listed | no key: startup notes that only free models work |

No tools and no `IDocumentStore` are passed to the factories. There is no Marten/Postgres dependency and no
telemetry exporter here; the tape is the record.

## Output

`ConsoleRunObserver` writes the answer to **stdout**. Reasoning (dimmed), tool and handoff markers, and errors
go to **stderr**, so `redstar-agent -p ... > answer.txt` captures only the answer. `IRunObserver` methods all
have no-op defaults, so the runner works headless (tests use `NullRunObserver`).

## Build and run

- **Build.** `build-agent.cmd` at the repo root, `dotnet build RedStar.Agent.slnx` from `src/`, or the VS Code
  task `build: RedStar.Agent`. Output goes to `build/agent/`; the CLI writes to `build/`, and keeping them apart
  stops the two apps' config files overwriting each other.
- **Run.** `dotnet run --project RedStar.Agent -- -p "hello"`, or the VS Code launch configurations
  `RedStar Agent (...)`, which run from `build/agent`.
- **Live smoke test with no key:** set `TapeAgent__Ephemeral=true` and `TapeAgent__DefaultProvider=Kilo`, then
  run `RedStar.Agent.exe -p "Reply with exactly: ok"`. It uses Kilo's free model and writes nothing to disk.

## Adding a provider

This assumes the Base side exists; see [Adding a provider](../RedStar.Base/AGENTS.md#adding-a-provider).

1. Add the provider to `AgentOptionsFactory.SupportedAgents`.
2. Add a branch in `ProviderAgentBuilder.BuildAsync` and its typed HttpClient as a constructor parameter. For a
   hosted gateway, reuse `SelectListedModelAsync`.
3. Register the typed HttpClient in this project's `Program.cs`, with `ConditionalAuthHandler` only if an empty
   key is allowed.
4. Update the `--agent` description in `AgentSettings`, and the `DefaultProvider` remarks in `TapeAgentOptions`.
5. Add the provider's section to `appsettings.json`, `appsettings.local.sample.json`, and the `.vscode/launch.json`
   provider picker. Update this folder's README.
6. Add tests: `AgentOptionsFactoryTests` (flag, config key, model routing) and `ProviderAgentBuilderTests`
   (routing through a fake gateway).
