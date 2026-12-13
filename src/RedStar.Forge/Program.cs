using System.Text;

using Microsoft.Extensions.DependencyInjection;

using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.ModelListing;
using RedStar.Forge.Commands;
using RedStar.Forge.Infrastructure;
using RedStar.Forge.Runtime;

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

// Same typed-client pipeline as the other hosts: LM Studio and Kilo may run without a key (ConditionalAuthHandler
// strips the placeholder credential); Gemini and OpenRouter always send a real key.
services.AddHttpClient<GoogleAIHttpClient>();
services.AddHttpClient<LMStudioHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<OpenRouterHttpClient>();
services.AddHttpClient<KiloHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddSingleton<ProviderAgentBuilder>();
services.AddTransient<ForgeCommand>();

var app = new CommandApp<ForgeCommand>(new TypeRegistrar(services));
app.Configure(config =>
{
    config.SetApplicationName("redstar-forge");
    config.Settings.StrictParsing = true;
});

return await app.RunAsync(args);