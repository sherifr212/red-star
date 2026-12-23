# AGENTS.md -- RedStar.UnitTest

Scoped guide for `src/RedStar.UnitTest`, the xUnit tests for **`RedStar.Base`**. Read the root
[AGENTS.md](../../AGENTS.md) and [RedStar.Base's guide](../RedStar.Base/AGENTS.md) first: these tests encode
that project's invariants.

## Scope

- References `RedStar.Base` only. **Never add a reference to `RedStar.Cli` or `RedStar.Agent`.** A test that
  needs a host type belongs in that host's test project.
- It used to reference `RedStar.Cli`. Dropping that reference also stopped the dev machine's
  `appsettings.local.json` (which holds real keys) from being copied in, so this project runs in a clean
  environment. Keep it that way.
- Everything is offline and deterministic. No test touches the network, a real model, Postgres, the `claude`
  CLI, or the user's `~/.lmstudio/mcp.json`. The only exception is the opt-in live tests below.

## Layout

There is one test class per Base type or provider, named `<Subject>Tests`:

- **Core:** `ChatSessionTests`, `RedStarOptionsTests`, `ModelSelectorTests`, `ModelsClientTests`,
  `ConditionalAuthHandlerTests`, `AgentPersistenceTests`.
- **Per provider:**
  - Unsloth: `UnslothAgentFactoryTests`, `UnslothAgentResponseExtractorTests`.
  - LM Studio: `LMStudioAgentFactoryTests`, `LMStudioModelsClientTests`, `LMStudioAgentResponseExtractorTests`,
    `LMStudioNativeChatClientTests`, `LMStudioStreamEventTests`, `LMStudioMcpPluginSourceTests`,
    `LMStudioMcpLiveTests`.
  - GoogleAI: `GoogleAIAgentFactoryTests`, `GoogleAIModelsClientTests`, `GoogleAIHostedToolsTests`,
    `GoogleAIAgentResponseExtractorTests`, `GoogleAIThoughtSignaturePreservationTests`.
  - OpenRouter, Kilo and IBM Bob: `OpenRouterTests`, `KiloTests`, `IBMBobTests`, one file each covering options, factory, headers on
    the wire, and models client.
  - ClaudeCode: `ClaudeCodeStreamJsonParserTests`, `ClaudeCodeAgentResponseExtractorTests`, `ClaudeCodeModelChatClientTests`.

A new provider gets a `<Provider>Tests.cs`, or several files once it grows. Mirror `KiloTests`:

- `ApplyOverrides` routes only to its section, and other agents' overrides leave it untouched.
- Option defaults.
- Factory behavior with and without a key.
- Auth and custom headers, asserted **on the wire** through a capturing `HttpMessageHandler`.
- Models client parsing and auth.
- The response extractor.

## Fakes (`Fakes/`, namespace `RedStar.UnitTest.Fakes`)

| Fake | Use |
| --- | --- |
| `FakeChatClient` | A plain `IChatClient` that streams fixed chunks or a custom stream, or throws. It records `LastMessages`/`LastOptions`. Wrap it in a real `ChatClientAgent` to test `ChatSession` and factories end to end. |
| `FakeHttpMessageHandler` | One fixed status and JSON response; records `LastRequest`. For models clients. |
| `ScriptedSseHandler` | Replays one queued SSE body or error per request and captures URI, auth and JSON body. For `LMStudioNativeChatClient`. |
| `ActivityCapture` | Captures only the RedStar activities started by the current test (an ambient root activity plus a trace-filtered listener). For telemetry tag assertions. |
| `InMemoryDocumentStore` | A `DispatchProxy` stand-in for Marten's `IDocumentStore` that records inserted documents on `SaveChangesAsync`. Any member `DbAIContextProvider` doesn't use throws `NotSupportedException`, so a test can't pass against an unmodeled call. |

`FakeChatClient` is **duplicated on purpose** in `RedStar.UnitTest.Cli/Fakes/`, because neither test project may
reference the other. If you change its behavior here, consider whether the copy needs it too.

Some test classes keep a small private `CapturingHandler` (see `OpenRouterTests`, `KiloTests`). That's fine for
one file; promote it to `Fakes/` once a second class needs it.

## Patterns and gotchas

- **Assert on the wire, not on configuration objects.** Auth, provider headers and the request URL are proven
  by capturing the `HttpRequestMessage` the SDK actually sends. For no-auth providers, chain
  `new ConditionalAuthHandler { InnerHandler = capture }` so the placeholder stripping is tested too.
- **Non-streaming fakes work.** `agent.RunAsync("hi")` against a capturing handler that returns a minimal
  `chat.completion` JSON is enough to exercise an OpenAI-SDK factory.
- **Telemetry assertions** use `Fakes/ActivityCapture` (see `ModelsClientTests`). Listeners are process-global and
  test classes run in parallel, so a plain listener also sees other tests' activities; `ActivityCapture` keeps only
  activities in its own ambient trace. A bare `ActivityListener` that keeps "the last stopped activity" is flaky.
- **Inference logging.** Pass `documentStore: null` (no logging) unless the test is about persistence. In that
  case use `InMemoryDocumentStore`.
- **ClaudeCode tests run against captured stream-json fixture lines.** The parser is pure; no process is
  spawned. When the CLI's format changes, capture new lines from a real run.
- **Live tests.** `LMStudioMcpLiveTests` are skipped unless `REDSTAR_LMSTUDIO_LIVE_KEY` and
  `REDSTAR_LMSTUDIO_LIVE_MODEL` are set (`REDSTAR_LMSTUDIO_LIVE_URL` defaults to `http://127.0.0.1:1234/v1`).
  These are the 2 skipped tests in a normal run. Any new live test must follow the same opt-in pattern.
- **Regression tests name the bug.** Several tests exist because of a real bug, for example
  `ApplyOverrides_PreservesEnabledTools_WhichHasNoCliOverride` and the hosted-tools casing tests. Their doc
  comments explain it. Don't delete or loosen one without reading why it exists.

## Running

From `src/`:

```
dotnet test RedStar.UnitTest/RedStar.UnitTest.csproj
dotnet test RedStar.slnx --filter "FullyQualifiedName~RedStar.UnitTest.KiloTests"
```
