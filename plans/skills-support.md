# Plan: agent-agnostic Skills support (folder of `SKILL.md` skills) for RedStar

## Context

RedStar's CLI drives four agents (Unsloth, LMStudio, GoogleAI, ClaudeCode) through `AIAgent`. Users want
to drop Agent Skills (`<skills>/<name>/SKILL.md`, plus optional `scripts/` and `references/`) into a folder
and have whichever agent is running see and use them, without per-agent or per-model code, and with a
Base-level extension point.

Findings that shape the design:

- `Microsoft.Agents.AI` **1.16.0 (already referenced)** ships a complete, non-experimental implementation:
  `AgentSkillsProvider : AIContextProvider` plus `AgentSkillsProviderBuilder`, `AgentFileSkillsSource`,
  `AgentSkillsSource` (custom sources), and the `AgentFileSkillScriptRunner` delegate. It advertises skills in
  the system prompt and adds the `load_skill`, `read_skill_resource` and `run_skill_script` tools. It plugs
  into `ChatClientAgentOptions.AIContextProviders`, the slot `GoogleAIAgentFactory.cs:98` already uses for
  `DbAIContextProvider`. **No package upgrade and no `ChatSession` change is needed.**
- **Approval is on by default** for all three skill tools (`Disable*Approval = false`). The CLI has no
  approval UI and `ChatEngine` never handles `ToolApprovalRequestContent`, so approval must be disabled.
- **Scripts need a runner we write** (`AgentFileSkillScriptRunner`); the framework only has a demo sample.
- **ClaudeCode cannot use the provider**: `ClaudeCodeChatClient` ignores `ChatOptions.Tools`. It needs its
  own path via the `claude` CLI's native skills (see step 6).

## Decisions (from you)

- **Default-on**, default folder = `skills/` beside the RedStar binary (`AppContext.BaseDirectory`).
- **Scripts run, ungated** (no prompt, no opt-in setting). Only a wall-clock timeout and an output cap
  apply, as robustness limits rather than a security gate. Kill switch: `Skills:Enabled=false` / `--no-skills`.
- **ClaudeCode**: skills go through Claude Code's native mechanism, and the CLI shows a startup disclaimer
  saying so. The three Base-provider agents get no disclaimer.
- Split of responsibility: **Base stays location-agnostic** (takes resolved absolute paths). The **CLI**
  discovers the folder beside the binary. This matches `RedStarOptions`/factory layering in CLAUDE.md.

## Design

### 1. Options (`RedStar.Base/RedStarOptions.cs`)
Add top-level `public SkillsOptions Skills { get; set; } = new();` next to `Otel` (agent-agnostic, config/env
section `RedStar:Skills`, env `RedStar__Skills__*`). New `sealed class SkillsOptions` at the bottom of the
file, following `OtelOptions`:
- `bool Enabled = true`
- `List<string> Paths = []` - extra skill folders, *added to* the default folder (first-wins dedup by skill
  name is handled by the framework). Relative config paths resolve against the binary directory.
- `int ScriptTimeoutSeconds = 60`

`ApplyOverrides` gains a `SkillsOverrides? skills` parameter (record with `HasAny`, same pattern as
`GoogleAIOverrides`): `Enabled` (from `--no-skills`) and `Paths` (from `--skills-path`, replaces
`Skills.Paths`, consistent with `ClaudeCodeOverrides.AllowedTools`). `MemberwiseClone` already carries
`Skills` through when there is no override, and a regression test will pin that (cf.
`ApplyOverrides_PreservesEnabledTools_WhichHasNoCliOverride`).

### 2. Base skills runtime (new `RedStar.Base/Skills/`, namespace `RedStar.Base.Skills`)
- **`SkillsRuntimeFactory.Create(IEnumerable<string> resolvedPaths, SkillsOptions options, ILoggerFactory? loggerFactory = null, IEnumerable<AgentSkillsSource>? extraSources = null, Action<AgentSkillsProviderBuilder>? configure = null)`**
  returns `SkillsRuntime?` (`IDisposable`; null when disabled or nothing found). It filters to existing
  directories (missing ones are reported, not fatal) and builds via `AgentSkillsProviderBuilder`:
  `.UseFileSkills(existing, fileOptions, runner)`, each `extraSources` via `.UseSource(...)`,
  `.UseOptions(o => DisableLoadSkillApproval = DisableReadSkillResourceApproval = DisableRunSkillScriptApproval = true)`,
  `.UseFileScriptRunner(new SubprocessSkillScriptRunner(options.ScriptTimeoutSeconds))`,
  `.UseLoggerFactory(RedStarTelemetry.LoggerFactory)`, then `configure?.Invoke(builder)`.
  **`extraSources` and `configure` are the "extend from Base" hooks**: a host (WebApp, Controller, tests) can
  add inline/class skills or custom `AgentSkillsSource`s without touching the CLI.
