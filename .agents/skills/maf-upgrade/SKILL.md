---
name: maf-upgrade
description: Upgrade RedStar's Microsoft Agent Framework (MAF, Microsoft.Agents.AI*) and the packages that must move with it -- Microsoft.Extensions.AI*, every Microsoft.Extensions.* package, and the A2A SDK (A2A.AspNetCore) -- across all projects, then re-verify the A2A sub-agent behaviors that depend on prerelease APIs. Use when asked to upgrade, bump or update MAF, Agent Framework, Microsoft.Extensions.AI or A2A packages, when restore fails with NU1605 (package downgrade) or NU1903 (vulnerable System.Text.Json), or when a newer MAF release is available.
---

# Upgrading MAF and the packages that move with it

RedStar pins its framework packages by hand in each `.csproj` (there is no central package management). These
packages are one set and are upgraded together, in one commit:

| Package(s) | Projects | Rule |
| --- | --- | --- |
| `Microsoft.Agents.AI`, `Microsoft.Agents.AI.OpenAI` | `RedStar.Base` | the target MAF version |
| `Microsoft.Agents.AI.A2A` | `RedStar.Agent` | same MAF release; it ships later as `-rc`/`-preview`, so take the matching prerelease |
| `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.OpenAI` | `RedStar.Base` | at least what the new MAF depends on |
| every other `Microsoft.Extensions.*` | `RedStar.Base`, `RedStar.Cli`, `RedStar.Agent` | one version everywhere, at least what MAF depends on; a project left behind fails restore with NU1605 |
| `A2A.AspNetCore` | `RedStar.Agent` | exactly the `A2A` version that `Microsoft.Agents.AI.A2A` depends on |
| `System.Text.Json` | `RedStar.Base` | a security pin (NU1903); see step 4 |

Not in the set: `Microsoft.AspNetCore.TestHost` (in `RedStar.UnitTest.Agent`) follows the ASP.NET Core runtime of
the target framework (`net10.0` -> `10.0.x`), not the 11.x extensions. Leave it unless the TFM changes.

`scripts/check-versions.ps1` checks these rules against the `.csproj` files and the restored packages' own
dependencies. Run it before and after editing.

## Procedure

1. **Start clean.** Work on a branch with a clean tree. Run `pwsh .agents/skills/maf-upgrade/scripts/check-versions.ps1`
   to record the current set (it should pass).
2. **Pick the versions.** From `src/`:
   `dotnet list RedStar.slnx package --outdated --include-prerelease`. Choose the MAF version, then read its
   dependencies (the script prints them once restored, or see the package's nuget.org page): the
   `Microsoft.Extensions.AI` and `Microsoft.Extensions.*` minimums, and the `A2A` version behind
   `Microsoft.Agents.AI.A2A`. Read MAF's release notes for breaking changes to `ChatClientAgent`, `AIAgent`,
   `AgentSession`, `A2AAgent` and `A2ACardResolver`.
3. **Edit every project in the table** to the chosen versions, then `dotnet restore RedStar.slnx`. NU1605 means a
   project was left on an older `Microsoft.Extensions.*`; fix the version, never suppress the warning.
4. **Re-check the `System.Text.Json` pin.** Temporarily remove the `System.Text.Json` reference from
   `RedStar.Base.csproj` and restore. If NU1903 comes back, MAF still pulls in a vulnerable version: restore the
   pin at the newest patched version and keep its comment. If it doesn't, the pin can go; delete it and its comment.
5. **Run the script** again: `pwsh .agents/skills/maf-upgrade/scripts/check-versions.ps1`. It must pass.
6. **Build** `dotnet build RedStar.slnx`, and handle new diagnostics:
   - Experimental APIs keep a *scoped* `#pragma warning disable/restore` around the call, never a project-wide
     `NoWarn`. Today: `MAAI001` for `A2AAgentOptions.AllowAgentCardHostsInsecureHttp`
     (`ProcessSubAgentLauncher`, `RemoteAgentConnector`, the test fakes) and the OpenAI SDK's `SCME0001` for
     `ChatCompletionOptions.Patch` (the Unsloth, LM Studio, OpenRouter and Kilo factories). Each pragma's comment
     names the MAF version ("experimental in MAF 1.29"); update it. If an ID no longer fires, remove that pragma.
   - Obsolete APIs: move to the replacement rather than suppressing.
7. **Re-verify the prerelease A2A behaviors.** These rely on how MAF's A2A client and the A2A SDK behave today
   (details in `src/RedStar.Agent/AGENTS.md`, "A2A packages"). For each, confirm it still holds in the new versions:
   - which update contents MAF drops: `SubAgentUpdate.Classify` reads status text from the raw A2A event because
     MAF omits the message from working and completed updates;
   - how task metadata reaches `AgentResponseUpdate.AdditionalProperties` (`redstar.status`, `redstar.truncated`);
   - whether MAF's hosting bridge (`AddA2AServer`/`MapA2AJsonRpc`) can now stream task progress; if so, note that
     `SubAgentHost` could move onto it (a separate change, not part of the upgrade);
   - whether `MAAI001` still applies to `AllowAgentCardHostsInsecureHttp`.

   The `Orchestration` tests exercise all of this through MAF's real `A2AAgent` against in-memory A2A servers:
   `dotnet test RedStar.Agent.slnx --filter "Category=Orchestration"`. Classify, progress, metadata and heartbeat
   failures point at the items above.
8. **Test widely.** This change touches every project, so after the `Orchestration` group run the whole solution:
   `dotnet test RedStar.slnx` (expect 2 skipped live LM Studio tests).
9. **Smoke test live** with no key: from `build/agent`, with `TapeAgent__Ephemeral=true` and
   `TapeAgent__DefaultProvider=Kilo`, run `RedStar.Agent.exe -p "Delegate one task: compute 17*23; answer with the number."`
   It should start a sub-agent (`⇄ sa1 ... started`), get a reply and close it. This is the only check of the real
   worker process and Kestrel endpoint.
10. **Update the docs in the same commit.** The root `AGENTS.md` "Framework versions move together" bullet names
    the MAF, `Microsoft.Extensions.AI` and `Microsoft.Extensions.*` versions; `src/RedStar.Agent/AGENTS.md` "A2A
    packages" lists the re-check items (edit it if any changed); and update this skill if a rule in the table changed.
11. **Commit** as one change, e.g. "Upgrade MAF to 1.30 with Microsoft.Extensions 11.1 and A2A SDK 1.0.0-preview5",
    listing the versions, what the pin check decided, and any API changes made.

## When something breaks

- **NU1605** (detected package downgrade): one project still references an older `Microsoft.Extensions.*`. The
  script's "one version" check names it.
- **NU1903** (known vulnerability): the `System.Text.Json` pin is missing or too low (step 4).
- **CS0618/obsolete or new experimental IDs**: step 6.
- **Orchestration tests fail on reply text, status or progress**: MAF changed which A2A event contents it surfaces;
  adjust `SubAgentUpdate.Classify` (and its tests in `SubAgentWorkerTests`), not the worker's wire format.
- **`A2A.AspNetCore` types missing or changed**: it was moved to a different `A2A` version than MAF's; align it with
  the script's A2A check, then fix `SubAgentHost` against the new SDK.
