# Plan: working tools and a per-run AG-UI interface for `redstar-agent`

Status: **proposal, not decided.** Written 2026-12-16 against MAF 1.29, AG-UI protocol 1.0 and
ModelContextProtocol 2.4.1.
Revision 3: one nested UI per parent run, plus a primary tool set for the parent and the sub-agents.

## Status (revision 4): implemented on `feature/agent-tools-agui`

This revision records the decisions taken after revision 3 and what was built. **Where it differs from the parts
below, this section wins**; the parts below are kept as the reasoning behind the design.

Decisions (user, turn 4):

- **No web tools.** The parent and local sub-agents get no `web_fetch`; web work is delegated to Claude Code.
- **Grants by tool name, per spawn, not tiers.** The parent has every tool in `TapeAgent:Tools:Available` (all by
  default). A local sub-agent gets exactly the tools its task's `tools` field names, fixed at spawn and carried in
  the worker's environment (`REDSTAR_SUBAGENT_TOOLS`), not in A2A metadata. External agents and Claude Code get
  no grant; a future revision will specify Claude Code's tools per task.
- **`shell_run` is on by default** (part of the base set), not opt-in.
- **Approvals: bypass mode.** Every tool call runs without asking. Per-call approval (as AG-UI interrupts) and
  configurable policies are a later stage.
- **Workspace = the run's working directory** for the parent and every sub-agent kind. Claude Code's
  `WorkingDirectory` must be inside it.
- **Full streaming.** Sub-agents stream text, reasoning, steps, tool calls, shell output and results to the
  parent's UI (and the console's `⇄` lines), several at once, never to the parent's model.

Built:

| Piece | Where |
| --- | --- |
| Workspace confinement, `fs_list`/`fs_read`/`fs_search`/`fs_write`/`fs_edit`/`shell_run` | `Tools/Workspace.cs`, `Tools/WorkspaceTools.cs` |
| `plan_update` (a tape `plan` event; the UI's plan) | `Tools/TapeTools.cs` |
| Per-spawn grants, validated before a stage starts | `SubAgentBrief.Tools`, `SubAgentPool`, `ProcessSubAgentLauncher`, `WorkerCommand.GrantedTools` |
| Sub-agent activity over A2A (`redstar.event` metadata), Claude Code mapped to it, `ISubAgentObserver` | `Orchestration/SubAgentActivity.cs`, `SubAgentWorker`, `SubAgentA2A`, `ClaudeCodeAgentConnector` |
| One run's setup shared by console and UI | `Commands/AgentRun.cs` |
| `redstar-agent ui`: loopback AG-UI host, per-run token, embedded page | `Commands/UiCommand.cs`, `Ui/` |
| Tests | `WorkspaceToolsTests` (`Tools`), `SubAgentGrantAndActivityTests` (`Orchestration`), `AgUiHostTests` (`AgUi`) |

Not built yet (from the parts below): a tool registry with MCP-server tools (`ToolCatalog`), the `redstar.tools`
metadata grant, approvals and policies, a web tool, the snapshot route showing sub-agents' past conversations
(the page shows them live; on reload only the parent's tape is shown), and per-task tools for Claude Code.

Verified live (Kilo, `kilo-auto/free`, with a personal access token as `RedStar:Agents:Kilo:ApiKey`): a solo turn;
an orchestrated turn where a sub-agent granted only `fs_write`/`fs_read` wrote a file the orchestrator then checked
with its own `fs_read`; and `redstar-agent ui` running two granted sub-agents in parallel, both streaming live and
nested under their delegate call, with the plan updating.

## Ground rules

1. **The parent owns the history and the plan.** The orchestrator's tape is the only record of a run's
   conversation. Only the orchestrator decides:
   - what each sub-agent is told (its brief and follow-ups);
   - which tools each sub-agent may use;
   - when the plan is complete.

   The UI is a window onto the tape plus an input box. It never supplies history, state or context, and it never
   instructs a sub-agent.
2. **One UI per parent run, and everything nests inside it.** A run of `redstar-agent` is one parent agent with one
   UI. Its sub-agents have no UI, endpoint or output of their own. Every sub-agent update travels over the
   sub-agent's private A2A connection to the parent's pool, and from there only into the parent's UI, under that
   sub-agent's card. Nothing reaches another run, a shared server, or the orchestrator model's context.
3. **Agents can do real work.** A small primary tool set (workspace files, search, shell, web fetch, a tape-native
   plan) for local sub-agents and, read-only, for the parent. It is extensible later through MCP, and every tool
   call shows in the UI, nested under whoever made it.

## Why this is worth doing

- **Real work without Claude Code.** Today the parent and every non-Claude sub-agent have only tape tools, so
  anything concrete (reading a repo, writing a file, running a build) must go to the `claude-code` sub-agent.
  With the primary tools, any provider and model can do the work. The orchestrator can also choose cheap or local
  models for cheap tasks, which is the point of naming a model per task.
- **The parent can check results.** With read tools, the orchestrator can verify what sub-agents wrote instead of
  trusting their replies.
- **A plan the user can watch.** The plan tool puts the orchestrator's work items on the tape and in the UI,
  ticked off as sub-agents report back, until completion.
- **A real interface.** Each run gets its own page with nested sub-agent cards, live tool activity and tape state,
  instead of `⇄` lines on stderr.
- **Human-in-the-loop (later stage).** Approvals for risky tools and `ask_user`, which a console can't offer.

## Package check (verified 2026-12-16 on nuget.org)

| Package | Latest | Use |
| --- | --- | --- |
| `AGUI.Abstractions` | **1.0.1** (stable) | AG-UI 1.0 events, messages, interrupts, capabilities. In `RedStar.Agent`. |
| `AGUI.Formatting` | **1.0.1** (stable) | `SseEventStreamFormatter`. In `RedStar.Agent`. |
| `AGUI.Client` | 1.0.1 (stable) | `AGUIChatClient`, in the test project only, as an independent stream validator. |
| `ModelContextProtocol` | **2.4.1** (stable) | MCP client, for the tool-extension stage only. |
| `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore` | 1.29.0-preview | **Not used.** It runs MAF's loop over client-supplied history, which breaks rule 1. |
| `Microsoft.Agents.AI.AGUI` | 1.13.0-preview | **Deprecated**, replaced by `AGUI.Abstractions`. |
| MAF 1.29 `FileAccessProvider`, `FileSystemAgentFileStore`, `TodoProvider` | in `Microsoft.Agents.AI` 1.29.0 | **Not used.** See below. |

- **Compatibility.** A scratch net10.0 project with `AGUI.*` 1.0.1 next to MAF 1.29.0, `Microsoft.Agents.AI.A2A`
  1.29.0-rc1, `A2A.AspNetCore` 1.0.0-preview4, `Microsoft.Extensions.AI` 11.1.0 and the `System.Text.Json` 11.0.1
  pin built clean (no NU1605/NU1903). `AGUI.*` needs only `Microsoft.Extensions.AI.Abstractions` ≥ 10.6, so it
  stays outside the "move together" set.
- **Why not MAF's file and todo tools.** They exist in 1.29 but are all marked **experimental (`MAAI001`,
  "evaluation purposes only")**. They are also `AIContextProvider`s, which supply invocable `AIFunction`s through
  MAF's own loop. `TodoProvider` keeps its list in the MAF session, which we never use (*the tape is the only
  history*). We write our own small tools, run by the runner like the tape tools. We copy
  `FileSystemAgentFileStore`'s path-safety rules (reject `..`, rooted paths, symlinks and reparse points), not the
  type. Re-check at each MAF upgrade, and note it in the `maf-upgrade` skill.

## Part A: the primary tool set

### Tools

All of these are declarations run by `TapeAgentRunner`, exactly like the tape tools. Calls and results are
ordinary `tool_call`/`tool_result` entries on the caller's own tape, so the loop and its invariants don't change.

| Tool | Tier | What it does |
| --- | --- | --- |
| `fs_list` | read | List a workspace directory, with optional glob and depth (capped). |
| `fs_read` | read | Read a file, with line numbers and an offset/limit window (capped). |
| `fs_search` | read | Regex search across the workspace, with an optional glob and base directory. Returns path:line:text (capped). |
| `web_fetch` | read | GET a public `http(s)` URL and return readable text (size and time capped). It sends no credentials, and refuses loopback and private addresses. |
| `fs_write` | write | Create a file, or overwrite one with `overwrite: true`. |
| `fs_edit` | write | Exact-text replace. `old_text` must match exactly once unless `replace_all` is set; the result reports the line range changed. |
| `shell_run` | execute | Run one command in the workspace with a timeout and an output cap. Returns the exit code and output (head and tail kept when cut). The shell comes from configuration (`pwsh` on Windows, `bash` elsewhere). |
| `plan_update` | plan | The parent's plan: set or update items (`id`, `title`, `status` = pending/in_progress/done/failed, `assignee` = `sa1`/agent, `note`). Recorded on the tape as a `plan` event; the latest plan is part of the view and of the UI state. |

Deliberately not in the primary set: file delete, move, process control and network beyond GET. Those come later,
through MCP or after approvals exist.