- **`SkillsRuntime`** exposes `AIContextProvider Provider`, `IReadOnlyList<SkillSummary> Skills` (name,
  description, folder, whether it has scripts), and `IReadOnlyList<string> MissingPaths`, for the startup box.
  Discovery for the summary reuses the same caching source the provider uses, so the folder is scanned once.
  (Verify in code that `AgentSkillsSourceContext` accepts a null agent; otherwise fall back to a
  `*/SKILL.md` directory scan for names.)
- **`SubprocessSkillScriptRunner`** implements `AgentFileSkillScriptRunner`
  (`(AgentFileSkill, AgentFileSkillScript, JsonElement? args, IServiceProvider?, CancellationToken) -> Task<object?>`).
  Extension -> interpreter table (`.py` python/python3/py, `.js` node, `.sh` bash, `.ps1` pwsh then
  powershell, `.cs` `dotnet`), overridable via ctor for tests. Arguments come from the JSON string array;
  uses `ProcessStartInfo.ArgumentList` (no shell), working dir = skill folder, captures stdout+stderr,
  truncates output at a fixed cap, kills the process tree on timeout or cancellation, and returns text
  including the exit code. An unknown extension or missing interpreter returns a clear error string to the
  model instead of throwing.
- **`SkillToolStatusExtractor : IAgentResponseExtractor`** (a decorator in Base): delegates to the inner
  extractor, and additionally maps `FunctionCallContent` for the three skill tool names (constants on
  `AgentSkillsProvider`) to a `TryGetToolStatus` label such as "Skill: <name>". This gives the boxed UI
  visibility with no `ProduceStageEventsAsync` changes (it only ever calls the interface).

### 3. Attach to the three provider-based agent factories
Add a trailing optional `AIContextProvider? skillsProvider = null` to `UnslothAgentFactory.Create`,
`LMStudioAgentFactory.Create` and `GoogleAIAgentFactory.Create`, set into `ChatClientAgentOptions.AIContextProviders`.
In GoogleAI, put it **before** `DbAIContextProvider` so the DB observer records the merged instructions/tools
(verify the framework runs providers in list order). Existing positional args are untouched, so current
tests and call sites still compile.

Verification item (do first, as a test): confirm `ChatClientAgent` auto-inserts function invocation for
Unsloth/LMStudio (no explicit `.UseFunctionInvocation()` there; `UseProvidedChatClientAsIs` is unset) and for
GoogleAI, whose explicit wrap only happens when its `tools` list is non-empty. If any agent does not loop on
`load_skill`, add the `.AsBuilder().UseFunctionInvocation().Build()` wrap there.

### 4. CLI wiring
- **`Infrastructure/SkillsPathResolver.cs`** (new): effective folders = `<AppContext.BaseDirectory>/skills`
  + `Skills.Paths` (relative -> binary dir) . Flag paths are made absolute against the current directory in
  `ChatCommand` before they reach options. Also reports which configured (non-default) paths are missing so
  the startup box can warn only about those.
- **`Commands/ChatSettings.cs`**: `--skills-path` (repeatable) and `--no-skills`; follow the existing
  array-option style used for the ClaudeCode tool lists. **`ChatCommand`** builds `SkillsOverrides` and passes
  it through **`RedStarOptionsFactory.Build`** -> `ApplyOverrides`.
