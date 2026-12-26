using System.ComponentModel;
using System.Threading.Channels;

using RedStar.Agent.Configuration;
using RedStar.Agent.Meetings;
using RedStar.Agent.Runtime;
using RedStar.Agent.Terminal;
using RedStar.Base.Agents.ClaudeCode;

using Spectre.Console;
using Spectre.Console.Cli;

namespace RedStar.Agent.Commands;

internal sealed class MeetingSettings : ProviderSettings
{
    [CommandArgument(0, "[invitation]")]
    [Description("The Teams or Google Meet link, or the invitation saved as an .eml or .ics file. Asked for when omitted.")]
    public string? Invitation { get; set; }
}

/// <summary>
/// <c>redstar-agent meeting</c>: attends one Teams or Google Meet meeting as an openly named guest, keeps private notes on this machine and
/// answers its owner's questions in this terminal. It does not go through <see cref="AgentRun"/>: no workspace tools, no
/// sub-agents, no web page. See <see cref="MeetingRules"/>.
/// </summary>
internal sealed class MeetingCommand(ProviderAgentBuilder providerAgentBuilder) : AsyncCommand<MeetingSettings>
{
    public const string Name = "meeting";

    protected override async Task<int> ExecuteAsync(CommandContext context, MeetingSettings settings, CancellationToken cancellationToken)
    {
        var err = ConsoleRunObserver.Error;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        MeetingInvite invite;
        MeetingOptions options;
        string folder;
        ProviderAgent provider;
        MeetingAssistant assistant;

        // Inherited by claude: only the model requests themselves leave this machine, no telemetry or error reports.
        Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1");
        System.Console.CancelKeyPress += onCancel;
        try
        {
            try
            {
                var (redStar, tape) = AgentOptionsFactory.Build(MeetingRules.ResolveProvider(settings.Agent, settings.Model));
                options = tape.Meetings;
                if (options.OwnerNames().Count == 0 || string.IsNullOrWhiteSpace(options.OwnerName))
                {
                    throw new ArgumentException("Set your name in TapeAgent:Meetings:OwnerName (appsettings.local.json): it finds your mentions and action items.");
                }

                var input = settings.Invitation;
                if (string.IsNullOrWhiteSpace(input))
                {
                    err.Markup("Teams or Google Meet link, or path of the saved invitation (.eml, .ics): ");
                    input = System.Console.ReadLine() ?? "";
                }

                invite = MeetingInviteReader.Read(input);
                provider = await providerAgentBuilder.BuildAsync(redStar, MeetingAssistant.Instructions(options.OwnerNames()), stop.Token).ConfigureAwait(false);
                assistant = new MeetingAssistant(provider.Agent, options.ContextTokens);
                await assistant.CheckAsync(stop.Token).ConfigureAwait(false);
                folder = MeetingRules.CreatePrivateFolder(options.ResolveNotesDirectory(), invite.Title, DateTimeOffset.Now);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ClaudeCodeProcessException or TimeoutException or IOException or UnauthorizedAccessException)
            {
                err.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }

            err.MarkupLine($"[bold red]RedStar meeting notes[/] · [bold]{Markup.Escape(invite.Title)}[/] [grey]· Claude Code, {Markup.Escape(provider.Model)}[/]");
            if (provider.ModelNote is { } note)
            {
                err.MarkupLine($"[grey]{Markup.Escape(note)}[/]");
            }

            err.MarkupLine($"[grey]private folder[/] {Markup.Escape(folder)}");
            err.MarkupLine("[grey]Notes stay on this computer. Captions and shared screens go to Anthropic for Claude Code to read.[/]");
            err.MarkupLine("[grey]Everyone in the meeting sees the notetaker. Taking notes may need their consent: tell them.[/]");
            await WaitForStartAsync(invite, options, err, stop.Token).ConfigureAwait(false);

            IMeetingRoom room = invite.App switch
            {
                MeetingApp.Teams => new TeamsWebRoom(options.BrowserChannel),
                MeetingApp.GoogleMeet => new GoogleMeetWebRoom(options.BrowserChannel),
                _ => throw new InvalidOperationException($"{invite.App} meetings can't be attended."),
            };
            var session = new MeetingSession(
                invite, room, assistant, options, new TerminalOutput(err), folder);
            return await session.RunAsync(ReadInput(), stop.Token).ConfigureAwait(false) ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        finally
        {
            System.Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task WaitForStartAsync(MeetingInvite invite, MeetingOptions options, IAnsiConsole err, CancellationToken cancellationToken)
    {
        if (invite.Repeats)
        {
            err.MarkupLine("[grey]This is a repeating meeting, so its next date isn't certain: joining now.[/]");
            return;
        }

        if (invite.Start?.AddMinutes(-options.JoinEarlyMinutes) is { } join && join > DateTimeOffset.Now)
        {
            err.MarkupLine($"Waiting until {join.ToLocalTime():yyyy-MM-dd HH:mm} to join. Keep this window open; Ctrl+C cancels.");
            while (join - DateTimeOffset.Now is { } left && left > TimeSpan.Zero)
            {
                // In short steps, so a computer that slept still joins on time.
                await Task.Delay(left < TimeSpan.FromSeconds(30) ? left : TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The owner's lines, read on a background thread because a console read can't be cancelled.</summary>
    private static ChannelReader<string> ReadInput()
    {
        var lines = Channel.CreateUnbounded<string>();
        new Thread(() =>
        {
            while (System.Console.ReadLine() is { } line)
            {
                lines.Writer.TryWrite(line);
            }

            lines.Writer.TryComplete();
        }) { IsBackground = true, Name = "owner input" }.Start();
        return lines.Reader;
    }

    private sealed class TerminalOutput(IAnsiConsole err) : IMeetingOutput
    {
        private readonly Lock _lock = new();

        public void Status(string text) => Write($"[grey]{Markup.Escape(text)}[/]");

        public void Alert(string text) => Write($"[bold yellow]▲ {Markup.Escape(text)}[/]");

        public void Answer(string text)
        {
            lock (_lock)
            {
                System.Console.Out.WriteLine(text);
            }
        }

        private void Write(string markup)
        {
            lock (_lock)
            {
                err.MarkupLine(markup);
            }
        }
    }
}
