using System.Text;

using Microsoft.Extensions.DependencyInjection;

using RedStar.Agent.Commands;
using RedStar.Agent.Infrastructure;
using RedStar.Agent.Runtime;
using RedStar.Base.Agents.GoogleAI;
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

var services = new ServiceCollection();

// Same typed-client pipeline as redstar: LM Studio may run without auth (ConditionalAuthHandler strips the
// placeholder credential), and so may Kilo for its free models; Gemini and OpenRouter always send a real key.
services.AddHttpClient<GoogleAIHttpClient>();
services.AddHttpClient<LMStudioHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<OpenRouterHttpClient>();
services.AddHttpClient<KiloHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddSingleton<ProviderAgentBuilder>();
services.AddTransient<AgentCommand>();

var app = new CommandApp<AgentCommand>(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("redstar-agent");
    config.Settings.StrictParsing = true;
});

return await app.RunAsync(args);