- **`ChatCommandHandler.RunAsync`**: before the `agentFactory ??=` switch (`ChatCommandHandler.cs:91-100`)
  build the runtime once, via a new optional trailing `skillsFactory` delegate (same inject-for-tests pattern
  as `agentFactory`/`modelsClientFactory`), defaulting to `SkillsRuntimeFactory.Create`. Pass
  `runtime?.Provider` into the Unsloth/LMStudio/GoogleAI lambdas. Wrap `responseExtractor` in
  `SkillToolStatusExtractor` when a runtime exists. Dispose the runtime at the end of the run. For
  ClaudeCode, do not build the provider; do step 6 instead.
- **`Rendering/ChatStartupConsole.PrintStartupInfoBox`** (agent-agnostic, so not in
  `AgentStartupInfoRenderers.cs`): add a "Skills" row after Tools, listing the count and names, folders
  scanned, and a warning for missing *configured* paths. For ClaudeCode the row carries the **disclaimer**:
  "skills are provided through Claude Code's own mechanism (plugin `redstar-skills`); script execution and
  approvals follow Claude Code's rules (`AllowedTools`/`PermissionMode`), not RedStar's". Also add
  `redstar.config.skills` (count/names) tags and one field on the structured log line.
- **`RedStar.Cli.csproj`**: copy `skills\**` to the output directory like the appsettings files (the build
  output is `..\..\build\`), and add `src/RedStar.Cli/skills/README.md` (layout and how to add a skill). No
  sample `SKILL.md` is shipped, because default-on means every user's model would see it.
- **`appsettings.json`** template: add `"Skills": { "Enabled": true, "Paths": [], "ScriptTimeoutSeconds": 60 }`.
  Do **not** touch `appsettings.local.json` (holds a live key).

### 5. What ChatSession / ChatEngine need
Nothing. Skills attach at agent construction, and the tool loop runs inside the framework's function-invoking
client.

### 6. ClaudeCode native path (`RedStar.Base/Agents/ClaudeCode/`)
The documented facts: `--add-dir` only reads `<dir>/.claude/skills/`, so it cannot take a flat folder.
`--plugin-dir` accepts a directory laid out as `skills/<name>/SKILL.md` (`plugin.json` optional, skills
namespaced `plugin:skill`), and still loads under `--bare`. So:
- New internal **`ClaudeCodeSkillsPlugin`**: materialises a wrapper plugin under
  `%TEMP%/redstar/claude-skills-<hash of resolved paths>/` by copying each discovered skill folder into
  `skills/` and writing `.claude-plugin/plugin.json` (`{"name":"redstar-skills"}`); it is idempotent and
  skips the copy if the content hash is unchanged.
- `ClaudeCodeProcessArguments.BuildCommonFlags` gains an optional `skillsPluginDir`: adds `--plugin-dir <dir>`
  and appends `Skill` to the allowed-tools list. Today an empty list becomes `""` (`ClaudeCodeProcessArguments.cs:57-65`),
  which would deny the Skill tool. `ClaudeCodeAgentFactory.Create` takes the resolved skill paths and threads
  the dir through the two runners' constructors.
- **Spike first** (before writing this code): run the installed CLI (v2.1.278) with a hand-made wrapper plugin
  in `--print --bare` mode and check that it loads (`system/init` `plugins` array; a test prompt makes it call
  the `Skill` tool). The guide agent's answer came from docs, not from a live run. If `--plugin-dir` misbehaves,
  fall back to a wrapper directory containing `.claude/skills/` passed via `--add-dir`.
- Scripts for ClaudeCode run through its `Bash` tool and are governed by its `AllowedTools`/`PermissionMode`,
  which is what the disclaimer says. RedStar's own runner is not involved.

### 7. Tests (per CLAUDE.md, in the project matching what they construct)
`RedStar.UnitTest` (Base only):
- `RedStarOptionsTests`: `Skills` preserved by `ApplyOverrides` with no override; flag replaces `Paths`;
  `Enabled=false` override.
- `SkillsRuntimeFactoryTests` (temp dirs with `SKILL.md`): discovers names; missing dir tolerated and reported;
  disabled or empty returns null; `extraSources` skills included; the tools are **not** approval-wrapped.
- Agent-factory tests (Unsloth, LMStudio, GoogleAI): with a provider, a `FakeChatClient` run sees
  `load_skill` in `LastOptions.Tools` and the skill name in the merged instructions; a scripted
  `FunctionCallContent("load_skill")` response drives the loop end to end (this is the auto-invocation
  verification from step 3).
- `SubprocessSkillScriptRunnerTests`: injected interpreter, echo script returns output and exit code, a
  sleeping script hits the timeout, unknown extension returns an error string.
- `ClaudeCodeProcessArgumentsTests` (or the existing file): `--plugin-dir` and `Skill` present only when
  set; `ClaudeCodeSkillsPluginTests`: layout, `plugin.json`, stable hash.
- `SkillToolStatusExtractorTests`.

`RedStar.UnitTest.Cli`:
- `SkillsPathResolverTests` (default folder always first, relative/absolute handling, missing-configured
  reporting). Assert override precedence only, not absolute defaults, because `appsettings.local.json`
  bleeds into that project's output.
- `ChatCommandHandlerTests`: a fake `skillsFactory` runtime reaches the injected agent factory; the startup
  summary text builder is tested as a pure function, including the ClaudeCode disclaimer.

### 8. Docs
Update CLAUDE.md with a new "Skills" section (Base runtime, the factory `skillsProvider` parameter, the
approval-disabled and ungated-scripts decision, the ClaudeCode wrapper-plugin path and the CLI-owned default
location), fix the Project layout line, and add the new flags and config keys to README.md.

## Critical files

- Modify: `src/RedStar.Base/RedStarOptions.cs`; `Agents/{Unsloth,LMStudio,GoogleAI}/*AgentFactory.cs`;
  `Agents/ClaudeCode/{ClaudeCodeAgentFactory,ClaudeCodeProcessArguments,PerTurnClaudeCodeProcessRunner,LongLivedClaudeCodeProcessRunner}.cs`;
  `src/RedStar.Cli/{ChatCommandHandler,RedStarOptionsFactory}.cs`, `Commands/{ChatSettings,ChatCommand}.cs`,
  `Rendering/ChatStartupConsole.cs`, `RedStar.Cli.csproj`, `appsettings.json`; `CLAUDE.md`, `README.md`.
- New: `src/RedStar.Base/Skills/{SkillsRuntimeFactory,SkillsRuntime,SubprocessSkillScriptRunner,SkillToolStatusExtractor}.cs`,
  `Agents/ClaudeCode/ClaudeCodeSkillsPlugin.cs`, `src/RedStar.Cli/Infrastructure/SkillsPathResolver.cs`,
  `src/RedStar.Cli/skills/README.md`, plus the test files above.
- Reuse: `AgentSkillsProvider`/`AgentSkillsProviderBuilder`/`AgentFileSkillsSource` (framework),
  `RedStarTelemetry.LoggerFactory`, the `GoogleAIOverrides` override pattern, `FakeChatClient` (both test projects).

## Verification

1. `cd src; dotnet build RedStar.slnx; dotnet test RedStar.slnx` (all new and existing tests green).
2. End to end, non-ClaudeCode: create `build/skills/hello/SKILL.md` (with a `scripts/echo.ps1`), then run
   `dotnet run --project RedStar.Cli -- --agent LMStudio -p "use the hello skill and run its script"`
   against the dev LM Studio server. The startup box should show the Skills row, the tool-status labels should
   show `load_skill` and `run_skill_script`, and the answer should include the script output. Repeat with
   `--no-skills` (the row disappears and the skill is not offered) and `--skills-path <other dir>`.
3. ClaudeCode: run the spike, then `--agent ClaudeCode -p "..."`. The disclaimer should show and the Skill
   tool should be invoked. Confirm the `--plugin-dir` flag in the process arguments.
4. Unsloth and GoogleAI smoke run, if available, to confirm the function-invocation loop.

## Risks and notes

- **Ungated script execution** (per your decision): any skill folder, or any text the model is coaxed into
  loading from one, can trigger local code execution with your user's privileges. Skill content is an
  unsanitised prompt-injection surface, and default-on means the folder beside the binary is trusted
  implicitly. Mitigations kept: timeout, output cap, `Enabled`/`--no-skills`, no shell interpretation of
  arguments. Adding an `AllowScripts` setting or an approval prompt later is a small follow-up.
- Model quality: small local models may not follow the load-skill-then-act protocol reliably. This is a
  model limitation, not something to code around here.
- The default `skills/` folder lives next to the binary, so `dotnet run` uses `build/skills`, not the
  source-tree folder. The README will say so.
