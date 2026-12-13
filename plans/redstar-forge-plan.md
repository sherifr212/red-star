# Plan: RedStar.Forge, a next-generation AI coding agent harness

> **Mission.** Build the coding harness that supersedes Claude Code, OpenAI Codex and GitHub Copilot's agent
> mode. It should do what they do and be measurably better on the things they structurally can't or won't do:
> it is model-sovereign, every action is verifiable, it is replayable and auditable by construction, and it is
> owned end to end by its user.

## 1. Name and identity

**RedStar.Forge** (`redstar-forge`, `build/forge/RedStar.Forge.exe`). A forge turns raw material into working
parts under controlled heat. Forge turns a model's intent into real changes to a codebase, and the operator
decides when the heat is applied: what may be read, written or executed. The name fits RedStar's stellar theme
(stars forge elements) and gives a vocabulary for what comes next:

| Forge term | Meaning |
| --- | --- |
| **Smith** | the main agent loop (`ForgeLoop`) |
| **Crew** | sub-agents the smith delegates to (explore, implement, review) |
| **Blueprint** | a structured, reviewable plan the crew executes |
| **Tempering** | the verification loop: build, test, lint and review until green |
| **Ledger** | the append-only journal that records every event (today: `ForgeJournal`) |
| **Anvil** | the execution sandbox where commands run |

## 2. Where the incumbents are (snapshot, late 2026)

This is a working summary for positioning, not a spec of their products. Re-check it before quoting it
externally.

| Capability | Claude Code | Codex (CLI + cloud) | Copilot (agent mode / coding agent) |
| --- | --- | --- | --- |
| Agent loop with file/search/shell tools | yes | yes | yes |
| Permission modes / approvals | yes (modes, allow-lists, hooks) | yes (approval policies + OS sandbox) | IDE confirmations; cloud agent runs in Actions |
| Sub-agents / parallelism | yes | cloud tasks in parallel | cloud agent per issue |
| Project memory files | `CLAUDE.md` / `AGENTS.md` | `AGENTS.md` | instructions files |
| MCP | yes | yes | yes |
| **Model choice** | Anthropic models | OpenAI models | a curated multi-vendor list |
| **Local / offline models** | no | limited (OSS mode) | no |
| **Runtime and extensibility** | Node; hooks, plugins, SDK | Rust; config + MCP | closed; extensions via MCP |
| **Deterministic replay of a session** | transcripts, not replayable | logs | no |
| **Verification as a first-class contract** | by prompting and hooks | by prompting | by CI on the PR |
| **Cost/latency routing across models** | no | no | manual model picker |

**The gap we exploit:** every incumbent is tied to a vendor. Its loop, its tool formats and its economics are
tuned to one model family and one company's cloud. None treats *verification*, *replay* and *cross-model
routing* as core architecture. Forge is built on `RedStar.Base`, which already speaks GoogleAI, OpenRouter
(hundreds of models), Kilo, LM Studio (local) and Claude Code. That is our structural advantage.

## 3. The bets: how Forge supersedes them

1. **Model sovereignty and routing.** Any model, per role. A cheap fast model explores, a frontier model
   plans, a code-specialized model edits, a *different vendor's* model reviews, and a local model runs when
   offline or air-gapped. Routing policies weigh cost, latency and measured success rate per task type, and fall
   back on provider failure. *Nobody tied to one vendor will ship this.*
2. **Verification-native ("tempering").** A task is done when its *acceptance contract* holds: build green,
   the targeted tests pass, the new tests fail before the change and pass after it, lint is clean, and the diff
   stays in scope. The harness, not the model's self-report, decides "done". Reports carry evidence: commands,
   exit codes and the test delta.
3. **The ledger is the product.** Every event is appended (the journal today, the shared tape later). That
   enables **exact replay** against recorded model outputs, **forking** a session at any step to try another
   model or plan, **bisecting** a regression back to the step that caused it, and **evals for free**, since every
   real session can become a regression test for the harness.