### Who gets what

| Role | Default tiers | Notes |
| --- | --- | --- |
| Parent (orchestrator) | `read`, `plan` | It reads to plan and to check results, and still delegates the work. The instructions change from "never do the work" to "never write or execute; read to plan and verify". |
| Solo agent (`Orchestrate` off) | `read`, `write` | |
| Local sub-agent | what the orchestrator grants in the brief, within `TapeAgent:Tools:SubAgentMaxTiers` (default `read`, `write`) | |
| Claude Code sub-agent | unchanged (its own tools, `AllowedTools`) | |
| External A2A agent | its own tools | |

- **`execute` is off by default everywhere.** Turning it on is an explicit config choice
  (`TapeAgent:Tools:SubAgentMaxTiers` including `execute`) until approvals exist (stage 4).
- **The orchestrator controls sub-agent tools (rule 1).** `subagent_delegate` gains a `tools` field per item, a
  list of tiers. The pool sends it on the first A2A message as `redstar.tools` metadata. The worker grants the
  *intersection* of the requested tiers and `SubAgentMaxTiers`, and a request beyond the ceiling is refused before
  the sub-agent starts (like `CheckModel`). No flag and no environment variable is needed, so "the command line
  sets only provider and model" still holds.

### Workspace and safety

- **One workspace per run:** `TapeAgent:Tools:Workspace`, default the current directory. All `fs_*`, `shell_run`
  working directories and `fs_search` roots resolve under it.
  - Path checks follow MAF's store: no `..` escape, no rooted paths, no symlink or reparse-point segments.
  - `.git` contents are readable but never writable.
- **Sub-agents share the parent's workspace,** so their work lands where the orchestrator can read it.
  - Parallel writers could collide. The orchestrator instructions say: give parallel items disjoint files.
  - `fs_edit` refuses to write if the file changed since the caller last read it (a content hash from the last
    `fs_read` or `fs_write`), so a collision becomes an error, not a silent overwrite.
  - Git worktree per sub-agent is a later option (decision **D6**).
- **Output caps** reuse `TapeTools`' 12k cap, and say when output was cut, so tape size stays bounded.
- **Secrets.** `shell_run` gets the run's environment *minus* `RedStar__*` and `REDSTAR_*` variables, so provider
  keys and the worker token can't be echoed into a tape. `web_fetch` follows the existing address checks.

### Structure (extensible)

- **`IAgentTool`:** `Name`, `Tier`, `Declaration`, `InvokeAsync(args, ToolContext, progress)`. `ToolContext`
  carries the workspace and caps; `progress` lets `shell_run` stream output.
- **`ToolCatalog.Build(role, tiers, options)`:** one explicit list in one place, following the repo's "explicit
  switches over registries" convention. `TapeTools` dispatches to it after the tape and sub-agent tools.
- **`IRunObserver.OnToolProgress(call, text)`:** a new no-op-default method, so a long command's output streams
  live while the tape records only the final, capped result.
- **Extension, stage 5: MCP servers.** `TapeAgent:Tools:McpServers` (stdio or http, via `ModelContextProtocol`
  2.4.1). Each server tool becomes a declaration named `mcp__<server>__<tool>` with a configured tier (default
  `execute`) and is invoked by the runner. Configuration chooses which roles see which servers, and the
  orchestrator can grant them per brief like any tier. This also connects to `plans/skills-support.md`.

## Part B: one nested UI per parent run

### Start and lifetime

- **`redstar-agent ui`,** a new command next to the default and the hidden `worker`; its only flags are `--agent` and
  `--model`. It opens one tape, one runner and one sub-agent pool, exactly like the console command.
- **Its own endpoint.**
  - Kestrel on loopback, port 0 by default (`TapeAgent:Ui:Port`), with a fresh random token per run.
  - The console prints `http://127.0.0.1:<port>/#token=…`. The token is in the fragment, so it never appears in a
    request line or a log.
  - With `TapeAgent:Ui:OpenBrowser` (default on), the run opens the page itself.
- **Its own page.** A single static HTML/JS page embedded in the executable (no build step, no CDN). All state is
  that run's: transcript, plan, sub-agent cards, tool activity, panels and drafts. Tab-local storage is keyed by
  tape name and port.
- **Bound to its tape.** `threadId` must be this run's current tape (or the fork it moved to), or the request gets a
  404. One turn at a time: a second POST while a turn runs gets a 409.
- **Ending.** The run ends when the console gets Ctrl+C twice or `,quit`, or when stdin closes; the pool is
  disposed as today. Closing the tab cancels only the turn in progress. Reopening the URL resyncs from the tape.
