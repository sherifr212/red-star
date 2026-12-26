# AGENTS.md -- RedStar.UnitTest.Agent

Scoped guide for `src/RedStar.UnitTest.Agent`, the xUnit tests for **`RedStar.Agent`** (`redstar-agent`). Read
the root [AGENTS.md](../../AGENTS.md) and [RedStar.Agent's guide](../RedStar.Agent/AGENTS.md) first. The tests
here are the executable form of that guide's invariants.

## Scope

- References `RedStar.Base` and `RedStar.Agent`. It sees `RedStar.Agent`'s `internal` types through
  `InternalsVisibleTo("RedStar.UnitTest.Agent")` in `RedStar.Agent/AssemblyInfo.cs`. Never reference
  `RedStar.Cli` or the other test projects.
- It's part of both `src/RedStar.slnx` and the agent-only `src/RedStar.Agent.slnx`, where it sits in the
  `Agent` folder right after `RedStar.Agent`.
- Everything runs in memory: `InMemoryTapeStore`, scripted chat clients, and in-memory configuration. No file
  system, except the read-only check of the tracked config files described below, and the workspace tools'
  tests (`Tools`, and the grant and UI tests that use a tool), which work in their own fresh `%TEMP%/redstar-*`
  folder and delete it afterwards (xUnit 2 calls `IDisposable`/`IAsyncLifetime`, not `IAsyncDisposable`). No network: A2A endpoints run on
  ASP.NET's in-memory test server (`Microsoft.AspNetCore.TestHost`), never a socket.
- **Except two categories, which run what a user runs.** `Processes` starts the real, built `redstar-agent`
  (orchestrator and `worker` children) with real sockets and tapes on disk, against a scripted model endpoint on
  loopback, so it is deterministic. `Claude` uses the real `claude` CLI. Both read the build from `build/agent/`
  (the test project references `RedStar.Agent`, so building the tests builds it) through an isolated copy without
  `*.local.json`, and write only under `%TEMP%/redstar-tests`. `Claude` tests carry `[ClaudeFact]`, which skips
  them when `claude` is not on PATH or `REDSTAR_CLAUDE_TESTS=0`; `REDSTAR_CLAUDE_TEST_MODEL` picks the model
  (default `haiku`).

## What's covered

| Class | Covers |
| --- | --- |
| `TapeTests` | JSONL store (monotonic ids that survive reopening, a torn final line skipped), `SeedAsync` refusing a non-empty tape, tape-name validation, correction as a new fact, handoff (anchor with state contract + hidden event), interrupted-call repair, fork/merge appending only the delta |
| `ViewAssemblerTests` | View rules: starting after the last anchor with the inherited-state note, the `Everything` origin, `context=false`, dropping a result orphaned by a mid-step handoff, call/result pairing with correction notes deferred, the leading user turn |
| `TapeAgentRunnerTests` | The loop: plain answers, tool calls recorded as call/result pairs and replayed, a `tape_handoff` mid-run changing the next step's view, the step limit, auto-compaction without deleting history, and `ParseCompaction`'s tolerance of fenced/raw summaries |
| `AgentOptionsFactoryTests` | Provider precedence (`--agent` > `TapeAgent:DefaultProvider` > ClaudeCode, with no files at all too), case-insensitive matching, unsupported values naming their source, `--model` landing on the chosen provider, config-only settings, and that the **tracked** `appsettings.json` and `appsettings.local.sample.json` parse and list every supported provider |
| `SubAgentWorkerTests` | The child side: a reply carries only the final answer (reasoning and tool traffic stay on the sub-agent's tape), the brief as the whole opening context, progress notes with tool names but never arguments, follow-ups in the same A2A context on the same tape, a second context rejected, condensing and then truncating an over-long reply, the step limit's best-effort reply, model failure as a failed task that leaves the worker serving, the agent card, brief validation, and `SubAgentUpdate.Classify` (raw status text, RedStar metadata or none, `input-required`, plain-message replies) |
| `SubAgentPoolTests` | The orchestrator side: tasks in one call run in parallel, own `__sub__<n>` tapes and `sa<n>` ids (unique across restarts and forks), closing least-recently-used idle sub-agents at the limit, refusing only when working ones fill it, a stage refused on an invalid tape name changing nothing, `subagent_close`, progress keeping a slow sub-agent alive, silence/crash/cancellation killing one and reporting it failed (a stream that breaks off after part of a reply too, never `ok`), a turn the agent reports failed as an error reply that keeps the sub-agent (its reason kept ahead of any partial reply), follow-up routing, every local task naming its provider and model (nothing inherited, provider made canonical), the reply-size backstop, dispose closing live and releasing failed ones (a sub-agent closed mid-turn stays closed; one still connecting is released when it arrives; a shutdown that throws strands nothing), external A2A agents (routing by `agent`, no process or tape, a silent one sent `tasks/cancel` for its running task but a finished one never, counting against the live limit, follow-ups, `input_required`, a forged or unknown status limited to the known values, an A2A task naming a provider or model refused, unknown names failing up front, the tools describing them, connector config validation), an orchestrator run through `subagent_delegate` seeing only the contracted replies, helpful errors for empty tool arguments, role-specific instructions, and the worker's start info |
| `ClaudeCodeSubAgentTests` | The built-in Claude Code sub-agent through the real pool, `ClaudeCodeChatClient` and `ChatClientAgent`, with a scripted `claude` (`ScriptedClaudeRunner`, stream-json lines): the reply is the final message, not the narration; tools as progress; one resumed session for follow-ups; a Claude error failing only the turn; a task needing a model and no provider; settings layered over the CLI's with read-only tools by default; no MCP servers unless an allowed tool is an MCP one; finding the CLI on PATH; unique agent names across connectors; the tool description |
| `ConsoleRunObserverTests` | Redirected stdout getting only the final answer (narration from tool steps held back), terminal output streaming, and the tagged `<result>` rendering of sub-agent replies (which a reply can't break out of) |
| `SubAgentProcessTests` | Real processes: a pool on real `worker` children (a parallel stage that provably overlaps, a follow-up answered from the worker's kept context, tapes on disk, close ending the processes), cancellation killing a child, a child that can't start reporting its own stderr reason, `redstar-agent -p` running a parallel stage, follow-up, serial stage and close and answering from their results, and the REPL keeping sub-agents alive across user turns until `,quit` |
| `ClaudeCodeProviderProcessTests` | `--agent ClaudeCode` as a user runs it, with only the `claude` executable replaced (`FakeClaudeCli`): the tool loop over the CLI, a worker on provider `ClaudeCode` that finds the CLI through inherited `RedStar__*` settings, a run and its worker with no `appsettings` file and no flag (`AgentBuild.ExecutableWithoutConfiguration`, `claude` on PATH), and the errors when the CLI is missing or signed out |
| `ClaudeLiveTests` | The real `claude` CLI: a run with no configuration at all reading and writing files, `--agent ClaudeCode` using RedStar's tools, orchestrating workers on Claude Code, and never attaching an `@file` the conversation mentions; the Claude Code sub-agent reading a file with its own tool and answering a follow-up from its kept session; the real `redstar-agent` offering Claude Code out of the box and answering from its result; and a whole orchestration run by Claude's own decisions (through `ClaudeBridge`): a parallel stage of two local workers on the provider and model it named, close, and an answer built from their results. Assertions check only facts a model had to get from the work (a random number in a file, arithmetic), never wording; a wrong fact (a model slip, relayed exactly) gets up to `ModelAttempts` tries, the plumbing none |
| `WorkspaceToolsTests` | The workspace tools through `TapeTools`: only granted tools declared or run, `Normalize`, paths outside the workspace (`..`, absolute) refused for reading and writing, links and junctions never followed, `.git` readable but not writable, `fs_write` replacing only with `overwrite` after a read, `fs_edit` exact-unique matching and refusing a file changed since it was read, numbered reads, list and search, `shell_run` streaming output and failing on a non-zero exit, and its environment without RedStar settings, the providers' key variables, or any variable holding a resolved key value whatever its name (fake values set in-process, never read from the machine) |
| `SubAgentGrantAndActivityTests` | Tools granted per spawn: exactly what the sub-agent's model is offered and can use in the workspace, none without a grant, an ungrantable tool refusing the stage before anything starts, tools refused for an external agent, the worker reading its grant from the spawn environment; activity of parallel sub-agents reaching the pool's observer attributed per turn (with the delegating call id and the brief as sent) and never the reply; `SubAgentActivity` round-tripping |
| `AgUiHostTests` | The run UI on the in-memory test server: the page without a token but every API with it (and the CSP), a turn streamed as AG-UI events (`RUN_STARTED`, `MESSAGES_SNAPSHOT`, `STATE_SNAPSHOT`, text, `RUN_FINISHED`) and recorded on the tape, client-sent history ignored, bad input and another thread refused, one turn at a time (409), tool calls and the plan streamed; `AgUiEventBridge` nesting parallel sub-agent turns under their run ids with prefixed tool ids, closing what they opened, and dropping events outside a run |
| `MeetingRulesTests` | The owner's [meeting rules](../RedStar.Agent/AGENTS.md#meeting-rules): folder access list, refused locations, no tools or outgoing code, the room's member list, the guest's name, Claude Code only. Never adapt one to make a change pass |
| `MeetingInviteReaderTests`, `MeetingCaptureTests`, `MeetingSessionTests` | Invitations (links, Meet codes, SafeLinks and Google redirects, `.ics`, `.eml`, hostile links); captions to lines and which screens are kept; a whole meeting on a scripted room and model |
| `MeetingTurnTests` | `TurnTracker`: Meet's growing speaker turns cut into final lines that repeat and lose nothing when a turn is reworded or loses its beginning |
| `GoogleMeetWebRoomTests` | The same as `TeamsWebRoomTests` for Meet: both captions layouts, no camera ever taken for a shared screen, refusals and redirects with nothing typed |
| `TeamsWebRoomTests` | `TeamsWebRoom` in the installed Edge, headless, against a fake Teams page that logs every click and key. No network. Skipped without Edge. It can't show that Teams' real page still matches |
| `MeetingProcessTests`, `MeetingClaudeTests` | The real executable's refusals; real Claude Code reading a shared picture |
| `CategoryConventionTests` (in `TestCategories.cs`) | Every test class has exactly one known category (see [Test categories](#test-categories)) |
| `ProviderAgentBuilderTests` | Kilo and IBM Bob routing through `ProviderAgentBuilder` against a fake gateway: model listing, rejecting a model that isn't listed, no `Authorization` header without a Kilo key, Claude Code running the CLI with no request to any gateway and noting when the login wouldn't be used, Bob's `Authorization: Apikey` on listing and chat and its failure before any request without a key (tests set a fake key in config, never the machine's `IBM_BOB_API_KEY`), `DefaultProvider` routing |

## Fakes and patterns

- **`Fakes/ScriptedChatClient`:** answers each successive model call with the next scripted response
  (`ScriptedChatClient.Text(...)`, tool-call contents, ...) and records every call's messages (`Calls`) and
  options (`Options`). Wrap it with `client.AsAIAgent(...)` and pass it to `TapeAgentRunner`, as
  `TapeAgentRunnerTests.Build` does. Assert on what the model was **sent** (the rebuilt view) as well as on what
  ended up **on the tape**.
- **Configuration:** build `IConfiguration` with `AddInMemoryCollection`, and call
  `AgentOptionsFactory.Build(IConfiguration, AgentOverrides)`. Never call the `basePath` overload against the
  build output. It reads the developer's git-ignored `appsettings.local.json`, which may set anything,
  `DefaultProvider` included. The config-file test reads only the tracked files, straight from
  `src/RedStar.Agent`.
- **Provider routing:** construct `ProviderAgentBuilder` with real typed-HttpClient wrappers. Only the provider
  under test gets a fake gateway handler (chained behind `ConditionalAuthHandler` where production does that);
  the others get plain `HttpClient`s that would fail if used. The fake gateway answers `/models` with a model
  list and anything else with a minimal `chat.completion`.
- **Sub-agents (`Fakes/SubAgentFakes`):** every sub-agent is a real A2A endpoint. `InMemoryA2AConnection` hosts a
  handler in `SubAgentHost` on the in-memory test server and connects MAF's `A2AAgent` from its agent card, so
  only the process is faked.
  - **Real workers.** `InProcessSubAgentLauncher` hosts a real `SubAgentWorker` and `TapeAgentRunner` per
    sub-agent, each driven by the next `ScriptedChatClient`. Set its `WorkspaceRoot` to let it grant workspace
    tools (`LaunchedTools` records each grant); without one it refuses grants, like the other fakes.
  - **Scripted turns.** `ScriptedSubAgentLauncher` (and `ScriptedRemoteConnector` for external agents) runs a
    test script per turn with a `ScriptedTurn`: `ReplyAsync`, `PartialAsync` (an artifact without ending the turn), `ProgressAsync`, `FailAsync`, `AskAsync`
    (`input-required`), `TaskName`/`FollowUp` parsed from the prompt. A script that returns without replying is a
    crash; one that waits on `turn.CancellationToken` hangs until killed. `ScriptedSubAgentLauncher.Echo()`
    answers with the task name.
  - **Real processes (`Processes`).** `FakeModelServer` is an OpenAI-compatible endpoint (`/models`, streamed
    `/chat/completions`) on a loopback port, answered by a script; `ProviderEnvironment()` points a process's Kilo
    provider at it. `ArithmeticScript` plays both roles: as orchestrator it runs the sub-agent graph the user's
    prompt describes (a parallel stage, a follow-up, a serial stage briefed with earlier results, close) and
    answers only from the returned `<result>` blocks; as sub-agent it calls a real tape tool, then does arithmetic
    on its own brief, so a correct follow-up proves the worker kept its context. `AgentBuild` copies the built
    executable without `*.local.json`, runs it (`RunAsync`, with stdin lines for the REPL), and checks that child
    pids (from the `(pid N)` markers) have exited.
  - **`FakeClaudeCli`** writes a stand-in `claude` executable (`.cmd` or shell script) that saves each request and its
    arguments and answers by the first marker the request contains.
  - **Claude (`Claude`).** `ClaudeBridge.Script(model)` is a `FakeModelServer` script that answers every request
    with one `claude --print` call: no tools of its own, run in an empty temp folder, the request rendered as text
    on stdin, and the answer one JSON object (`{"call":...}` or `{"say":...}`). It asks for plain JSON rather than
    using `--json-schema`, which Claude Code implements as a tool and which made Claude try the declared tools as
    its own and sometimes give up. `ClaudeCli` finds the CLI and the model; `ScriptedClaudeRunner` (in
    `ClaudeCodeSubAgentTests`) stands in for it in the deterministic tests.
  - **Timing.** Only the `Processes` and `Claude` categories start real processes. Keep timing-based tests' margins wide (gaps well under the idle
    timeout), since a loaded machine stretches delays.
- **Tape assertions:** read entries back with `session.Current.ReadAsync()` and check `Kind`, `AnchorName`, and
  payload or meta properties. Expect `session/start` as entry 0.
- Never assert that something was *changed* on a tape. Corrections and repairs are *new* entries.

## When you change the agent

- A new tape behavior or view rule needs a test in `TapeTests`/`ViewAssemblerTests`, plus a runner-level test
  if it affects the loop.
- A new provider: add it to the `AgentFlag_IsMatchedCaseInsensitively` and `ModelFlag_LandsOnTheSelectedProvider`
  theories, and add a `ProviderAgentBuilderTests` routing test. The config-file test then fails until the
  provider's section is in both tracked config files, which is intended.
- A new `TapeAgent:*` key: extend `TapeSection_ComesFromConfig`, and add the key to both tracked config files.
- A protocol or orchestration change: cover the child side in `SubAgentWorkerTests` and the orchestrator side in
  `SubAgentPoolTests`, and keep the end-to-end `Orchestrator_DelegatesThroughTheTool_...` test passing.

## Test categories

Every test class carries exactly one `[Trait(TestCategories.Name, TestCategories.X)]`, defined in
`TestCategories.cs`. A category names the area under test and follows `RedStar.Agent`'s source folders, so the
group to run after a change is the folder you changed. `CategoryConventionTests` fails when a class has no
category or an unknown one, so a new test class must pick one (or add a category to `TestCategories.All`).

| Category | Classes | Run it after changing |
| --- | --- | --- |
| `Tapes` | `TapeTests` | `Tapes/` |
| `Context` | `ViewAssemblerTests` | `Context/` |
| `Runtime` | `TapeAgentRunnerTests` | `Runtime/` (the loop, compaction, instructions) |
| `Orchestration` | `SubAgentWorkerTests`, `SubAgentPoolTests`, `ClaudeCodeSubAgentTests`, `SubAgentGrantAndActivityTests` | `Orchestration/`, `Tools/SubAgentTools`, `Commands/WorkerCommand` |
| `Tools` | `WorkspaceToolsTests` | `Tools/Workspace`, `Tools/WorkspaceTools`, `Tools/TapeTools` dispatch |
| `AgUi` | `AgUiHostTests` | `Ui/`, `Commands/UiCommand` |
| `Meetings` | `MeetingRulesTests`, `MeetingInviteReaderTests`, `MeetingCaptureTests`, `MeetingTurnTests`, `MeetingSessionTests`, `TeamsWebRoomTests`, `GoogleMeetWebRoomTests` | `Meetings/`, `Commands/MeetingCommand` |
| `Terminal` | `ConsoleRunObserverTests` | `Terminal/` |
| `Configuration` | `AgentOptionsFactoryTests`, `ProviderAgentBuilderTests` | `Configuration/`, `ProviderAgentBuilder`, tracked `appsettings*.json` |
| `Conventions` | `CategoryConventionTests` | this test project's structure |
| `Processes` | `SubAgentProcessTests`, `ClaudeCodeProviderProcessTests`, `MeetingProcessTests` | anything a real run crosses: `Orchestration/`, `Commands/`, `Program.cs`, `Terminal/` output, provider wiring |
| `Claude` | `ClaudeLiveTests`, `MeetingClaudeTests` | Base's `Agents/ClaudeCode`, `ClaudeCodeAgentConnector`, the Claude Code wiring in `AgentCommand`, and before a release (a real model in the loop) |

A change that crosses areas runs each affected category, for example `Category=Runtime|Category=Orchestration`
after a change to `TapeAgentRunner` that the workers depend on. The `Tapes`, `Context` and `Runtime` code sits
under everything else, so a change there that alters behavior warrants the whole agent suite rather than one group.

## Running

From the repo root, `test-agent.cmd` runs every agent test and `test-agent.cmd <Category>` runs one group, both
with minimal console output. The equivalent commands from `src/`:

```
dotnet test RedStar.Agent.slnx                                                  # every agent test
dotnet test RedStar.Agent.slnx --filter "Category=Orchestration"                # one group
dotnet test RedStar.Agent.slnx --filter "Category=Runtime|Category=Orchestration" # several groups
dotnet test RedStar.Agent.slnx --filter "FullyQualifiedName~SubAgentPoolTests"  # one class
```

When to run which (a single group, the whole project, the whole solution) is set out in the root
[AGENTS.md](../../AGENTS.md#running-tests).
