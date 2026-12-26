using System.Text;

using Marten;
using Marten.Schema.Identity;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

using RedStar.Base;
using RedStar.Base.Agents.GoogleAI;
using RedStar.Base.Agents.IBMBob;
using RedStar.Base.Agents.Kilo;
using RedStar.Base.Agents.LMStudio;
using RedStar.Base.Agents.OpenRouter;
using RedStar.Base.Agents.Unsloth;
using RedStar.Base.ModelListing;
using RedStar.Cli;
using RedStar.Cli.Commands;
using RedStar.Cli.Infrastructure;
using RedStar.Cli.Telemetry;

using Spectre.Console.Cli;

// Windows consoles default to the system codepage (rarely UTF-8), so the box-drawing characters used
// throughout the chat UI (╭ ╮ ╰ ╯ │ ─) come out as literal '?'. Guarded because the setter throws
// IOException when there's no real console attached (piped/redirected output, some debuggers) --
// see the similar Console.IsOutputRedirected guard around AnsiConsole.Live in ChatCommandHandler.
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

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var services = new ServiceCollection();

services.AddHttpClient<UnslothHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<LMStudioHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<GoogleAIHttpClient>();
services.AddHttpClient<OpenRouterHttpClient>();
services.AddHttpClient<KiloHttpClient>().AddHttpMessageHandler(() => new ConditionalAuthHandler());
services.AddHttpClient<IBMBobHttpClient>();

services.AddTransient<ChatCommand>();
services.AddTransient<ModelsCommand>();

var registrar = new TypeRegistrar(services);
var app = new CommandApp<ChatCommand>(registrar);
app.Configure(config =>
{
    config.SetApplicationName("redstar");
    config.Settings.StrictParsing = true;
    config.AddCommand<ChatCommand>("chat")
        .WithDescription("Chat with the locally hosted LLM (Unsloth Studio).");
    config.AddCommand<ModelsCommand>("models")
        .WithDescription("List models available on the server.");
});

var startupOptions = RedStarOptionsFactory.Build(agent: null, endpoint: null, apiKey: null);
using var telemetry = TelemetryBootstrapper.Configure(startupOptions);

services.AddMarten(op =>
{
    op.Connection(startupOptions.DbConnectionString);
    op.AutoCreateSchemaObjects = JasperFx.AutoCreate.CreateOrUpdate;

    op.OpenTelemetry.TrackEventCounters();
    op.OpenTelemetry.TrackFetchForWritingMetrics();
    op.OpenTelemetry.TrackConnections = JasperFx.OpenTelemetry.TrackLevel.Verbose;

    op.Policies.ForAllDocuments(m =>
    {
        if (m.IdType == typeof(Guid))
        {
            m.IdStrategy = new SequentialGuidIdGeneration();
        }
    });
});

return await app.RunAsync(args, cts.Token);