- **Per-tape lock.** `JsonlTapeStore` takes a lock file (with the PID, so a stale lock can be taken over) for the
  life of a run, console runs included. A second run on the same session is refused at startup. This finally
  enforces *one process per tape*.

### Nesting and no leaks (rule 2)

- **Workers stay headless.** They host only their A2A endpoint, as now. No AG-UI, no page, and the one stdout line
  is the endpoint announcement.
- **Sub-agent events reach only the parent.** They flow worker → A2A status updates on that sub-agent's private,
  token-protected loopback connection → the parent's `SubAgentPool` → `ISubAgentObserver` → this run's UI.
  - External A2A agents and Claude Code feed the same observer, so they nest the same way.
  - With nested delegation, a sub-agent of a sub-agent would nest under `parentSubagentRunId`. RedStar stays one
    level deep today, so this is only future-proofing.
- **The model never sees it.** Sub-agent activity goes to the UI, never into the orchestrator's context. The
  orchestrator still receives only the contracted reply (*only the contracted result comes back*).
- **Structured progress.** This is the A2A change. Today's free-text notes ("step 3", "tool fs_read") become
  structured `redstar.progress` metadata on the working status updates:
  - `step` starts and ends;
  - `tool` start and end, with the name, an **argument preview** and a **result summary**, each capped at 300
    characters, plus status, duration and output size;
  - `shell` output chunks, capped.

  Full arguments, outputs and the sub-agent's own text stay on its tape. The heartbeat and idle-timeout rules are
  unchanged. *Progress is liveness, not content* becomes: **sub-agent activity is for the parent's UI only, and
  never reaches the orchestrator model.**

### History handling (rule 1)

- **Input is only the new user turn.** From `RunAgentInput.messages`, only the trailing user message the tape
  doesn't already have is accepted. The rest of `messages`, and `state`, `context`, `tools` and `forwardedProps`
  (except the stage-3 command channel), are ignored.
- **Branching is explicit.** Client-side edits have no effect; branching is `,fork`.
- **The tape refreshes the client.** Each turn opens with `MESSAGES_SNAPSHOT` from the tape (ids `t<entryId>`;
  anchors as dividers; the view origin marked) and `STATE_SNAPSHOT`, replacing whatever the client held.
- **Declared in capabilities** as `custom.redstar.history = "agent"`. This deviates from the spec's client-owned
  history; generic clients still display correctly.

### Event mapping

A new `AgUiRunObserver : IRunObserver` (parent) and an `ISubAgentObserver` adapter (sub-agents) write into one
`Channel<BaseEvent>` per run, which the endpoint drains. The runner never blocks on the browser.

| Source | AG-UI events |
| --- | --- |
| turn starts | `RUN_STARTED`, `MESSAGES_SNAPSHOT`, `STATE_SNAPSHOT` (tape phase, anchors, budget, plan, sub-agents, workspace) |
| parent step | `STEP_STARTED` / `STEP_FINISHED` |
| parent reasoning / text | `REASONING_*` (only with `ShowReasoning`) / `TEXT_MESSAGE_*` |
| parent tool call / result | `TOOL_CALL_START/ARGS/END` / `TOOL_CALL_RESULT`. The page renders `fs_edit` as a diff, `fs_read` collapsed and `plan_update` as the plan panel. |
| parent `shell_run` output | `ACTIVITY_SNAPSHOT/DELTA` (`tool_output`, keyed by the tool call), then `TOOL_CALL_RESULT` |
| `plan_update`, handoff, compaction, fork/merge | `STATE_DELTA` (JSON Patch on plan, phase, anchors, budget) |
| sub-agent started | `SUBAGENT_STARTED` (`subagentRunId` `sa1.t<turn>`, `name`, `description` = objective, `parentToolCallId` = the delegate call; tier grant, provider and model in metadata) |
| sub-agent step / tool / shell output | `STEP_*`, `TOOL_CALL_*` (preview args, summary result) and `ACTIVITY_*`, all with that `subagentRunId`, rendered inside its card |
| sub-agent reply / failure / `input_required` | `SUBAGENT_FINISHED` (`result: {status, truncated}`) / `SUBAGENT_ERROR` / `SUBAGENT_FINISHED` (suspended) |
| run ends / step limit / exception | `RUN_FINISHED` / `RUN_FINISHED` + `metadata.redstar.status` / `RUN_ERROR` |

### Console parity

The console uses the same structured observers. Its `⇄` lines gain the tool names and statuses in a compact form,
so the tools are visible without the UI.

## Stages

