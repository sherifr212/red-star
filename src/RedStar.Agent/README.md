# RedStar.Agent (`redstar-agent`)

A console agent built on [tape.systems](https://tape.systems/)' "tape + anchor + handoff" model of context.
It uses `RedStar.Base`'s provider factories for the model and keeps its own state on a **tape**.

- Runs on **Google AI (Gemini)** by default.
- `--agent LMStudio` switches to LM Studio. Future providers will be chosen the same way, with `--agent`.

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
| **Sessions**: isolated by default, cross-query is opt-in | One tape per `--session`. `AllowCrossSessionQuery` adds the read-only `session_query` tool |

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
dotnet run --project RedStar.Agent -- -p "hello"                          # one turn on Gemini
dotnet run --project RedStar.Agent --                                     # interactive, session "default"
dotnet run --project RedStar.Agent -- --session refactor                  # another isolated tape
dotnet run --project RedStar.Agent -- --agent LMStudio -m qwen3-8b        # LM Studio
dotnet run --project RedStar.Agent -- --ephemeral --thinking-effort High  # in-memory tape
```

Interactive commands start with `,`: `,help`, `,info`, `,anchors`, `,view`, `,tail`, `,search`, `,handoff`, `,compact`, `,fork`, `,merge`, `,tapes`, `,quit`.
Ctrl+C stops the running turn. Whatever was produced before the stop stays on the tape.

## Configuration

Config is layered the same way as `redstar`: `appsettings.json` → `appsettings.local.json` → environment variables → flags.

- **Providers.** `RedStar:Agents:GoogleAI:*` and `RedStar:Agents:LMStudio:*` are the same sections and keys `redstar` reads. Flags: `--endpoint`, `--api-key`, `-m`, `--thinking-effort`, `--include-thoughts`.
- **Provider choice.** `RedStar:Agent` is ignored. Only `--agent` picks the provider.
- **Tape.** The `TapeAgent:*` section holds `TapeDirectory`, `Session`, `MaxStepsPerRun`, `ContextBudgetTokens`, `AutoHandoff`, `AllowCrossSessionQuery` and `SystemPrompt`.

[`appsettings.local.json`](appsettings.local.json) is a commented reference copy of every setting. It is tracked by git, so keep real keys out of it: use `RedStar__Agents__GoogleAI__ApiKey` or `--api-key` instead.

Builds go to `build/agent/`, separate from `redstar`'s `build/`, so the two apps' `appsettings*.json` files don't overwrite each other.
