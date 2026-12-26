# AGENTS.md -- RedStar.UnitTest.Cli

Scoped guide for `src/RedStar.UnitTest.Cli`, the xUnit tests for **`RedStar.Cli`**. Read the root
[AGENTS.md](../../AGENTS.md) and [RedStar.Cli's guide](../RedStar.Cli/AGENTS.md) first.

## Scope

- References `RedStar.Base` and `RedStar.Cli`. It sees `RedStar.Cli`'s `internal` types through
  `InternalsVisibleTo("RedStar.UnitTest.Cli")` in `RedStar.Cli/AssemblyInfo.cs`.
- Put a test here only if it constructs a `RedStar.Cli` type, or needs a package only the CLI brings in.
  Anything that touches only `RedStar.Base` types belongs in `RedStar.UnitTest`. Otherwise `RedStar.UnitTest`
  gradually picks up a CLI dependency.
- The one deliberate exception is `GoogleAIHostedToolsBindingTests`. It tests `RedStarOptions` config binding,
  but needs `Microsoft.Extensions.Configuration.Binder`, which comes in through `RedStar.Cli`. Its doc comment
  says so.

## Not a clean environment

Referencing `RedStar.Cli` copies its `appsettings.json` and, on a dev machine, the git-ignored
`appsettings.local.json` (with real keys) into this project's build output. Tests here must therefore:

- Build `RedStarOptions` in code, or from in-memory config, and never through `RedStarOptionsFactory.Build`,
  which would read whatever is on the developer's disk.
- Assert override *precedence*, never absolute "no config present" defaults.
- Never make network calls. The real typed HttpClients are always replaced (see below).

## What's covered, and how

| Class | Covers |
| --- | --- |
| `ChatCommandHandlerTests` | `ChatCommandHandler.RunAsync`'s one-shot path: model-resolution outcomes (none loaded, configured but not loaded, ambiguous, implicit single, LM Studio JIT), per-provider default-model routing, the injected response extractor driving the `Searching` stage, `StageDuration` recorded once per stage occurrence, and the unterminated-code-fence Markdown fallback |
| `StageBoxTests` | `StageBox` rendering: the tokens/speed footer on first and "(cont'd)" boxes (a regression test) and when no usage arrived, and sequential searches kept in order |
| `AgentConfigurationResolverTests` | `ActiveAgentSettings` resolution: GoogleAI's enabled hosted tools, and IBM Bob's and Kilo's keys from config or their named environment variable (test-only variable names) |
| `GoogleAIHostedToolsBindingTests` | Case-insensitive `HostedTools` binding from JSON (a regression test) |

`RunAsync` is tested through its injection parameters, never through DI or Spectre:

- `agentFactory`: returns a `ChatClientAgent` over the `FakeChatClient` in `Fakes/`.
- `modelsClientFactory`: returns a `FakeModelsClient` with the `ModelInfo` list the test needs.
- `responseExtractor`: a `FakeAgentResponseExtractor` with delegates for tool status and search hits, so tests
  never depend on real Unsloth SSE JSON.
- Leave the HttpClient parameters null. The default lambdas that would use them are never evaluated once the
  factories are injected.
- Give test options an `ApiKey`, so the "no API key" warning isn't printed as a side effect.

`FakeChatClient` here is a deliberate copy of `RedStar.UnitTest/Fakes/FakeChatClient.cs`. Test projects must not
reference each other.

## Gotchas

- **Telemetry.** Metric assertions use a `MeterListener` filtered to `RedStarTelemetry.ServiceName` and the
  instrument name (`redstar.stage.duration`). Listeners are process-global and xUnit runs classes in parallel,
  so keep the filter tight. If two classes ever record the same instrument concurrently, put them in one xUnit
  collection.
- **Console output.** Tests run with redirected output, so `ChatEngine` takes its "no live console" path: boxes
  are written once instead of animated. Don't assert on cursor or animation behavior here.
- **Not covered:** the interactive REPL loop (`ReadUserMessageBoxed` reads `Console.ReadLine`), Ctrl+C
  handling, `Program.cs` DI wiring, and Marten. Each would need stdin redirection or a real host. Keep the
  handlers' logic testable through parameters instead.

## Running

From `src/`:

```
dotnet test RedStar.UnitTest.Cli/RedStar.UnitTest.Cli.csproj
dotnet test RedStar.slnx --filter "FullyQualifiedName~ChatCommandHandlerTests"
```