4. **Blueprint-first for large work.** For multi-file tasks the smith produces a blueprint: goals, files,
   steps and acceptance checks. The operator can review and edit it, and the crew then executes it in parallel
   git worktrees, with conflicts resolved before merge. Plans are data, not chat.
5. **Semantic code intelligence.** Use real compilers and indexers (Roslyn for .NET, LSP for everything
   else, tree-sitter as a fallback) for symbol search, find-references, rename and diagnostics, rather than
   grep alone. Edits are validated against the semantic model before they are written.
6. **Trust by construction.** Risk-typed tools, a workspace jail, an OS sandbox for commands (the "anvil")
   with network off by default, secret scanning on every write and every tool output, and a signed ledger for
   audit. Operators get *provable* answers to "what did the agent do and why".
7. **Owned, embeddable and open.** A plain .NET library plus CLI, built on Microsoft.Extensions.AI and the
   Agent Framework, so the same harness runs in a terminal, in CI, in a service, or inside an IDE extension. No
   lock-in on telemetry, storage or hosting.
8. **Context engineering beyond compaction.** The tape/anchor/handoff model from `redstar-agent`: views are
   derived from an immutable record, phases hand off explicit state, and nothing is lost to summarization
   because summaries cite their sources.

## 4. Architecture (target)

```
                 ┌──────────────── Surfaces ───────────────┐
                 │  CLI/REPL │ headless JSON │ IDE │ service │
                 └──────────────────┬──────────────────────┘
                              ForgeSession
        ┌──────────────┬────────────┼─────────────┬──────────────┐
     Router        Smith loop     Crew (sub-agents)  Tempering     Ledger
  (model per role) (ForgeLoop)    in worktrees       (verify)      (journal → tape)
        │              │                                │
   RedStar.Base    Toolbox ── Policy (mode × risk, hooks) ── Anvil (sandbox)
   providers       files · search · shell · code-intel · MCP · git
```

Rules that carry over from the kernel and must not regress:

- **The harness owns the loop.** Tools are declarations; the loop decides, records and runs each call.
- **Every call gets a result,** even on cancellation.
- **Refusals are results, not exceptions.**
- **Hosts never reference each other;** shared code moves to `RedStar.Base`.

## 5. Roadmap

### Phase 1: Kernel ✅ (this change)

- [x] `src/RedStar.Forge` (.NET 10 console app), in its own solution `src/RedStar.Forge.slnx`, with output in
      `build/forge/`. No existing project or file was modified.
- [x] `WorkspaceRoot`: containment, with `..` and symlink escapes rejected.
- [x] Tools: `read_file`, `write_file`, `edit_file` (exact match, unique or `replace_all`), `list_dir`, `glob`,
      `grep`, `run_command` (timeout, process-tree kill, head+tail output cap).
- [x] `PermissionPolicy` (`ReadOnly` / `Ask` / `AcceptEdits` / `Auto`) and an approval gate with "always for
      this session".
- [x] `ForgeLoop`: streaming, multi-call steps, calls paired with results under cancellation, a step limit.
- [x] JSONL `ForgeJournal` (the seed of the ledger).
- [x] Project memory (`AGENTS.md`, else `CLAUDE.md`) loaded into the instructions.
- [x] REPL (`,mode`, `,clear`, `,quit`) and one-shot `-p`. Headless-safe stderr rendering.
- [x] 71 tests in `src/RedStar.UnitTest.Forge`.

### Phase 2: Precision editing and context (parity+)

- `multi_edit` (an atomic batch per file). Read-before-write tracking rejects edits to files that changed on disk
  since they were read.
- A unified diff for every write: in the approval prompt, the transcript and the ledger.
- Context budget: estimate the view size and compact through handoff anchors (port the tape semantics).
- `todo` tool: a model-maintained task list rendered live.
- Repo map: a file tree plus a symbol outline, injected compactly, with a `repo_map` tool for more.
- **Exit criterion:** complete a scripted 10-task suite (bug fixes and small features in sample repos) with no
  human edits.

