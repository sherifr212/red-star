# RedStar

RedStar is a .NET toolkit and CLI for chatting with multiple AI agents—including local self-hosted LLM servers like [Unsloth Studio](https://unsloth.ai/) and [LM Studio](https://lmstudio.ai/), cloud providers like [Google AI](https://aistudio.google.com/), and subprocess-based agents like [Claude Code](https://docs.anthropic.com/en/docs/agents-and-tools/claude-code/overview).

At its core is `RedStar.Base`, a client library that wraps the official [`OpenAI` .NET SDK](https://github.com/openai/openai-dotnet) (and other clients) via the [Microsoft Agent Framework](https://github.com/microsoft/agent-framework)'s `AIAgent` abstraction (`Microsoft.Agents.AI`), providing a unified interface across very different backends.

## Components

The repository is structured into these projects:

- **`RedStar.Cli`**: A rich command-line client (`redstar` executable) offering interactive REPL sessions or one-shot chats. It features a multi-box streaming console UI that renders reasoning, tool status, web search hits, and answers live as they stream in.
- **`RedStar.Agent`**: A tape-based agent (`redstar-agent` executable) built on the [tape + anchor + handoff](https://tape.systems/) context model: an append-only tape of facts per session, phase anchors, handoffs, and context views assembled from the latest anchor. By default it is an orchestrator: it plans the request and delegates work items, in parallel or in series, over the [A2A protocol](https://a2a-protocol.org/) to sub-agent processes of itself or to external A2A agents you configure. Runs on Claude Code by default (your `claude` login: no API key, no configuration), or the provider named by `TapeAgent:DefaultProvider`, or Google AI / LM Studio / OpenRouter / Kilo / IBM Bob with `--agent`; the command line takes only the provider and model, everything else comes from configuration. See [`src/RedStar.Agent/README.md`](src/RedStar.Agent/README.md).
- **`RedStar.Base`**: The core client library housing multiple agents (`Unsloth`, `LMStudio`, `ClaudeCode`, `GoogleAI`, `OpenRouter`, `Kilo`, `IBMBob`), chat sessions, model resolution, telemetry, and configuration.

## Features

- **Six agent backends**:
  - `Unsloth` (default): Talks to a local Unsloth Studio OpenAI-compatible API. Supports Unsloth's custom server-side tools (`python`, `bash`, `web_search`).
  - `LMStudio`: Talks to a local LM Studio OpenAI-compatible API. Supports just-in-time model loading (models don't need to be pre-loaded).
  - `GoogleAI`: Talks to Google's Gemini models via the native `Google.GenAI` .NET SDK (not an OpenAI-compatible shim), so Gemini-specific behavior like thinking-mode reasoning output round-trips correctly.
  - `ClaudeCode`: Drives the local `claude` subprocess agent via its JSON stream protocol instead of HTTP.
  - `OpenRouter`: Talks to the hosted [OpenRouter](https://openrouter.ai/) gateway (API key required).
  - `Kilo`: Talks to the hosted [Kilo AI Gateway](https://kilo.ai/) (`https://ai-gateway.kilo.ai/api/v1`). Free models (`:free` ids, `kilo-auto/free`) work without an API key; everything else needs one. Leave `Agents.Kilo.ApiKey` empty and set `Agents.Kilo.ApiKeyEnvironmentVariable` (e.g. `KILO_PAT_KEY`) to read the key from that environment variable instead. `Agents.Kilo.OrganizationId` optionally sends `X-KiloCode-OrganizationId`.
  - `IBMBob`: Talks to [IBM Bob](https://bob.ibm.com/)'s inference API (`https://api.us-east.bob.ibm.com/inference/v1`, default model alias `premium`). An API key is required; leave `Agents.IBMBob.ApiKey` empty and set the `IBM_BOB_API_KEY` environment variable instead, so the key never sits in a config file. `Agents.IBMBob.TeamId`/`InstanceId` optionally send `x-team-id`/`x-instance-id` (a *General* key needs the team). If Bob's Cloudflare front blocks your network, `models` says so rather than reporting a bad key.
- **Interactive and one-shot chat** (CLI): Start a REPL session, or pass `--prompt` for a single exchange.
- **Rich streaming console UI** (CLI): Reasoning, tool status, and the answer itself render as live-updating boxed panels.
- **Automatic model resolution**: Before every run, RedStar checks which model(s) are actually available or loaded on the server and fails fast with a clear error if ambiguous.
- **Layered configuration**: `appsettings.json` → `appsettings.local.json` → environment variables → CLI flags, each layer overriding the last.
- **OpenTelemetry built in**: Traces, metrics, and structured logs export to any OTLP collector (e.g. the Aspire Dashboard), correlated per run.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- For local agents: An OpenAI-compatible LLM server reachable over HTTP (Unsloth Studio or LM Studio)

## Getting started

The solution file lives at `src/RedStar.slnx` — run every `dotnet` command from `src/`.

```bash
cd src
dotnet build RedStar.slnx
```

Configure how RedStar reaches your agents. The quickest way is to configure `appsettings.local.json` in the respective project (e.g., `src/RedStar.Cli/appsettings.local.json`). Every `*.local.json` is git-ignored so your keys never get committed; `appsettings.json` in each project lists every key as a template, and `src/RedStar.Agent/appsettings.local.sample.json` is a commented reference for the agent.

```json
{
  "RedStar": {
    "Agent": "Unsloth",
    "Agents": {
      "Unsloth": {
        "BaseUrl": "http://127.0.0.1:8888/v1",
        "ApiKey": "",
        "DefaultModel": ""
      },
      "LMStudio": {
        "BaseUrl": "http://127.0.0.1:1234/v1",
        "ApiKey": "",
        "DefaultModel": ""
      },
      "GoogleAI": {
        "ApiKey": "YOUR_GEMINI_API_KEY",
        "DefaultModel": "gemini-2.0-flash",
        "ThinkingEffort": "",
        "IncludeThoughts": true,
        "Temperature": 1.0,
        "TopP": 0.95,
        "TopK": 40,
        "MaxOutputTokens": 8192,
        "FrequencyPenalty": 0.0,
        "PresencePenalty": 0.0,
        "Seed": null,
        "StopSequences": [],
        "HostedTools": {
          "GoogleSearch": false,
          "CodeExecution": false,
          "UrlContext": false
        }
      },
      "ClaudeCode": {
        "AuthMode": "CliLogin",
        "ProcessMode": "PerTurn"
      }
    }
  }
}
```

`GoogleAI`'s `Temperature`/`TopP`/`TopK`/`MaxOutputTokens`/`FrequencyPenalty`/`PresencePenalty`/`Seed`/`StopSequences`
are inference-sampling parameters forwarded straight through to Gemini per-request — pre-populated
above with Gemini's own documented defaults (`FrequencyPenalty`/`PresencePenalty`/`Seed` have no
non-zero/non-null Gemini default, so `0.0`/`0.0`/`null` are the reasonable starting values there
instead) so every field is a real, tunable value rather than a blank knob.

`GoogleAI.HostedTools` lists Gemini's built-in, server-side tools — `GoogleSearch` (grounds answers in
live web search results), `CodeExecution` (lets the model write and run Python, entirely in Google's
own sandboxed environment, never on the machine running RedStar), and `UrlContext` (lets the model
fetch and read the content of a URL) — every known one is listed with its own `true`/`false` switch,
off by default; flip the ones you want on. These run entirely on Google's side (no RedStar-side tool
execution or approval loop involved), unlike a future client-side `AIFunction` tool.

Or override any of these per-invocation with CLI flags, or via `RedStar__*` environment variables.

## Usage (CLI)

```bash
# Interactive session (uses default Agent in config)
dotnet run --project RedStar.Cli

# One-shot prompt
dotnet run --project RedStar.Cli -- chat -p "hello"

# List models available on the server
dotnet run --project RedStar.Cli -- models

# Talk to LM Studio instead of Unsloth
dotnet run --project RedStar.Cli -- chat --agent LMStudio -p "hello"
dotnet run --project RedStar.Cli -- models --agent LMStudio

# Talk to Claude Code (subprocess agent)
dotnet run --project RedStar.Cli -- chat --agent ClaudeCode -p "hello"

# Talk to Google AI
dotnet run --project RedStar.Cli -- chat --agent GoogleAI -p "hello"

# Talk to the Kilo AI Gateway (free model, no key needed)
dotnet run --project RedStar.Cli -- chat --agent Kilo -m kilo-auto/free -p "hello"

# Talk to IBM Bob (key read from the IBM_BOB_API_KEY environment variable)
dotnet run --project RedStar.Cli -- models --agent IBMBob
dotnet run --project RedStar.Cli -- chat --agent IBMBob -p "hello"
```

| Flag | Short | Applies to | Description |
|---|---|---|---|
| `--agent` | | `chat`, `models` | Which agent backend to talk to: `Unsloth` (default), `LMStudio`, `ClaudeCode`, `GoogleAI`, `OpenRouter`, `Kilo`, or `IBMBob`. |
| `--endpoint` | | `chat`, `models` | Base URL of the active agent's API. |
| `--api-key` | | `chat`, `models` | Bearer API key for the active agent's API. |
| `--model` | `-m` | `chat` | Model id to use for this call. |
| `--prompt` | `-p` | `chat` | Send a single prompt and print the response, then exit. |
| `--system` | `-s` | `chat` | Optional system prompt to prime the conversation. |
| `--run-id` | | `chat`, `models` | Correlation ID tagged onto this run's telemetry trace. |

Settings like `--endpoint`, `--api-key`, and `--model` always apply to whichever agent `--agent` resolves to.

See CLI-specific options (e.g. Claude Code tool constraints, or GoogleAI's `--thinking-effort`/`--include-thoughts`) by running `dotnet run --project RedStar.Cli -- chat --help`.

## Testing

```bash
cd src
dotnet test RedStar.slnx
```

Tests use xUnit, split across unit test projects (`RedStar.UnitTest`, `RedStar.UnitTest.Cli`, `RedStar.UnitTest.Agent`). They fake the underlying model/HTTP/subprocess clients rather than hitting real servers.

## Further Reading

- [`AGENTS.md`](AGENTS.md) — Contributor and AI-agent guide: architecture, invariants and conventions. It is split into a root file plus one scoped `AGENTS.md` per project (`src/<Project>/AGENTS.md`); each has a `CLAUDE.md` that imports it for Claude Code.

## Contributing

Issues and pull requests are welcome. Please make sure `dotnet build RedStar.slnx` and `dotnet test RedStar.slnx` pass before submitting a change.
