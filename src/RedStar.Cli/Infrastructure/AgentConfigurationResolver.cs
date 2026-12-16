using System;
using System.Collections.Generic;
using System.Linq;

using RedStar.Base;
using RedStar.Base.Agents.ClaudeCode;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.Unsloth;

namespace RedStar.Cli.Infrastructure;

/// <summary>
/// One agent's resolved connection settings for this run, picked from <see cref="RedStarOptions.Agent"/>.
/// <see cref="Tools"/> is null for an agent with no such concept, rather than an empty list.
/// <see cref="KnownToolNames"/> is the catalog checked against <see cref="Tools"/>.
/// <see cref="BaseUrl"/>/<see cref="ApiKey"/> are both empty for ClaudeCode.
/// </summary>
internal readonly record struct ActiveAgentSettings(
    string AgentName, string BaseUrl, string ApiKey, IReadOnlyList<string>? Tools, IReadOnlyList<string>? KnownToolNames);

internal static class AgentConfigurationResolver
{
    public static ActiveAgentSettings Resolve(RedStarOptions options)
    {
        if (string.Equals(options.Agent, AgentNames.LMStudio, StringComparison.OrdinalIgnoreCase))
        {
            return new ActiveAgentSettings(AgentNames.LMStudio, options.Agents.LMStudio.BaseUrl, options.Agents.LMStudio.ApiKey, null, null);
        }

        if (string.Equals(options.Agent, AgentNames.OpenRouter, StringComparison.OrdinalIgnoreCase))
        {
            return new ActiveAgentSettings(
                AgentNames.OpenRouter, options.Agents.OpenRouter.BaseUrl, options.Agents.OpenRouter.ApiKey, null, null);
        }

        if (string.Equals(options.Agent, AgentNames.Kilo, StringComparison.OrdinalIgnoreCase))
        {
            // Like IBM Bob, the key may come from a named environment variable; only "is it set" is ever shown.
            return new ActiveAgentSettings(
                AgentNames.Kilo, options.Agents.Kilo.BaseUrl,
                KiloHeaders.ResolveApiKey(options.Agents.Kilo) ?? string.Empty, null, null);
        }

        if (string.Equals(options.Agent, AgentNames.IBMBob, StringComparison.OrdinalIgnoreCase))
        {
            // The key may come from the IBM_BOB_API_KEY environment variable rather than config, so resolve it the
            // same way the factory does; the startup box only ever reports whether it is set, never its value.
            return new ActiveAgentSettings(
                AgentNames.IBMBob, options.Agents.IBMBob.BaseUrl,
                IBMBobHeaders.ResolveApiKey(options.Agents.IBMBob) ?? string.Empty, null, null);
        }

        if (string.Equals(options.Agent, AgentNames.GoogleAI, StringComparison.OrdinalIgnoreCase))
        {
            var enabledHostedTools = options.Agents.GoogleAI.HostedTools
                .Where(kvp => kvp.Value)
                .Select(kvp => kvp.Key)
                .ToList();
            return new ActiveAgentSettings(
                AgentNames.GoogleAI, options.Agents.GoogleAI.BaseUrl, options.Agents.GoogleAI.ApiKey,
                enabledHostedTools, GoogleAIHostedTools.Known);
        }

        if (string.Equals(options.Agent, AgentNames.ClaudeCode, StringComparison.OrdinalIgnoreCase))
        {
            return new ActiveAgentSettings(
                AgentNames.ClaudeCode, "", "", options.Agents.ClaudeCode.AllowedTools, ClaudeCodeTools.Known);
        }

        return new ActiveAgentSettings(
            AgentNames.Unsloth, options.Agents.Unsloth.BaseUrl, options.Agents.Unsloth.ApiKey,
            options.Agents.Unsloth.EnabledTools, UnslothTools.Known);
    }
}