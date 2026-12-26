using System.Text;

using Microsoft.Extensions.DependencyInjection;

using RedStar.Agent.Commands;
using RedStar.Agent.Infrastructure;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.ModelListing;

using Spectre.Console.Cli;

// See RedStar.Cli/Program.cs: Windows consoles default to a non-UTF-8 codepage.
if (!Console.IsOutputRedirected)
{
    try
    {
        Console.OutputEncoding = Encoding.UTF8;
    }
    catch (IOException)
    {
    }
}

// A redirected stream is a file or a pipe, not a console, so the setter above doesn't reach it (and is skipped when
// stdout is redirected): its writer would use the OEM codepage, turning the answer's non-ASCII text and the '⇄'
// sub-agent markers into '?'. Redirected streams get UTF-8 (no BOM) writers instead, set before anything captures
// Console.Error. The hidden worker command replaces both writers again with its own.
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
if (Console.IsOutputRedirected)
{
    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
}

if (Console.IsErrorRedirected)
{
    Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
}

var services = new ServiceCollection();

// Same typed-client pipeline as redstar: LM Studio may run without auth (ConditionalAuthHandler strips the
// placeholder credential), and so may Kilo for its free models; Gemini, OpenRouter and IBM Bob always send a real key.
services.AddHttpClient<GoogleAIHttpClient>();
services.AddHttpClient<LMStudioHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<OpenRouterHttpClient>();
services.AddHttpClient<KiloHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<IBMBobHttpClient>();
services.AddSingleton<ProviderAgentBuilder>();
services.AddTransient<AgentCommand>();
services.AddTransient<WorkerCommand>();
services.AddTransient<UiCommand>();
services.AddTransient<MeetingCommand>();

var app = new CommandApp<AgentCommand>(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("redstar-agent");
    config.Settings.StrictParsing = true;

    // One run with its own web UI (AG-UI over loopback).
    config.AddCommand<UiCommand>(UiCommand.Name).WithDescription("Run the agent with its own web UI for this run.");

    // Attends one Teams or Google Meet meeting for its owner: local, read-only, silent (Meetings/MeetingRules).
    config.AddCommand<MeetingCommand>(MeetingCommand.Name).WithDescription("Attend a Teams or Google Meet meeting as a visible guest and keep private, local notes.");

    // A sub-agent process, started by an orchestrator over stdin/stdout -- not for interactive use.
    config.AddCommand<WorkerCommand>(ProcessSubAgentLauncher.WorkerCommandName).IsHidden();
});

return await app.RunAsync(args);