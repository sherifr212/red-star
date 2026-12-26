# RedStar.Agent (`redstar-agent`)

A console agent built on [tape.systems](https://tape.systems/)' "tape + anchor + handoff" model of context.
It uses `RedStar.Base`'s provider factories for the model and keeps its own state on a **tape**.
By default it works as an **orchestrator**: it plans your request and delegates the work to sub-agent processes
(see [Orchestrator and sub-agents](#orchestrator-and-sub-agents)). It and its sub-agents work on the files of the
directory you start it in, with a small set of [workspace tools](#workspace-tools), and `redstar-agent ui` gives a
run its own [web page](#a-web-page-per-run).

- Runs on **Claude Code** by default: your `claude` login, no API key and no configuration file. See [Running on Claude Code](#running-on-claude-code).
- `--agent GoogleAI`, `--agent LMStudio`, `--agent OpenRouter`, `--agent Kilo` or `--agent IBMBob` switches providers for one run; `TapeAgent:DefaultProvider` switches them for good.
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

## Running on Claude Code

This is the default. The agent uses the `claude` CLI as its model, on your Claude Code login: no API key, no model
endpoint, and no `appsettings` file needed. Install [Claude Code](https://claude.com/claude-code), then sign in once:

```
claude auth login
claude auth status        # "loggedIn": true
```

From `src/`:

```
dotnet run --project RedStar.Agent -- -p "hello"           # one turn, on the CLI's default model
dotnet run --project RedStar.Agent -- -m sonnet            # interactive session
dotnet run --project RedStar.Agent -- ui -m opus           # with its own web page
```

`claude` is looked for on PATH, then in `~/.local/bin`, where its native installer puts it.

The agent works in the directory you start it in, so for your own project use the built executable
(`build-agent.cmd` puts it in `build/agent/`):

```
cd C:\path\to\your\project
Set-Alias redstar-agent D:\path\to\red-star\build\agent\RedStar.Agent.exe
redstar-agent -p "Find the TODOs in src and summarise them"
```

### Beyond hello

**Fix something and prove it.** The agent edits files and runs commands in the current directory, without asking first:

```
redstar-agent -p "calc.py has a bug in add. Fix it yourself, then run python to prove add(2,3)==5, and report the output."
```

**Build in parallel.** The orchestrator briefs one sub-agent per item, each its own process on your Claude login, then
checks their work. It picks their models; name one to decide yourself:

```
redstar-agent -p "Build temperature.py (c_to_f, f_to_c) and textstats.py (word_count, most_common_word). Have two sub-agents write one module each with its own unittest file, in parallel. Then run all tests yourself and report the result."
redstar-agent -m opus -p "Delegate to two sub-agents in parallel, with model haiku: list the public types in src/A, and in src/B. Then compare them."
```

**Get a second opinion.** `claude-code` is Claude Code itself, with its own read-only tools. Redirected output holds only
the final answer:

```
redstar-agent -p "Have claude-code (model haiku) review users.py for the most serious bug, one sentence. Then fix it yourself and show the fixed line." > review.txt
```

**Keep a memory per piece of work.** Each session is one tape, which later runs continue (PowerShell):

```powershell
$env:TapeAgent__Session = "release"
redstar-agent -p "Remember for later: the release codename is Osprey."
redstar-agent -p "What is the release codename?"      # a new process, the same tape: Osprey
```

Without `TapeAgent__Session`, every run in every directory shares the session `default`. Give each project its own, or
set `TapeAgent__Ephemeral` to `true` to keep nothing.

**Branch a conversation.** In an interactive session:

```
The API uses port 8123.
,handoff verify The API uses port 8123      start a new phase that carries only this
,fork                                       try something without touching the main tape
Which port does the API use?
,merge                                      keep what the fork added
```

**Run without orchestration**, for the shortest path to an answer: set `$env:TapeAgent__Orchestrate = "false"`.

To always use one model (or set the same key in `appsettings.local.json`):

```powershell
$env:RedStar__Agents__ClaudeCode__DefaultModel = "sonnet"
```

### How it works

`-m` takes `sonnet`, `opus`, `haiku`, `fable` or a full Claude model id; without it the CLI's own default is used.

Claude Code can take three parts in a run, and they combine:

| Part | How to get it | Tools it uses |
| --- | --- | --- |
| The agent itself (orchestrator or solo) | nothing: it is the default (or `--agent ClaudeCode`) | RedStar's own (`fs_*`, `shell_run`, `tape_*`, `subagent_*`), recorded on the tape |
| A local sub-agent | the orchestrator names `provider` `ClaudeCode` and a `model` in the task | the RedStar workspace tools the task grants |
| The external agent `claude-code` | the orchestrator names `agent` `claude-code` and a `model` in the task, whatever provider it runs on itself | Claude Code's own (`Read`, `Grep`, `Glob` by default): see [Claude Code as a sub-agent](#claude-code-as-a-sub-agent) |

Good to know:

- Every step starts one `claude` process and sends the whole view again, so a step is slower than on an API. All of
  it counts against your Claude plan's usage limits.
- As the agent's model, Claude Code gets no tools, MCP servers or saved session of its own, and doesn't see your
  project's `CLAUDE.md` (put standing instructions in `TapeAgent:SystemPrompt`). Files are read only through RedStar's
  workspace tools; `@file` mentions are not expanded.
- `MaxBudgetUsd` in `RedStar:Agents:ClaudeCode` caps each step.
- If `ANTHROPIC_API_KEY` is set, the CLI may use that key, billed as API usage, instead of your login. The startup
  banner warns about it; unset it to be sure.

| You see | Do this |
| --- | --- |
| `The claude CLI was not found` | Install Claude Code, or set `RedStar:Agents:ClaudeCode:CliPath` to its full path. To run without it, pick another provider with `--agent` |
| `Not logged in` | Run `claude auth login` in an ordinary terminal. Programs started from inside the Claude desktop app can't use that app's sign-in |
| `Claude asked for a tool in a form that can't be read` | The model got the tool format wrong twice. Ask again, or use a stronger model than `haiku` |

## Orchestrator and sub-agents

With `TapeAgent:Orchestrate` on (the default), the agent you talk to owns the plan and drives it to completion. It
delegates the substantial work and anything that can run in parallel, and uses its own workspace tools to plan, to
check results and for small direct steps:

1. It plans the request into work items, as far as it can see at that moment, records them with `plan_update` (the
   run's page shows the plan), and re-plans as results arrive.
2. It delegates them with `subagent_delegate`. Each work item starts a **sub-agent**: the same executable, run as
   a child process (`redstar-agent worker`), recording to its own tape (`<session>__sub__<n>`), on the
   `provider` and `model` the orchestrator names for that item: it picks them per item (a strong model for hard
   work, a cheap one for simple lookups), and a sub-agent never silently inherits the orchestrator's. Items in one
   call run **in parallel**. Items that need an earlier result go in a later call (**serially**). A work item can
   instead go to **Claude Code** (see [Claude Code as a sub-agent](#claude-code-as-a-sub-agent)) or to an
   **external A2A agent** you configured in `TapeAgent:RemoteAgents` (see [Sub-agents speak A2A](#sub-agents-speak-a2a)).
3. The orchestrator writes each sub-agent's starting context, its brief: an `objective`, the `context` it needs
   and nothing more, optional `constraints`, an `output_contract` that says exactly what to reply and in
   which format, and the workspace `tools` a local sub-agent may use. The sub-agent sees only that brief, never
   the orchestrator's conversation, and has exactly the tools it was granted, for its whole life (none when the
   task names none). Claude Code and external agents bring their own tools and are granted none.
4. A sub-agent's reply is only its final answer, written to the contract. Its reasoning, tool calls and working
   context stay on its own tape. Replies are capped at `SubAgentReplyMaxChars`: an over-long reply is condensed
   on request, then cut.
5. After replying, a sub-agent waits. The orchestrator can send it a narrow `subagent_follow_up` (it answers just
   that question, from its own context) or end it with `subagent_close`. At most `MaxSubAgents` may be alive at
   once, external agents included; when more are needed, the least recently used idle ones are closed to make room. A sub-agent that runs
   out of steps is asked for a best-effort partial reply.
6. While a sub-agent works it streams what it does (its text and reasoning as they are written, each step, each
   tool call with its arguments, shell output, each result) to the orchestrator, which shows it to you, never to
   its model: `⇄` lines in the console, live nested panels on the run's page. A silent heartbeat keeps a long
   model call from counting as silence. One that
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

## Workspace tools

The **workspace** is the directory `redstar-agent` was started in, and everything nested in it. The agent's
workspace tools reach nothing outside it, and every sub-agent, Claude Code included, works in it too.

| Tool | Does |
| --- | --- |
| `fs_list` | lists a directory (optionally recursive, with a name pattern) |
| `fs_read` | reads a text file with line numbers (a range of it, for big files) |
| `fs_search` | searches file contents with a regular expression |
| `fs_write` | creates a file; replacing one needs `overwrite` and a read of the file since it last changed |
| `fs_edit` | replaces one exact, unique piece of a file (or every match) that was read since it last changed |
| `shell_run` | runs a command in the workspace (pwsh or powershell on Windows, bash elsewhere), output streamed, with a timeout |

- Paths are relative to the workspace. A path that leads outside it, through `..`, an absolute path or a link
  (symlink or junction), is refused. Files under `.git` can be read but never changed.
- The orchestrator has every tool in `TapeAgent:Tools:Available` (all of them when the list is empty) and grants
  each local sub-agent the ones its task needs.
- There are no web tools. Work that needs the web goes to Claude Code.
- **No approvals yet.** Tools run without asking (a bypass mode); per-tool approvals and policies are planned. Run
  the agent only in a directory you are happy for it to change, and note that `shell_run` runs real commands:
  confinement covers the file tools' paths, while a shell command can reach whatever your account can. The
  command's environment has no RedStar settings (`RedStar__*`, `REDSTAR_*`), no provider key variable
  (`IBM_BOB_API_KEY`, and whatever `RedStar:Agents:IBMBob:ApiKeyEnvironmentVariable` or
  `RedStar:Agents:Kilo:ApiKeyEnvironmentVariable` names), and no other variable whose value is one of the provider
  keys this run uses, whatever its name. So it never sees the keys RedStar knows about; a key RedStar isn't
  configured with is not detected.
- Claude Code reads and writes through its own tools, read-only by default; its `WorkingDirectory` must be inside
  the workspace.

## A web page per run

`redstar-agent ui` starts one run (same provider flags, same configuration) with its own page in your browser:

- the conversation, as recorded on the tape, and every tool call with its arguments, live output and result;
- each sub-agent nested under the `subagent_delegate` call that started it, with the brief it was given, its
  steps, text, reasoning and tool calls, streaming live, several side by side when they run in parallel;
- the plan and the sub-agents' states, kept current.

The page belongs to that run only: it is served on a loopback port (`TapeAgent:Ui:Port`, a free one by default)
and needs the run's own token, which is in the address the run prints and opens. The tape stays the only history:
the page sends just your new message, and shows what the tape records. It speaks the
[AG-UI protocol](https://docs.ag-ui.com/) (`POST /api/run`, server-sent events), so another AG-UI client can drive
the run too. One turn runs at a time; Cancel stops it, and Ctrl+C in the console stops the run and its sub-agents.

## Attending a Teams or Google Meet meeting

`redstar-agent meeting` joins a Microsoft Teams or Google Meet meeting you were invited to, takes private notes, and answers your
questions in the terminal while it runs and afterwards.

```
dotnet run --project RedStar.Agent -- meeting "https://teams.microsoft.com/meet/..."
dotnet run --project RedStar.Agent -- meeting "https://meet.google.com/abc-defg-hij"      # or just the code
dotnet run --project RedStar.Agent -- meeting "C:\Users\me\Downloads\invitation.eml"    # or .ics; joins at its start time
```

Before the first use:

1. Sign in to Claude Code (`claude auth login`). Meetings run on Claude Code only.
2. Set `TapeAgent:Meetings:OwnerName` to your name, and `OwnerAliases` to other names you are called.

It joins in its own Edge window as a guest named "RedStar for *you* (AI notetaker)". **Someone has to admit it**: Teams holds
detected bots in the lobby, possibly under "Suspected threats", and some organizations block them. If the page asks for a code
or your consent, answer it in that window. It reads live captions and what is shared on screen; it never captures cameras, records audio,
speaks, writes or reacts.

**Google Meet** is stricter. It turns many automated guests away before anyone is asked ("You can't join this video call"),
and doesn't let in guests without a Google account when the host, or the host's organization, has switched that off.
The notetaker never signs in and never tries again, so ask the host to allow guests to ask to join. Meet's captions
follow the spoken language chosen in its caption settings; if they come out garbled, change it in the notetaker's window.

| Type | To get |
| --- | --- |
| a question | an answer from the transcript, the notes and the current screen, with its sources |
| `,missed 15` | what happened in the last 15 minutes (10 without a number) |
| `,mine` | your action items and where you were mentioned |
| `,notes` | the notes so far |
| `,suggest` | questions you could ask |
| `,image C:\chart.png \| Is this what they mean?` | an answer about a picture of your own |
| `,leave` / `,quit` | leave and finish the notes / and exit |

Each meeting gets its own folder under `%LOCALAPPDATA%\RedStar\meetings`: `notes.md`, `transcript.md`, `screens\` and
`meeting.jsonl`, the full record. Only your Windows account can open it, and not over the network. **Captions and shared
screens are sent to Anthropic for Claude Code to process**; the notes themselves stay on your computer.

Tell the other participants: recording or transcribing without consent is illegal in some places. Captions mishear, so
check anything important against the transcript.

## Usage

```
dotnet run --project RedStar.Agent -- -p "hello"                              # one turn on Claude Code, no API key
dotnet run --project RedStar.Agent --                                         # interactive session
dotnet run --project RedStar.Agent -- --agent GoogleAI -p "hello"             # Gemini (needs its API key)
dotnet run --project RedStar.Agent -- --agent LMStudio -m qwen3-8b            # LM Studio
dotnet run --project RedStar.Agent -- --agent OpenRouter -m openai/gpt-4o-mini # OpenRouter
dotnet run --project RedStar.Agent -- --agent Kilo -p "hello"                 # Kilo gateway (kilo-auto/free, no key needed)
dotnet run --project RedStar.Agent -- ui --agent Kilo                         # the same, with its own web page
dotnet run --project RedStar.Agent -- --agent IBMBob -p "hello"               # IBM Bob (key from IBM_BOB_API_KEY)
```

Kilo takes either an API key or a personal access token in `RedStar:Agents:Kilo:ApiKey` (both are sent as a
bearer token). To keep it out of config files, leave `ApiKey` empty and name the environment variable that holds
it in `RedStar:Agents:Kilo:ApiKeyEnvironmentVariable` (for example `KILO_PAT_KEY`); `worker` sub-agents inherit it.

IBM Bob needs an API key. Leave `RedStar:Agents:IBMBob:ApiKey` empty and set the `IBM_BOB_API_KEY` environment
variable: it is read when the agent is built, and `worker` sub-agents inherit it. The default model is the
`premium` alias.

Solution: `src/RedStar.Agent.slnx` holds only the agent, `RedStar.Base` and the agent tests (`dotnet build`/`dotnet test` it from `src/`); `src/RedStar.slnx` still holds everything.

Interactive commands start with `,`: `,help`, `,info`, `,anchors`, `,view`, `,tail`, `,search`, `,handoff`, `,compact`, `,fork`, `,merge`, `,tapes`, `,agents`, `,quit`.
Ctrl+C stops the running turn. Whatever was produced before the stop stays on the tape.

## Configuration

None is needed to run on Claude Code: every key has a default, and both files may be missing. Config is layered `appsettings.json` → `appsettings.local.json` → environment variables. The command line adds only `--agent` and `--model`.

- **Providers.** `RedStar:Agents:GoogleAI:*`, `RedStar:Agents:LMStudio:*`, `RedStar:Agents:OpenRouter:*`, `RedStar:Agents:Kilo:*`, `RedStar:Agents:IBMBob:*` and `RedStar:Agents:ClaudeCode:*` are the same sections and keys `redstar` reads. Endpoints, API keys, thinking effort, sampling and hosted tools are all set there.
- **Provider choice.** `--agent` wins; without it, `TapeAgent:DefaultProvider` (`GoogleAI`, `LMStudio`, `OpenRouter`, `Kilo`, `IBMBob` or `ClaudeCode`) picks the provider; when that is empty too, ClaudeCode. GoogleAI was the default before: set `TapeAgent:DefaultProvider` to `GoogleAI` to keep using it, since a configured key alone doesn't select a provider. An unsupported value in either place is an error, not a silent fallback. `RedStar:Agent` (the CLI's key) is ignored. `--model` overrides the chosen provider's `DefaultModel`.
- **Tape.** The `TapeAgent:*` section holds `DefaultProvider`, `TapeDirectory`, `Session`, `MaxStepsPerRun`, `ContextBudgetTokens`, `AutoHandoff`, `AllowCrossSessionQuery`, `SystemPrompt`, `ShowReasoning`, `Ephemeral`, and the orchestration keys `Orchestrate`, `MaxSubAgents`, `SubAgentReplyMaxChars`, `SubAgentIdleTimeoutSeconds`, `RemoteAgents` (external A2A agents: `Name`, `Url`, `Description`, `ApiKey`, `AllowedHosts`) and `ClaudeCode` (the built-in Claude Code sub-agent), the workspace tools' `Tools` (`Available`, `Shell`, `ShellTimeoutSeconds`, `MaxOutputChars`), the run page's `Ui` (`Port`, `OpenBrowser`), and `Meetings` (see [Attending a Teams or Google Meet meeting](#attending-a-teams-or-google-meet-meeting)).

[`appsettings.local.sample.json`](appsettings.local.sample.json) is a commented reference copy of every setting: copy it to `appsettings.local.json` and fill in your values. `appsettings.local.json` is git-ignored (every `*.local.json` is, in `src/` and `build/`), so your keys stay on your machine. API keys can also come from the `RedStar__Agents__<Provider>__ApiKey` environment variables.

Builds go to `build/agent/` (`RedStar.Agent.exe`/`.dll` plus its `appsettings*.json`), mirroring how `redstar` builds to `build/` (`RedStar.Cli.exe`) and kept separate so the two apps' config files don't overwrite each other. `build-agent.cmd` at the repo root builds it (`build.cmd` builds the CLI). In VS Code, the `build: RedStar.Agent` task and the `RedStar Agent (...)` launch configurations run it from `build/agent`.
