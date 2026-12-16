# RedStar Forge (`redstar-forge`)

An AI coding agent harness: describe a task, and Forge explores the repository, edits code, runs builds and tests,
and reports back. It works with any function-calling model RedStar can reach: Gemini, OpenRouter's catalog,
Kilo's gateway or a local LM Studio model. You stay in control of what it may do.

See [the plan](../../plans/redstar-forge-plan.md) for where this is going.

## Quick start

```
cd src
dotnet build RedStar.Forge.slnx
dotnet run --project RedStar.Forge -- -C /path/to/repo                       # interactive, Ask mode
dotnet run --project RedStar.Forge -- -C . --mode ReadOnly -p "Explain the build layout"
dotnet run --project RedStar.Forge -- --agent OpenRouter -m anthropic/claude-sonnet-4.5 --mode AcceptEdits
```

Configure providers in `appsettings.local.json` next to the executable (copy `appsettings.local.sample.json`),
or with `RedStar__Agents__<Provider>__*` environment variables. The provider sections are the same ones
`redstar` and `redstar-agent` use.

## Options

| Flag | Meaning |
| --- | --- |
| `--agent` | `GoogleAI` (default), `LMStudio`, `OpenRouter`, `Kilo` |
| `-m, --model` | model id for that provider |
| `--mode` | `ReadOnly`, `Ask` (default), `AcceptEdits`, `Auto` |
| `-C, --workspace` | repository root to work in (default: current directory) |
| `-p, --prompt` | run one task and exit; the report goes to stdout |

## Permission modes

| Mode | Read tools | Write tools | `run_command` |
| --- | --- | --- | --- |
| `ReadOnly` | run | refused | refused |
| `Ask` | run | ask | ask |
| `AcceptEdits` | run | run | ask |
| `Auto` | run | run | run |

When asked, answer `y` (once), `a` (always for this tool, this session) or anything else to refuse. A refused
call is reported to the model, which adapts. Without an interactive terminal, every "ask" is refused.

File tools cannot reach outside the workspace (`..` and symlink escapes are rejected). **`run_command` is a real
shell with your permissions.** Use `Auto` only in a trusted or disposable workspace.

## Tools

| Tool | Risk | Does |
| --- | --- | --- |
| `read_file` | read | numbered lines, `offset`/`limit` paging |
| `list_dir` | read | one directory, directories first |
| `glob` | read | find files by pattern; skips `.git`, `bin`, `obj`, `node_modules`, ... |
| `grep` | read | regex search; `path:line: text`; skips binaries and files over 2 MB |
| `write_file` | write | create or overwrite a file |
| `edit_file` | write | exact replacement; must be unique unless `replace_all` |
| `run_command` | execute | `bash -c` / `cmd /c` in the workspace root, with a timeout, and the output capped |

## Project memory

If the workspace root has an `AGENTS.md` (or else a `CLAUDE.md`), Forge loads it into its instructions and
follows it.

## REPL commands

`,mode [ReadOnly|Ask|AcceptEdits|Auto]` shows or changes the permission mode. `,clear` forgets the conversation
and the "always" approvals. `,quit` exits. Ctrl+C stops the running turn only.

## Journal

Each session appends every event (user turns, model output, tool calls, permission decisions, results) as
JSONL to `%LOCALAPPDATA%/RedStar/forge/journal/<session>.jsonl`. Set `Forge:Journal=false` to turn it off.
The journal is the seed of replay and evals (see the plan).
