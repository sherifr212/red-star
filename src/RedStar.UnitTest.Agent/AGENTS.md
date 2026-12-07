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
  system, except the read-only check of the tracked config files described below. No network.

## What's covered

| Class | Covers |
| --- | --- |
| `TapeTests` | JSONL store (monotonic ids that survive reopening, a torn final line skipped), `SeedAsync` refusing a non-empty tape, tape-name validation, correction as a new fact, handoff (anchor with state contract + hidden event), interrupted-call repair, fork/merge appending only the delta |
| `ViewAssemblerTests` | View rules: starting after the last anchor with the inherited-state note, the `Everything` origin, `context=false`, dropping a result orphaned by a mid-step handoff, call/result pairing with correction notes deferred, the leading user turn |
| `TapeAgentRunnerTests` | The loop: plain answers, tool calls recorded as call/result pairs and replayed, a `tape_handoff` mid-run changing the next step's view, the step limit, auto-compaction without deleting history, and `ParseCompaction`'s tolerance of fenced/raw summaries |
| `AgentOptionsFactoryTests` | Provider precedence (`--agent` > `TapeAgent:DefaultProvider` > GoogleAI), case-insensitive matching, unsupported values naming their source, `--model` landing on the chosen provider, config-only settings, and that the **tracked** `appsettings.json` and `appsettings.local.sample.json` parse and list every supported provider |
| `ProviderAgentBuilderTests` | Kilo routing through `ProviderAgentBuilder` against a fake gateway: model listing, rejecting a model that isn't listed, no `Authorization` header without a key, `DefaultProvider` routing |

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

## Running

From `src/`:

```
dotnet test RedStar.Agent.slnx
dotnet test RedStar.slnx --filter "FullyQualifiedName~RedStar.UnitTest.Agent"
```
