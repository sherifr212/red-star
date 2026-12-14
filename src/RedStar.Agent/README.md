# RedStar.Agent (`redstar-agent`)

A console agent built on [tape.systems](https://tape.systems/)' "tape + anchor + handoff" model of context.
It uses `RedStar.Base`'s provider factories for the model and keeps its own state on a **tape**.
By default it works as an **orchestrator**: it plans your request and delegates the work to sub-agent processes
(see [Orchestrator and sub-agents](#orchestrator-and-sub-agents)).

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

Model tools: `tape_handoff`, `tape_search`, `tape_read`, `tape_anchors`, `tape_recall`, `tape_info`, `tape_correct` (and `session_query` when enabled). The orchestrator also has `subagent_delegate`, `subagent_follow_up`, `subagent_close` and `subagent_list`.

## Orchestrator and sub-agents

With `TapeAgent:Orchestrate` on (the default), the agent you talk to never does the work itself:

1. It plans the request into work items, as far as it can see at that moment, and re-plans as results arrive.
2. It delegates them with `subagent_delegate`. Each work item starts a **sub-agent**: the same executable, run as
   a child process (`redstar-agent worker`), recording to its own tape (`<session>__sub__<n>`), on the
   `provider` and `model` the orchestrator names for that item: it picks them per item (a strong model for hard
   work, a cheap one for simple lookups), and a sub-agent never silently inherits the orchestrator's. Items in one
   call run **in parallel**. Items that need an earlier result go in a later call (**serially**). A work item can
   instead go to **Claude Code** (see [Claude Code as a sub-agent](#claude-code-as-a-sub-agent)) or to an
   **external A2A agent** you configured in `TapeAgent:RemoteAgents` (see [Sub-agents speak A2A](#sub-agents-speak-a2a)).
3. The orchestrator writes each sub-agent's starting context, its brief: an `objective`, the `context` it needs
   and nothing more, optional `constraints`, and an `output_contract` that says exactly what to reply and in
   which format. The sub-agent sees only that brief, never the orchestrator's conversation.
4. A sub-agent's reply is only its final answer, written to the contract. Its reasoning, tool calls and working
   context stay on its own tape. Replies are capped at `SubAgentReplyMaxChars`: an over-long reply is condensed
   on request, then cut.
5. After replying, a sub-agent waits. The orchestrator can send it a narrow `subagent_follow_up` (it answers just
   that question, from its own context) or end it with `subagent_close`. At most `MaxSubAgents` may be alive at
   once, external agents included; when more are needed, the least recently used idle ones are closed to make room. A sub-agent that runs
   out of steps is asked for a best-effort partial reply.
6. While a sub-agent works it sends progress notes (each step, and each tool it calls), shown as `⇄` lines, plus a
   silent heartbeat, so a long model call doesn't count as silence. One that
   stays silent for `SubAgentIdleTimeoutSeconds`, or crashes, is killed and reported as failed (an external agent is asked to cancel
   its task instead), and the rest of the stage carries on. The same goes for one that can't be started or reached within that time (at least two
   minutes).
7. When the work is done, the orchestrator answers you with the assembled results. With `-p` and stdout redirected
   to a file, only that final answer goes to stdout; the orchestrator's interim remarks go to stderr.

Sub-agents show up as `⇄` markers on stderr. `,agents` lists them in an interactive session. Ctrl+C stops the
turn and kills the sub-agents working on it. Set `TapeAgent:Orchestrate` to `false` for the single, solo agent.

### Sub-agents speak A2A

The orchestrator talks to every sub-agent over the [A2A (Agent2Agent) protocol](https://a2a-protocol.org/), through
Microsoft Agent Framework's A2A client (`Microsoft.Agents.AI.A2A`). There is no RedStar-only protocol:

- A local sub-agent process serves A2A (JSON-RPC, streaming) on a loopback port the OS picks, with its agent
  card at `/.well-known/agent-card.json`. Requests need a per-process bearer token, so other local programs
  can't drive it.
- A turn is one A2A message: the rendered brief, or a follow-up in the same A2A conversation (`contextId`).
  The sub-agent answers with an A2A task. `working` status updates carry the progress notes, the reply comes
  back as an artifact, and the task ends `completed` or `failed`.
- Any A2A agent can take a work item. List it under `TapeAgent:RemoteAgents` with a `Name`, the `Url` its card
  is served under, an optional `Description` (shown to the orchestrator) and an optional `ApiKey` (sent as a
  bearer token, never logged). The orchestrator sees the configured agents in the `subagent_delegate`
  description and sends an item to one by setting the task's `agent` field. An external agent gets the same
  brief, its reply is capped the same way, and it can take follow-ups. One that asks a question back
  (`input-required`) comes back with status `input_required`.
- Card addresses are checked before anything is sent. Only the configured URL's host (or `AllowedHosts`) may
  receive requests, and plain `http` is accepted only when every allowed host is loopback, so a card can't steer your key elsewhere.

### Claude Code as a sub-agent

When the `claude` CLI is installed (on PATH, or at `RedStar:Agents:ClaudeCode:CliPath`) and logged in, the
orchestrator can hand a work item to **Claude Code** by setting the task's `agent` to `claude-code` and naming a
Claude `model` (`sonnet`, `opus`, `haiku`, `fable` or a full id). Nothing to configure: it is on by default
(`TapeAgent:ClaudeCode:Enabled`), and the startup banner says whether the CLI was found.

- Claude Code works in `TapeAgent:ClaudeCode:WorkingDirectory` (default: the directory you started
  `redstar-agent` in) with its own tools, read-only by default (`Read`, `Grep`, `Glob`). It runs unattended, so
  widen `AllowedTools` (for example with `Edit`, `Bash`) only where that is acceptable. `MaxBudgetUsd` caps
  each turn's spend.
- It loads none of your MCP servers or claude.ai connectors, which it couldn't use unattended anyway, unless
  `AllowedTools` names an MCP tool (`mcp__<server>__<tool>`).
- It gets the same brief, its reply is only its final message, written to the contract, and it keeps its session
  for follow-ups. The tools it uses show up as `⇄` progress lines.
- Authentication is the CLI's own (`claude auth login`), or an API key with `RedStar:Agents:ClaudeCode:AuthMode`
  set to `ApiKey`.

## Usage

```
dotnet run --project RedStar.Agent -- -p "hello"                              # one turn on Gemini
dotnet run --project RedStar.Agent --                                         # interactive session
dotnet run --project RedStar.Agent -- --agent LMStudio -m qwen3-8b            # LM Studio
dotnet run --project RedStar.Agent -- --agent OpenRouter -m openai/gpt-4o-mini # OpenRouter
dotnet run --project RedStar.Agent -- --agent Kilo -p "hello"                 # Kilo gateway (kilo-auto/free, no key needed)
```

Solution: `src/RedStar.Agent.slnx` holds only the agent, `RedStar.Base` and the agent tests (`dotnet build`/`dotnet test` it from `src/`); `src/RedStar.slnx` still holds everything.

Interactive commands start with `,`: `,help`, `,info`, `,anchors`, `,view`, `,tail`, `,search`, `,handoff`, `,compact`, `,fork`, `,merge`, `,tapes`, `,agents`, `,quit`.
Ctrl+C stops the running turn. Whatever was produced before the stop stays on the tape.

## Configuration

Config is layered `appsettings.json` → `appsettings.local.json` → environment variables. The command line adds only `--agent` and `--model`.

- **Providers.** `RedStar:Agents:GoogleAI:*`, `RedStar:Agents:LMStudio:*`, `RedStar:Agents:OpenRouter:*` and `RedStar:Agents:Kilo:*` are the same sections and keys `redstar` reads. Endpoints, API keys, thinking effort, sampling and hosted tools are all set there.
- **Provider choice.** `--agent` wins; without it, `TapeAgent:DefaultProvider` (`GoogleAI`, `LMStudio`, `OpenRouter` or `Kilo`) picks the provider; when that is empty too, GoogleAI. An unsupported value in either place is an error, not a silent fallback. `RedStar:Agent` (the CLI's key) is ignored. `--model` overrides the chosen provider's `DefaultModel`.
- **Tape.** The `TapeAgent:*` section holds `DefaultProvider`, `TapeDirectory`, `Session`, `MaxStepsPerRun`, `ContextBudgetTokens`, `AutoHandoff`, `AllowCrossSessionQuery`, `SystemPrompt`, `ShowReasoning`, `Ephemeral`, and the orchestration keys `Orchestrate`, `MaxSubAgents`, `SubAgentReplyMaxChars`, `SubAgentIdleTimeoutSeconds`, `RemoteAgents` and `ClaudeCode` (the built-in Claude Code sub-agent) (external A2A agents: `Name`, `Url`, `Description`, `ApiKey`, `AllowedHosts`).

[`appsettings.local.sample.json`](appsettings.local.sample.json) is a commented reference copy of every setting: copy it to `appsettings.local.json` and fill in your values. `appsettings.local.json` is git-ignored (every `*.local.json` is, in `src/` and `build/`), so your keys stay on your machine. API keys can also come from the `RedStar__Agents__<Provider>__ApiKey` environment variables.

Builds go to `build/agent/` (`RedStar.Agent.exe`/`.dll` plus its `appsettings*.json`), mirroring how `redstar` builds to `build/` (`RedStar.Cli.exe`) and kept separate so the two apps' config files don't overwrite each other. `build-agent.cmd` at the repo root builds it (`build.cmd` builds the CLI). In VS Code, the `build: RedStar.Agent` task and the `RedStar Agent (...)` launch configurations run it from `build/agent`.