| # | Stage | Size | Contents |
| --- | --- | --- | --- |
| 1 | **Primary tools** | L | `IAgentTool`/`ToolCatalog`; `fs_*`, `web_fetch`, `plan_update`, and `shell_run` (opt-in); workspace and path safety; tiers, `SubAgentMaxTiers`, the brief's `tools` field and the `redstar.tools` A2A metadata; the instruction updates; the console rendering. Useful on its own, with no UI. |
| 2 | **Structured nested progress** | M | `redstar.progress` A2A metadata from workers; `ISubAgentObserver` replacing the pool's `Action<string>`; Claude Code `tool_use` and external agents mapped into it; the per-tape lock. |
| 3 | **Per-run UI** | L | The `ui` command, `AgUiHost`, the tape-input gate, projection, observers, the embedded page, and the REPL-command channel (`forwardedProps.redstar.command`); read-only sub-agent tape drill-down; `GET /capabilities`; token usage. |
| 4 | **Human-in-the-loop** | L | Interrupts, all answered on the parent's tape: `ask_user`; delegation approval (approve, or reject with a note; no brief edits); approval of `write`/`execute` calls by the parent; sub-agent approvals (see **D5**). Once approvals exist, `execute` can default to "allowed with approval" in UI runs. |
| 5 | **Extension** | M | MCP servers as tools, and optionally AG-UI-only agents as sub-agents, with RedStar as the client, so the orchestrator still picks what history they get. |

Stages 1–2 improve the console agent by themselves. Stage 3 depends on 2 for nesting.

### Tests (per stage, all on existing patterns)

- **Tools** (new category `Tools`):
  - path-escape attempts (`..`, rooted, symlink, junction), caps, the `fs_edit` uniqueness and stale-file checks;
  - `shell_run` timeout, cap and scrubbed environment;
  - `web_fetch` against a local scripted server, and its refusal of private addresses;
  - tier intersection and refusals.
- **Orchestration:** the `redstar.tools` grant reaches a scripted worker; structured progress is classified; a
  sub-agent's progress never appears in the orchestrator's view (asserted on the `TapeView`).
- **UI** (new category `AgUi`), using `AGUIChatClient` on `TestServer`:
  - nesting, so every sub-agent event carries its `subagentRunId` and none appears unattributed;
  - client history is ignored;
  - `threadId` binding, the 409, the token, cancel on disconnect, the lock.
- **Processes:** one end-to-end test where a Kilo-scripted worker uses `fs_write` and the parent reads the file back.

## Risks

- **Real side effects.** Write tools change the user's files.
  - Mitigations: workspace confinement, `execute` off by default, the stale-file check, `.git` read-only, and
    approvals in stage 4.
  - The README must say plainly what a sub-agent can do once given `write`.
- **Parallel sub-agents in one workspace** can still conflict at a coarser level, for example two sub-agents
  editing related files. That is a planning matter for the orchestrator; worktrees (D6) are the structural fix.
- **Weaker models misuse tools.** The orchestrator grants tiers per task, and caps keep a confused model from
  flooding its tape.
- **Spec deviation on history.** Declared, and our own page is the primary client.

## Decisions for you

- **D1. Go / no-go and order.** Recommendation: stages 1–2 first (useful in the console right away), then 3, then 4.
- **D2. The parent's tools:** `read` + `plan` (recommended: it verifies but still delegates), or full tools.
- **D3. The sub-agent ceiling by default:** `read` + `write` (recommended), or `read` only until approvals exist.
- **D4. How much sub-agent tool detail the UI shows:** previews capped at 300 characters (recommended), names only,
  or full arguments and results.
- **D5. Approving a sub-agent's risky call** (stage 4):
  - (a) an interrupt nested in its card, with only yes/no returned to the worker and recorded on both tapes;
  - (b) no runtime approvals for sub-agents at all: the orchestrator's tier grant is the only control
    (recommended to start; (a) later).
- **D6. Workspace isolation for parallel writers:** a shared workspace with disjoint-file planning (recommended
  now), or a git worktree per sub-agent (later).
- **D7. Which tape a UI run uses:** the configured `TapeAgent:Session`, guarded by the lock (recommended), or a
  fresh tape per run.

## Verification

- `dotnet test RedStar.slnx` green, and `test-agent.cmd Tools|Orchestration|AgUi` for the stages touched.
- Manual, keyless: Kilo free model, `TapeAgent__Ephemeral=true`. Ask for a small file change in a scratch
  workspace, and watch the parent plan, delegate, the sub-agent read and write, and the parent verify, all nested
  in one page. A second `redstar-agent ui` shows a separate page that sees none of it.
