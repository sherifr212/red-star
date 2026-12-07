# Plan: Align RedStar with current Microsoft Agent Framework (MAF) usage

## Context

RedStar is on `Microsoft.Agents.AI` 1.16.0 (latest: 1.22.0). Comparing the local docs
(`D:\repo\ms_docs\azure-ai-docs\agent-framework`) sample-by-sample against RedStar (A2A and Foundry ignored, per the
user) shows the **method/type names are unchanged, but RedStar's *usage idioms* differ from every sample**,
most of all around streaming. A scratch-copy experiment (repo untouched) also showed the bump itself has one
runtime regression from a transitive OpenAI SDK change.

### Sample idiom vs. RedStar

| Concern | Docs samples (C#) | RedStar today |
|---|---|---|
| Streaming call | `agent.RunStreamingAsync(input, session)` in a plain `await foreach`; `Console.Write(update)` (`get-started/harness.md`, `your-first-agent.md`, `running-agents.md`) | `_agent.RunStreamingAsync(userText, _session, options: null, ct)` inside `ChatSession.SendAsync`, which re-exposes it through **two callbacks** (`onTextChunk`, `onUpdate`) |
| Getting the text | `update.Text` / `await updates.ToAgentResponseAsync()` → `AgentResponse.Text` (`structured-outputs.md`) | Hand-rolled `StringBuilder` accumulating `update.Text` (`ChatSession.cs:61-71`) |
| Reading non-text output | Switch over typed `update.Contents` (`FunctionCallContent`, `FunctionResultContent`, `TextReasoningContent`) (`ag-ui/backend-tool-rendering.md`, `as-agents.md`) | Typed switch for reasoning/usage, **plus** an `IAgentResponseExtractor` seam that unwraps `AgentResponseUpdate.RawRepresentation` → `ChatResponseUpdate.RawRepresentation` → OpenAI `StreamingChatCompletionUpdate`, re-serializes to JSON and parses it (4 implementations + fakes) |
| Reading history | `agent.GetService<InMemoryChatHistoryProvider>()?.GetMessages(session)` (`conversations/storage.md`) | static `AgentSessionExtensions.TryGetInMemoryChatHistory(...)` (works, not shown in any sample) |
| Agent identity | `Name = ...` on `ChatClientAgentOptions` | never set (so `DbAIContextProvider` stores `AgentIdName = null`) |
| Function calling | `ChatClientAgent` auto-wraps `FunctionInvokingChatClient` (`agent-pipeline.md`) | `GoogleAIAgentFactory` also wraps it manually (`:90-93`) |
| Observability | `agent.AsBuilder().UseOpenTelemetry(...)` (`agents/observability.md`) | none at agent level (only RedStar's own spans) |
| Agent construction, session creation | `chatClient.AsAIAgent(new ChatClientAgentOptions{ChatOptions{Instructions,Tools}})`, `CreateSessionAsync()` once | **already the same** |

### Upgrade experiment results (scratch copy, 1.16.0 → 1.22.0)
- Whole solution compiles with 0 errors / 0 warnings (nothing is `[Obsolete]`).
- `Microsoft.Extensions.Logging.Abstractions` must go 10.0.10 → 10.0.12 (new floor).
- 1.22.0 needs OpenAI SDK ≥ 2.13.0 (pinning back = NU1605). In 2.13.0, `ChatCompletionOptions.Patch.Set("$.stream_options…")`
  throws `NullReferenceException` (probe: `enable_tools`/`enabled_tools` and other unmodeled top-level paths are fine).
  11 new test failures, all from `UnslothAgentFactory`/`LMStudioAgentFactory.CreateChatOptions`.
- That patch is now redundant: M.E.AI.OpenAI 10.10 + OpenAI 2.13 already sends `"stream_options":{"include_usage":true}`
  on **streaming** requests (captured from the real body; non-streaming `RunAsync` does not, which is why the LM Studio wire test must switch to streaming).
- Pre-existing (on 1.16.0 too): 7 `GoogleAIAgentFactoryTests` fail because `GoogleAIAgentFactory.Create` does
  `ThrowIfNull(documentStore)` though the parameter is `IDocumentStore? = null`. The user chose to fix these here.

## Steps
Work on a branch; deliver as branch + commit(s) + PR. Phases 1-3 are independent of the riskier Phase 4.

### Phase 1 — Upgrade + regression fix
1. `src/RedStar.Base/RedStar.Base.csproj` (only file pinning framework packages): `Microsoft.Agents.AI` and
   `.OpenAI` → 1.22.0; `Microsoft.Extensions.AI` and `.OpenAI` → 10.10.0; `Logging.Abstractions` → 10.0.12; `Google.GenAI` → 1.21.1. No direct `OpenAI` pin.
2. `Agents/Unsloth/UnslothAgentFactory.cs` `CreateChatOptions`: delete the `Patch.Set("$.stream_options.include_usage")` line
   (keep the `enable_tools`/`enabled_tools` patches). `Agents/LMStudio/LMStudioAgentFactory.cs`: that method only held the
   removed patch, so delete it, the `RawRepresentationFactory` and the `#pragma SCME0001`; build `new ChatOptions { Instructions = … }` inline.
3. Tests (`src/RedStar.UnitTest`): LM Studio wire test → `RunStreamingAsync` (keeps its `stream_options` assertion); the two
   Unsloth `CreateChatOptions_*` tests assert stream usage on the streaming wire body, tool fields on the raw JSON as before;
   add a regression test per OpenAI-compatible agent: "streaming request carries `stream_options.include_usage`".
4. `GoogleAIAgentFactory.Create`: drop `ThrowIfNull(documentStore)`; attach `DbAIContextProvider` only when a store is passed; add a test for that. The 7 existing failures then pass and cover the Google.GenAI bump.

### Phase 2 — Streaming rewritten to the sample idiom (`ChatSession` + `ChatEngine`)
1. `RedStar.Base/ChatSession.cs`: replace callback-based `SendAsync` with
   `IAsyncEnumerable<AgentResponseUpdate> StreamAsync(string userText, [EnumeratorCancellation] CancellationToken ct)` whose body is
   `_session ??= await _agent.CreateSessionAsync(ct); await foreach (var u in _agent.RunStreamingAsync(userText, _session, cancellationToken: ct)) yield return u;`
   No `options: null`, no `StringBuilder`, no callbacks. Existing telemetry (activity, `RequestCount`/`RequestDuration`, completed/failed logs)
   is kept: C# forbids `yield` inside `try/catch`, so drive the enumerator manually (`MoveNextAsync` inside try/catch, `yield` outside) and count response chars as updates pass.
2. Keep `Task<string> SendAsync(string userText, CancellationToken ct = default)` as a thin convenience:
   `(await StreamAsync(userText, ct).ToAgentResponseAsync()).Text` — used by the one-shot path and tests. (Confirm `ToAgentResponseAsync` in 1.22.0 as the docs show.)
3. `Messages` → `_agent.GetService<InMemoryChatHistoryProvider>()?.GetMessages(_session) ?? []` (`GetMessages(AgentSession)` confirmed present, non-obsolete).
4. `RedStar.Cli/ChatEngine.cs` `ProduceStageEventsAsync`: replace the `onTextChunk`/`onUpdate` closures and shared `lastStage` mutation with
   `await foreach (var update in session.StreamAsync(...))` + one `switch` over `update.Contents`
   (`TextContent`→Generating, `TextReasoningContent`→Reasoning, `UsageContent`→tokens; tool status/search in Phase 4). The `Channel<StageEvent>` +
   `RenderStageBoxesAsync` stay — they exist for Spectre `Live` + footer-tick concurrency (see CLAUDE.md gotcha), not because of the API.
5. Update `ChatSessionTests`/`ChatCommandHandlerTests` to the new shape (they assert via `FakeChatClient.LastMessages/LastOptions` and `session.Messages`, which stay valid).

### Phase 3 — Small doc-aligned fixes
- Set `Name`/`Description` (from `AgentNames.*`) on every factory's `ChatClientAgentOptions`; extend the `IsType<ChatClientAgent>` tests to assert `Name`.
- Remove `GoogleAIAgentFactory`'s manual `UseFunctionInvocation()` **only after** a test shows `agent.GetService<FunctionInvokingChatClient>()` is present without it.
- Agent-level OTel: in `ChatCommandHandler.RunAsync` after the factory call, `agent.AsBuilder().UseOpenTelemetry(sourceName, c => c.EnableSensitiveData = false).Build()` when `Otel.Enabled`, plus `AddSource(...)` in `TelemetryBootstrapper.Configure`.
- `DbAIContextProvider` stays on `InvokingCoreAsync`/`InvokedCoreAsync` (documented advanced overrides); the simple overrides' input filters could change what gets captured, which commits `a41a74a`/`6a1006b` tuned deliberately.

### Phase 4 — Retire the `RawRepresentation` extractor seam (gated by a spike)
Goal: make the console read tool activity from typed `update.Contents`, like the samples, instead of `IAgentResponseExtractor`.
- Add two small `AIContent` subclasses in `RedStar.Base` (docs: providers "can also add their own types"): `ToolStatusContent(string Label)` and `WebSearchResultsContent(IReadOnlyList<WebSearchResult>)`.
- Unsloth: a `DelegatingChatClient` (wrapped around the OpenAI-backed `IChatClient` before `AsAIAgent`) reuses the existing JSON parsing from `UnslothAgentResponseExtractor` and appends those contents to each streamed `ChatResponseUpdate`. Claude Code: `ClaudeCodeChatClient` emits `ToolStatusContent` directly instead of stashing raw JSON in `RawRepresentation`. LM Studio/GoogleAI have nothing to add.
- `ChatEngine`'s content switch gains the two cases; delete `IAgentResponseExtractor`, its four implementations, `FakeAgentResponseExtractor`, and `ChatCommandHandler`'s extractor selection; port the extractor tests to decorator/parser tests.
- **Spike gate (do first, before deleting anything):** prove a turn containing these custom contents in history does not change the *second* turn's outgoing request body for Unsloth/Claude Code (OpenAI adapter should ignore unknown `AIContent`). If it does, keep `IAgentResponseExtractor` and stop after Phase 3. This design is my inference from the docs, not a documented pattern.

### Documentation
Update `CLAUDE.md` (Patch section, LM Studio section, ChatSession/streaming description, GoogleAI `documentStore`, agent-level OTel, and — if Phase 4 lands — replace the "Agent response extraction" section) and check `README.md` for stale statements.

## Not in scope
A2A, Foundry/`AIProjectClient`, `HarnessAgent`, workflows, skills, compaction, hosting; reimplementing Claude Code as a custom `AIAgent`; `RedStar.Controller`/`RedStar.WebApp` (no framework usage).

## Critical files
`src/RedStar.Base/{RedStar.Base.csproj, ChatSession.cs, IAgentResponseExtractor.cs}`, `Agents/{Unsloth,LMStudio,GoogleAI,ClaudeCode}/*Factory.cs`, both extractors,
`ClaudeCodeChatClient.cs`, `src/RedStar.Cli/{ChatEngine.cs, ChatCommandHandler.cs, Telemetry/TelemetryBootstrapper.cs}`, `src/RedStar.UnitTest*/`, `CLAUDE.md`.

## Verification
1. `cd src && dotnet build RedStar.slnx` → 0 errors/warnings.
2. `dotnet test RedStar.slnx` → all green. Baseline: `RedStar.UnitTest` 212 pass / 7 fail (GoogleAI), `RedStar.UnitTest.Cli` 21 pass.
3. New tests: streaming wire body has `stream_options.include_usage` (LM Studio, Unsloth); Unsloth tool fields intact; `StreamAsync` yields updates in order and records telemetry on failure; Phase 4 second-turn request-body spike.
4. Live smoke test against the LM Studio dev server (endpoint/token from the `project_lmstudio_server` memory): `dotnet run --project RedStar.Cli -- chat --agent LMStudio -p "hello"`, then an interactive multi-turn session confirming boxes, reasoning, token footer and Copy links still render.
5. If Phase 3's OTel wrapper lands: Aspire dashboard shows agent spans in the run's trace with no prompt text.
