# AGENTS.md -- RedStar.Forge (`redstar-forge`)

Scoped guide for `src/RedStar.Forge`, RedStar's AI coding agent harness: a model works in a repository through
file, search and shell tools under a permission policy. Read the root [AGENTS.md](../../AGENTS.md) first.

- **Vision and roadmap:** [plans/redstar-forge-plan.md](../../plans/redstar-forge-plan.md).
- **Usage:** [README.md](README.md) in this folder.
- **Tests:** `src/RedStar.UnitTest.Forge`; see [its guide](../RedStar.UnitTest.Forge/AGENTS.md).

Forge has **its own solution, `src/RedStar.Forge.slnx`**, and is deliberately not in `src/RedStar.slnx`. Build
and test it with `dotnet build RedStar.Forge.slnx` / `dotnet test RedStar.Forge.slnx` from `src/`, or
`build-forge.cmd` / `test-forge.cmd` at the repo root. It depends only on `RedStar.Base`. It never references
`RedStar.Agent` or `RedStar.Cli`; the glue it shares with them (`ProviderAgentBuilder`, `ToolArguments`,
`TypeRegistrar`) is duplicated on purpose.

## Layout

| Folder (namespace `RedStar.Forge.*`) | Contents |
| --- | --- |
| `Workspace/` | `WorkspaceRoot`: path resolution, containment (`..` and symlink escapes), ignored directories |
| `Policy/` | `ToolRisk`, `PermissionMode`, `PermissionPolicy` (the mode x risk table), `IApprovalGate`, `FixedApprovalGate` |
| `Tools/` | `IForgeTool`, `ToolOutcome`, `ToolLimits`, `ForgeToolbox` (the explicit tool list), `FileTools` (`read_file`, `write_file`, `edit_file`), `SearchTools` (`list_dir`, `glob`, `grep`), `RunCommandTool` + `ShellSpec`, `ToolSchema`, `OutputLimiter`, `ToolArguments` |
| `Runtime/` | `ForgeLoop` (the harness loop), `ForgeInstructions`, `IForgeObserver`, `ProviderAgentBuilder` |
| `Journal/` | `IForgeJournal`, `JsonlJournal`, `InMemoryJournal`, `NullJournal`, `JournalKinds` |
| `Terminal/` | `ConsoleForgeObserver` (rendering), `ConsoleApprovalGate` |
| `Configuration/` | `ForgeOptions` (`Forge` section), `ForgeOptionsFactory` |
| `Commands/` | `ForgeCommand` (the only command, plus REPL commands), `ForgeSettings` |

## Invariants

- **The harness owns the loop.** Tools are offered as `AIFunctionFactory.CreateDeclaration` declarations, never as
  `AIFunction`s, and are never passed to the provider factories. Every `FunctionCallContent` comes back to
  `ForgeLoop`, which looks the tool up, decides, journals, runs and returns the result. A test asserts that no
  declaration is an `AIFunction`.
- **Every call gets a result.** Each `FunctionCallContent` in the conversation is followed by a
  `FunctionResultContent` with the same call id, even when the turn is cancelled mid-batch (the `finally` in
  `RunToolBatchAsync`). Providers reject histories with unanswered calls.
- **Refusals and tool failures are results, not exceptions.** Unknown tools, bad arguments, workspace escapes,
  policy denials and non-zero exit codes all become error outcomes the model can read. Only cancellation
  propagates.
- **Policy is one table.** `PermissionPolicy.Decide(mode, risk)`: reads always run; `ReadOnly` denies the rest;
  `Ask` asks for writes and commands; `AcceptEdits` asks only for commands; `Auto` asks for nothing. "Always
  for this session" answers live in the loop and are cleared by `Reset` (`,clear`).
- **The workspace jail covers file tools only.** Every file tool goes through `WorkspaceRoot.Resolve`.
  `run_command` can do anything the user can, which is why it is `Execute` risk. Never describe the jail as a
  sandbox.
- **Bounded output.** Every tool result passes through `OutputLimiter` (head + tail). Search skips binaries, files
  over 2 MB and `WorkspaceRoot.IgnoredDirectories`. Commands have a timeout and are killed as a process tree.
- **The journal is a record, not context.** It is append-only and is never read back into the model's
  messages. The loop's in-memory conversation is the context, and every model call runs with `session: null`.

## Command line vs configuration

`ForgeSettings`: `--agent`, `-m|--model`, `--mode`, `-C|--workspace`, `-p|--prompt`. The permission mode and
workspace are flags (as well as config keys) because they are per-invocation safety decisions. Endpoints, keys
and limits stay configuration-only; don't add flags for them.

`ForgeOptionsFactory.Build` layers `appsettings.json` → `appsettings.local.json` → env vars → flags. Precedence
is the flag, then the `Forge:*` key, then the default (GoogleAI / `Ask` / current directory). `RedStar:Agent`
is ignored. Unsupported values are `ArgumentException`s that name their source.

`ForgeOptions` keys: `DefaultProvider`, `Workspace`, `PermissionMode`, `MaxStepsPerRun` (40),
`CommandTimeoutSeconds` (120), `MaxToolOutputChars` (16000), `MaxReadLines` (400), `Shell`, `Journal`,
`JournalDirectory` (default `%LOCALAPPDATA%/RedStar/forge/journal`), `SystemPrompt`, `ShowReasoning`. **A new
key goes in `ForgeOptions`, `appsettings.json` and `appsettings.local.sample.json`**. A test fails until all
three agree.

## Output

The report goes to **stdout**. Reasoning, tool markers (`●` call, `⎿` result, `✗` refused), approval prompts and
errors go to **stderr**. When stderr is redirected, `ConsoleForgeObserver` pins the console width to 160 so
Spectre doesn't collapse lines to `…`. `ConsoleApprovalGate` denies when stdin is redirected, because there is
no one to ask.

## Adding a tool

1. Implement `IForgeTool` (name, `ToolRisk`, declaration via `ToolSchema.Object`, `Summarize`, `InvokeAsync`).
   Resolve every path through `WorkspaceRoot`, cap output with `OutputLimiter`, and return expected failures
   as `ToolOutcome.Error`.
2. Add it to `ForgeToolbox.CreateDefault` (an explicit list; no registry).
3. Mention it in `ForgeInstructions` rules if the model needs guidance, and in the README's tool table.
4. Add tests in `ToolTests`, and update `Toolbox_DeclaresEveryTool_WithUniqueNames`.

## Adding a provider

Same steps as [RedStar.Agent's](../RedStar.Agent/AGENTS.md#adding-a-provider), applied to this project's
`ForgeOptionsFactory.SupportedAgents`, `ProviderAgentBuilder`, `Program.cs`, `ForgeSettings` and both tracked
config files.
