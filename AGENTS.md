# AGENTS.md -- RedStar

Guidance for AI coding agents (Claude Code, Codex, Cursor, Copilot, Gemini CLI, Kilo Code, ...) and for humans
working in this repository. This root file holds what applies everywhere; each project has its own scoped
`AGENTS.md` with the details for that project (see [Where to read next](#where-to-read-next)).

**Before changing code in a project, read that project's `AGENTS.md`.** Tools that load nested files
automatically (Claude Code, Codex, ...) will do this for you when they open files there.

User-facing documentation (features, flags, config keys) lives in [README.md](README.md) and
[src/RedStar.Agent/README.md](src/RedStar.Agent/README.md). These files describe the non-obvious
architecture, invariants and gotchas a change has to respect.

## What RedStar is

A .NET 10 toolkit for talking to LLM backends through one abstraction: the Microsoft Agent Framework's
`AIAgent` (`Microsoft.Agents.AI`), which wraps a `Microsoft.Extensions.AI` `IChatClient`. Each backend
("agent", also "provider") has a factory that builds that `IChatClient` and wraps it in an `AIAgent`.

| Project | Output | What it is |
| --- | --- | --- |
| `src/RedStar.Base` | library | The provider factories, models clients, options, `ChatSession`, telemetry surface and inference logging. |
| `src/RedStar.Cli` | `redstar` (`build/RedStar.Cli.exe`) | Spectre.Console chat CLI: one-shot or REPL, a streaming multi-box UI, and a `models` command. |
| `src/RedStar.Agent` | `redstar-agent` (`build/agent/RedStar.Agent.exe`) | A [tape.systems](https://tape.systems/)-style agent: append-only tape, anchors, handoffs, views. By default an orchestrator that delegates work over A2A to sub-agent child processes of itself or to external A2A agents. It and its sub-agents work in the run's directory with confined workspace tools (`fs_*`, `shell_run`), and `redstar-agent ui` gives one run its own AG-UI web page. `redstar-agent meeting` attends a Teams or Google Meet meeting and keeps private notes. |
| `src/RedStar.UnitTest` | tests | Tests for `RedStar.Base`. |
| `src/RedStar.UnitTest.Cli` | tests | Tests for `RedStar.Cli`. |
| `src/RedStar.UnitTest.Agent` | tests | Tests for `RedStar.Agent`. |

### Providers

| `--agent` | Chat path | Auth | Model listing | In `redstar` | In `redstar-agent` |
| --- | --- | --- | --- | --- | --- |
| `Unsloth` (CLI default) | OpenAI SDK, extra fields via `Patch` | Bearer key (empty allowed) | `GET /v1/models` | yes | no |
| `LMStudio` | OpenAI SDK, or native `/api/v1/chat` when MCP plugins are on | optional | native `GET /api/v0/models` (load state, JIT loading) | yes | yes |
| `GoogleAI` | `Google.GenAI` SDK (not OpenAI-compatible) | key required | `GET v1beta/models` | yes | yes |
| `OpenRouter` | OpenAI SDK | key required | `GET /models` | yes | yes |
| `Kilo` | OpenAI SDK | optional (free models are anonymous); config or a named env var | `GET /models` (public) | yes | yes |
| `ClaudeCode` (agent default) | `claude` CLI subprocess, stream-json | CLI login or API key | fixed alias catalog | yes | yes, as a stateless model; also as the external sub-agent `claude-code` |
| `IBMBob` | OpenAI SDK, `Authorization: Apikey` | key required (config or `IBM_BOB_API_KEY`) | `GET /model/info` (LiteLLM-shaped) | yes | yes |

Provider names are the plain strings in `AgentNames` (matched case-insensitively), not an enum.

## Dependency rules

```
RedStar.Base  <-- RedStar.Cli    <-- RedStar.UnitTest.Cli
      ^       <-- RedStar.Agent  <-- RedStar.UnitTest.Agent
      +---------- RedStar.UnitTest
```

- `RedStar.Base` depends on no other RedStar project.
- `RedStar.Cli` and `RedStar.Agent` depend only on `RedStar.Base`, **never on each other**.
- Each test project references only the project it tests (plus `RedStar.Base`). Test projects never reference
  each other; shared fakes are duplicated on purpose (see the test projects' `AGENTS.md`).
- The OpenTelemetry SDK/exporters, Marten registration and `IHttpClientFactory` wiring belong to the hosts
  (`Program.cs`), not to `RedStar.Base`.

## Build, test, run

Solutions live in `src/`, not the repo root. Run `dotnet` commands from `src/`.

| Solution | Contains |
| --- | --- |
| `src/RedStar.slnx` | every project |
| `src/RedStar.Agent.slnx` | `RedStar.Agent` + its tests (folder `Agent`), `RedStar.Base` (folder `Base`) |

```
dotnet build RedStar.slnx
dotnet test RedStar.slnx
dotnet test RedStar.slnx --filter "FullyQualifiedName~ChatSessionTests"                          # one class
dotnet test RedStar.slnx --filter "FullyQualifiedName~SendAsync_MergesInstructions_IntoChatOptions" # one test
dotnet test RedStar.Agent.slnx                                                                    # agent only
dotnet test RedStar.Agent.slnx --filter "Category=Orchestration"                                  # one agent test group
dotnet run --project RedStar.Cli -- chat -p "hello"
dotnet run --project RedStar.Cli -- models
dotnet run --project RedStar.Agent -- -p "hello"
dotnet run --project RedStar.Agent -- ui                                                          # a run with its own web page
```

Repo-root scripts: `build.cmd` (CLI only), `build-agent.cmd` (agent only), `test.cmd` (all tests),
`test-agent.cmd [Category]` (the agent's tests, or one group of them).
VS Code tasks and launch configurations are in `.vscode/`.

Build output goes to `build/` (CLI) and `build/agent/` (agent), not `bin/`. The two apps use separate folders
because each copies its own `appsettings*.json` next to its executable.

A normal test run has 2 skipped tests: the live LM Studio MCP tests, which only run when
`REDSTAR_LMSTUDIO_LIVE_KEY` and `REDSTAR_LMSTUDIO_LIVE_MODEL` are set. The agent's `Claude` tests (8) use the real
`claude` CLI and a real Claude model (haiku, or `REDSTAR_CLAUDE_TEST_MODEL`): they run whenever `claude` is on
PATH, take a minute or two and spend a little of the logged-in account's usage, and are skipped when it isn't on PATH or
`REDSTAR_CLAUDE_TESTS=0`. They need `claude` to be logged in; a failure that says so is not a code problem.

### Running tests

Run the smallest set that can catch what a change might break, and widen it as the work firms up:

| When | Run |
| --- | --- |
| While iterating on a change | the affected group or class only: `test-agent.cmd <Category>` for the agent (groups in [its test guide](src/RedStar.UnitTest.Agent/AGENTS.md#test-categories)), a `--filter` on the class for Base and Cli |
| At a major step (a feature or fix complete in one project) | that project's whole suite, e.g. `test-agent.cmd` or `dotnet test RedStar.UnitTest.Cli` |
| Before every commit, and after a change in `RedStar.Base` or to shared packages | the whole solution: `dotnet test RedStar.slnx` (`test.cmd`) |

**Keep test output small.** Run tests with minimal verbosity (`--logger "console;verbosity=minimal"`;
`test-agent.cmd` already uses it), so a run prints only its summary and any failures. Agents shouldn't pull full
build or test logs into their context.

**If `testhost` crashes with "Access is denied"** (`Win32Exception (5)` in `ProcessHelper.SetExitCallback`), the
repo folder carries a Low integrity label, usually left by a sandboxing tool. Executables built under it run at Low
integrity and can't open their Medium-integrity parent. Check with `icacls <repo> | findstr Mandatory`, and reset
it with `icacls <repo> /setintegritylevel "(OI)(CI)M"`.

## Configuration and secrets

Both apps layer `appsettings.json` -> `appsettings.local.json` -> environment variables, and the CLI adds its
flags on top. Provider settings live under `RedStar:Agents:<Provider>:*` (env vars
`RedStar__Agents__<Provider>__*`) and both apps read the same keys.

- `appsettings.json` is the tracked template and lists every key with its default.
- `appsettings.local.json` holds real keys. **Every `*.local.json` is git-ignored, in `src/` and `build/`
  alike. Never force-add one.**
- A tracked reference for a local file is named `appsettings.local.sample.json` and must never contain a real key.
- When you add or rename a config key, update the template (`appsettings.json`), any sample file, and the README.
- Nothing that talks to an external service may log, print or tag an API key. The CLI's startup box and
  telemetry report only whether a key is configured.

## Meetings: the owner's rules

`redstar-agent meeting` is bound by the owner's non-negotiable rules: its output stays on this machine, it is read only,
it never interacts with the meeting, it serves only its owner, and it runs on Claude Code only. Read
[Meeting rules](src/RedStar.Agent/AGENTS.md#meeting-rules) before touching `src/RedStar.Agent/Meetings` or
`MeetingCommand`, and never change a rule without the owner's explicit decision.

## Conventions

- **Style** is enforced by `src/.editorconfig`: file-scoped namespaces, `using`s outside the namespace with
  `System` first and groups separated, namespaces matching folders, and `_camelCase` private fields. Match the
  surrounding code for anything the editorconfig leaves at `silent`. `src/format-code.ps1` runs CodeButler and `dotnet format`. Despite its extension it
  is a bash script, so run it from Git Bash.
- **Nullable is on everywhere.** The hosts' types are `internal` and exposed to their test projects via
  `InternalsVisibleTo` in `AssemblyInfo.cs`.
- **Rationale lives in XML doc remarks** next to the code it explains. When a change has a non-obvious reason,
  write it there; these `AGENTS.md` files summarize and point to them.
- **Explicit switches over registries.** Hosts pick a provider's factory, extractor and models client with an
  explicit branch on `AgentNames`. That's deliberate; add a branch for a new provider rather than inventing a
  plugin registry.
- **Scoped warning suppression.** Experimental APIs raise diagnostics: the OpenAI SDK's `ChatCompletionOptions.Patch`
  raises `SCME0001`, MAF's `A2AAgentOptions.AllowAgentCardHostsInsecureHttp` raises `MAAI001`. Suppress each with
  a `#pragma` around the call; never project-wide.
- **AG-UI packages.** The agent uses `AGUI.Abstractions` and `AGUI.Formatting` (stable 1.x) for its run UI, not
  MAF's prerelease `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore` (`Microsoft.Agents.AI.AGUI` is deprecated).
- **Framework versions move together.** MAF (`Microsoft.Agents.AI*` 1.29), `Microsoft.Extensions.AI` (11.1) and
  every `Microsoft.Extensions.*` package (11.0.x) are upgraded as one set, across all projects: MAF requires the
  11.x extensions, and a project left on 10.x fails the build with NU1605 (package downgrade). `RedStar.Base` pins
  `System.Text.Json` above the version MAF pulls in, which has a known vulnerability (NU1903); drop the pin only
  when MAF's own dependency is past it. The [`maf-upgrade` skill](.agents/skills/maf-upgrade/SKILL.md) walks
  through an upgrade and its `check-versions.ps1` checks the set.
- **Two HTTP paths.** Model listing uses hand-rolled `HttpClient` + `System.Text.Json` clients; chat goes
  through the provider SDKs. Keep that split (see `src/RedStar.Base/AGENTS.md`).
- **Typed HttpClients.** Each HTTP provider has a typed client wrapper (`<Provider>HttpClient`) registered with
  `AddHttpClient<T>()` in each host's `Program.cs`, never a string-named client.

## Working agreements

- Work on a branch and deliver through a pull request. Never push to `master`, never force-push, never skip
  hooks, and add new commits instead of amending pushed ones.
- Iterate on the affected test group, but don't commit until `dotnet test RedStar.slnx` is green (see
  [Running tests](#running-tests)). New behavior gets tests in the matching test project, and a new agent test
  class gets a category.
- **Keep these files current.** A change that moves, renames or adds something these files describe updates the
  relevant `AGENTS.md` in the same commit: the scoped file for project-local facts, this file for anything
  cross-project (layout, providers table, commands, conventions).

## Where to read next

| Working on | Read |
| --- | --- |
| providers, options, models clients, `ChatSession`, telemetry, persistence | [src/RedStar.Base/AGENTS.md](src/RedStar.Base/AGENTS.md) |
| the `redstar` CLI, its flags, rendering, DI | [src/RedStar.Cli/AGENTS.md](src/RedStar.Cli/AGENTS.md) |
| the tape agent | [src/RedStar.Agent/AGENTS.md](src/RedStar.Agent/AGENTS.md) |
| tests for Base / Cli / Agent | [src/RedStar.UnitTest/AGENTS.md](src/RedStar.UnitTest/AGENTS.md), [src/RedStar.UnitTest.Cli/AGENTS.md](src/RedStar.UnitTest.Cli/AGENTS.md), [src/RedStar.UnitTest.Agent/AGENTS.md](src/RedStar.UnitTest.Agent/AGENTS.md) |
| adding a provider end to end | [Adding a provider](src/RedStar.Base/AGENTS.md#adding-a-provider) in the Base file |
| upgrading MAF, `Microsoft.Extensions.*` or the A2A SDK | the [`maf-upgrade` skill](.agents/skills/maf-upgrade/SKILL.md) |

Background material, not instructions: `plans/` (design plans), `docs/reviews/` (past self-review reports) and
`docs/research/` (what was looked up for a feature, with a manifest of the pages).

## About these files

`AGENTS.md` is the canonical file at every level. Each directory that has one also has a `CLAUDE.md` whose only
content is `@AGENTS.md`, an import that makes Claude Code load the same text. Edit `AGENTS.md`, never the
`CLAUDE.md` shims. To add a scope (for example a new project), create `<dir>/AGENTS.md` and a `<dir>/CLAUDE.md`
containing `@AGENTS.md`, and add it to the table above.

### Skills

Repo skills are long, occasional procedures loaded on demand, unlike these always-loaded files. They live in
`.agents/skills/<name>/` (a `SKILL.md` with `name`/`description` front matter, plus any `scripts/`), the
tool-neutral location. Claude Code reads `.claude/skills/`, so each skill there is a **relative symlink** to its
`.agents` folder (`.claude/skills/<name>` -> `../../.agents/skills/<name>`). Edit the `.agents` copy only.

- On Windows, creating and checking out symlinks needs Developer Mode (or an elevated shell) and
  `git config core.symlinks true`; without them Git checks a link out as a small text file holding its target.
- To add a skill: create `.agents/skills/<name>/SKILL.md`, link it into `.claude/skills/`, and add a row to the
  table above if it covers an area.

Current skills: `maf-upgrade` (upgrade MAF and the packages that move with it, then re-verify the A2A behaviors).