### Phase 3: Tempering (the first differentiator)

- `Forge:Verify` contracts (`Build`, `Test`, `Lint`) are auto-detected from the repo (`*.slnx`/`*.csproj`,
  `package.json`, `pyproject.toml`, `Cargo.toml`, `go.mod`) and confirmed by the operator once.
- The harness runs the contract after edits. Failures are fed back with a capped repair budget, and the final
  report includes the evidence.
- Checkpoints: a snapshot before each turn's first write, `,undo`, and `,diff`.
- Pre- and post-tool hooks (JSON on stdin; can veto or annotate), plus built-in secret scanning.
- **Exit criterion:** on the suite, "reported done" equals "verified green" in 100% of runs.

### Phase 4: Model router and crew (the second differentiator)

- `Forge:Roles` (`Explore`, `Plan`, `Edit`, `Review`) each map to provider/model pairs with fallbacks.
- A `delegate` tool: child loops with narrowed tool sets, their own budgets and summary-only returns. They can
  run in parallel, with writers in separate git worktrees.
- Cross-vendor review: a second model reviews the diff against the blueprint before "done".
- Cost and latency accounting per step in the ledger. The router learns from recorded outcomes.
- An MCP client: mounted tools go through the same risk and policy model.
- **Exit criterion:** a mixed-model configuration beats the best single model on the suite in pass rate or in
  cost per pass.

### Phase 5: Ledger, replay and evals (the third differentiator)

- Promote the tape store and view assembler into `RedStar.Base`; the Forge journal becomes a tape.
- `redstar-forge replay <session>` re-runs against recorded model outputs (deterministic) or live models
  (counterfactual). `fork` starts a new session from any step.
- An eval runner: the suite plus sessions harvested from real use, with pass rate, cost and latency tracked
  over time.
- **Exit criterion:** any regression in the harness is caught by replaying the recorded sessions.

### Phase 6: Anvil and surfaces (production)

- The sandbox: container or OS-native isolation (bubblewrap, seatbelt, Windows job objects), network off by
  default, and an allow-list.
- Headless mode: JSON events on stdout, exit codes, and a GitHub Actions entry point that turns an issue into a
  PR.
- Semantic code intelligence: Roslyn workspace tools for .NET, then an LSP bridge.
- OpenTelemetry spans per step and tool (exporters live in the host).
- An embedding API (the `RedStar.Forge` core extracted to a library) for IDE and service hosts.

## 6. How we measure "supersedes"

- **Forge Bench** (internal): about 50 reproducible tasks across C#, TypeScript and Python repos, graded by
  hidden tests. Track pass@1, cost per pass, wall time and human interventions.
- **Public benchmarks:** SWE-bench Verified-style runs once Phase 4 lands, reported per model and per routing
  policy.
- **Trust metrics:** the share of sessions with zero policy violations, false "done" reports (target 0), and
  replay determinism.

## 7. Risks and decisions

- **Models without function calling** (some local LM Studio models) cannot drive Forge. A text-protocol
  fallback is a Phase 4 router concern.
- **Shell power.** `Ask` is the default and `Auto` prints a warning banner. Real isolation is Phase 6, and the
  workspace jail covers only the file tools. The docs say so plainly.
- **The command line is wider than `redstar-agent`'s.** Forge adds `--mode` and `--workspace`, because the
  permission level and the target directory are per-invocation safety decisions. Endpoints, keys and limits
  stay configuration-only.
- **Separate solution.** Forge lives in `src/RedStar.Forge.slnx` and is deliberately *not* added to
  `src/RedStar.slnx`, so the existing projects and solution stay untouched. Folding it into the main solution and
  the root `AGENTS.md` is a later, explicit decision.
- **Duplication over coupling.** `ProviderAgentBuilder`, `ToolArguments`, `TypeRegistrar` and the scripted
  test client are copied from `RedStar.Agent` and its tests, by the repo's rules. When the tape moves to Base
  (Phase 5), the duplicates move with it.
