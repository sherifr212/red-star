# AGENTS.md -- RedStar.UnitTest.Forge

xUnit tests for **`RedStar.Forge`**. Read the root [AGENTS.md](../../AGENTS.md) and
[RedStar.Forge's guide](../RedStar.Forge/AGENTS.md) first; these tests are the executable form of its invariants.

## Scope

- References `RedStar.Base` and `RedStar.Forge` only. It sees Forge's `internal` types through
  `InternalsVisibleTo("RedStar.UnitTest.Forge")`. It is in `src/RedStar.Forge.slnx` only.
- **Unlike the other test projects, these tests touch the file system and spawn processes:** the tools exist to
  do exactly that. Every test works in its own `Fakes/TempWorkspace` (a fresh directory under the system temp
  folder, deleted on dispose) and never writes anywhere else. There is no network.
- Theory data uses strings for Forge's enums: xUnit theory methods are public and the enums are internal.

## What's covered

| Class | Covers |
| --- | --- |
| `WorkspaceRootTests` | relative resolution, `..`/absolute/sibling-prefix escapes, symlinks pointing outside, ignored segments |
| `PermissionPolicyTests` | the whole mode x risk table, mode parsing |
| `ToolTests` | each tool's happy path and failure outcomes; `run_command` exit codes and timeout kill; output limiting; the toolbox list |
| `ForgeLoopTests` | declarations only, read tools never ask, denied writes leave files untouched, `ReadOnly` never asks, session approvals and `Reset`, unknown tools/bad paths as results, the step limit, call/result pairing under cancellation, the journal event sequence, JSONL lines |
| `ForgeOptionsFactoryTests` | precedence (flag > `Forge:*` > default), unsupported values naming their source, `--model` routing, `RedStar:Agent` ignored, tracked config files listing every provider and every `ForgeOptions` key, instructions with project memory |

## Fakes

- `Fakes/ScriptedChatClient`: a copy of the agent tests' fake (test projects never share code). Each model
  call gets the next scripted response; `Calls` and `Options` record what was sent. Wrap it with
  `client.AsAIAgent(...)`.
- `Fakes/TempWorkspace`: `Write`/`Read` helpers and a `WorkspaceRoot`.
- `FixedApprovalGate` (in Forge itself) records `Requests`. Create a new instance per test rather than using the
  shared static instances when you assert on `Requests`.

## Running

From `src/`: `dotnet test RedStar.Forge.slnx`, or `test-forge.cmd` at the repo root.
