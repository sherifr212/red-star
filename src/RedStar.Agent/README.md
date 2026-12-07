# RedStar.Agent (`redstar-agent`)

A console agent built on [tape.systems](https://tape.systems/)' "tape + anchor + handoff" model of context.
It uses `RedStar.Base`'s provider factories for the model and keeps its own state on a **tape**.

- Runs on **Google AI (Gemini)** by default, or on the provider set in `TapeAgent:DefaultProvider`.
- `--agent LMStudio`, `--agent OpenRouter` or `--agent Kilo` switches providers for one run. Future providers will be chosen the same way.
- The command line takes only the provider (`--agent`) and its model (`-m`/`--model`), plus `-p` for a one-shot prompt. Every other setting comes from configuration.

## The model, as implemented

| tape.systems concept | Here |
| --- | --- |
| **Tape**: a chronological log of facts | One `<session>.jsonl` file per session (`JsonlTapeStore`), append-only |
| **Entry**: an immutable fact with a monotonic id | `TapeEntry { id, kind, payload, meta, date }`. Kinds: `message`, `tool_call`, `tool_result`, `anchor`, `event`, `error`. `meta.origin` records who appended the entry |
| **Anchor**: a checkpoint that can carry state | An `anchor` entry `{ name, state? }` |
| **View**: a context window assembled for a task | `ViewAssembler`: entries after the latest anchor, minus `meta.context=false`, projected to chat messages |
| **Append** (the only mutation) | `ITapeStore` has no update or delete. Corrections are new entries (`tape_correct`) |
| **Handoff**: anchor + minimum inherited state + shifted origin | `Tape.HandoffAsync` and the `tape_handoff` tool. The state contract is `{ phase, summary, next_steps, source_ids, owner }` |
| **Compact**: shrink the default read set, never delete | When a view exceeds `ContextBudgetTokens`, the runtime summarizes it into an `auto_handoff/context_budget` anchor |
| **Summary**: a hint that cites its sources | Inherited state is shown to the model as a hint with `source_ids`. The model reads raw entries back with `tape_read` |
| **Fork / Merge**: merge appends deltas only | `,fork [id]` / `,merge`. A merge appends the fork's new entries to the parent with `meta.merged_from` |
| **Sessions**: isolated by default, cross-query is opt-in | One tape per session (`TapeAgent:Session`). `AllowCrossSessionQuery` adds the read-only `session_query` tool |

### The loop

The runner keeps no message list of its own: before every model call it rebuilds the view from the tape.

1. Append the user message.
2. Assemble the view, compacting first if it is over budget.
3. Call the model with the tape tools offered as declarations only. The runner executes the tools itself, so it can record every call and result on the tape.
4. If the model made tool calls: append them, run each one, append the results, and go back to step 2. A `tape_handoff` call moves the view's origin, so the next step starts from the new anchor.
5. If the model answered without tool calls: append the answer and the turn is done.

Model tools: `tape_handoff`, `tape_search`, `tape_read`, `tape_anchors`, `tape_recall`, `tape_info`, `tape_correct` (and `session_query` when enabled).

## Usage

```
dotnet run --project RedStar.Agent -- -p "hello"                              # one turn on Gemini
dotnet run --project RedStar.Agent --                                         # interactive session
dotnet run --project RedStar.Agent -- --agent LMStudio -m qwen3-8b            # LM Studio
dotnet run --project RedStar.Agent -- --agent OpenRouter -m openai/gpt-4o-mini # OpenRouter
dotnet run --project RedStar.Agent -- --agent Kilo -p "hello"                 # Kilo gateway (kilo-auto/free, no key needed)
```

Solution: `src/RedStar.Agent.slnx` holds only the agent, `RedStar.Base` and the agent tests (`dotnet build`/`dotnet test` it from `src/`); `src/RedStar.slnx` still holds everything.

Interactive commands start with `,`: `,help`, `,info`, `,anchors`, `,view`, `,tail`, `,search`, `,handoff`, `,compact`, `,fork`, `,merge`, `,tapes`, `,quit`.
Ctrl+C stops the running turn. Whatever was produced before the stop stays on the tape.

## Configuration

Config is layered `appsettings.json` → `appsettings.local.json` → environment variables. The command line adds only `--agent` and `--model`.

- **Providers.** `RedStar:Agents:GoogleAI:*`, `RedStar:Agents:LMStudio:*`, `RedStar:Agents:OpenRouter:*` and `RedStar:Agents:Kilo:*` are the same sections and keys `redstar` reads. Endpoints, API keys, thinking effort, sampling and hosted tools are all set there.
- **Provider choice.** `--agent` wins; without it, `TapeAgent:DefaultProvider` (`GoogleAI`, `LMStudio`, `OpenRouter` or `Kilo`) picks the provider; when that is empty too, GoogleAI. An unsupported value in either place is an error, not a silent fallback. `RedStar:Agent` (the CLI's key) is ignored. `--model` overrides the chosen provider's `DefaultModel`.
- **Tape.** The `TapeAgent:*` section holds `DefaultProvider`, `TapeDirectory`, `Session`, `MaxStepsPerRun`, `ContextBudgetTokens`, `AutoHandoff`, `AllowCrossSessionQuery`, `SystemPrompt`, `ShowReasoning` and `Ephemeral`.

[`appsettings.local.sample.json`](appsettings.local.sample.json) is a commented reference copy of every setting: copy it to `appsettings.local.json` and fill in your values. `appsettings.local.json` is git-ignored (every `*.local.json` is, in `src/` and `build/`), so your keys stay on your machine. API keys can also come from the `RedStar__Agents__<Provider>__ApiKey` environment variables.

Builds go to `build/agent/` (`RedStar.Agent.exe`/`.dll` plus its `appsettings*.json`), mirroring how `redstar` builds to `build/` (`RedStar.Cli.exe`) and kept separate so the two apps' config files don't overwrite each other. `build-agent.cmd` at the repo root builds it (`build.cmd` builds the CLI). In VS Code, the `build: RedStar.Agent` task and the `RedStar Agent (...)` launch configurations run it from `build/agent`.
