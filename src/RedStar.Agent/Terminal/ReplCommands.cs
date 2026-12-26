using RedStar.Agent.Context;
using RedStar.Agent.Orchestration;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;

using Spectre.Console;

namespace RedStar.Agent.Terminal;

/// <summary>
/// Comma-prefixed commands typed at the interactive prompt. They act on the tape directly, without a model call
/// (except <c>,compact</c>, which asks the model for the summary).
/// </summary>
internal sealed class ReplCommands(TapeSession session, TapeAgentRunner runner, SubAgentPool? pool = null)
{
    public const string Prefix = ",";

    public static string Help =>
        """
        ,help                       this list
        ,info                       tape statistics and current phase
        ,anchors                    list anchors (phase boundaries)
        ,view                       show the entries in the current context view
        ,tail [n]                   show the last n entries of the whole tape (default 20)
        ,search <text>              search the whole tape
        ,handoff <phase> [summary]  write a handoff anchor by hand
        ,compact                    summarize the current view into an anchor now
        ,fork [entry-id]            continue on a fork of this tape (default: from its tail)
        ,merge                      merge the current fork's new entries back into its parent, and return to it
        ,tapes                      list session tapes
        ,agents                     list this session's sub-agents (orchestrator mode)
        ,quit                       exit
        """;

    /// <summary>Runs <paramref name="line"/>; returns false when the user asked to quit.</summary>
    public async Task<bool> ExecuteAsync(string line, CancellationToken cancellationToken)
    {
        var trimmed = line.Trim()[Prefix.Length..].Trim();
        var space = trimmed.IndexOf(' ');
        var command = (space < 0 ? trimmed : trimmed[..space]).ToLowerInvariant();
        var argument = space < 0 ? "" : trimmed[(space + 1)..].Trim();
        var err = ConsoleRunObserver.Error;
        var tape = session.Current;

        switch (command)
        {
            case "quit" or "exit" or "q":
                return false;

            case "help" or "?" or "":
                err.WriteLine(Help);
                break;

            case "info":
                {
                    var entries = await tape.ReadAsync(cancellationToken).ConfigureAwait(false);
                    var view = ViewAssembler.Assemble(entries);
                    var parent = await tape.GetForkParentAsync(cancellationToken).ConfigureAwait(false);
                    err.MarkupLine(
                        $"tape [bold]{Markup.Escape(tape.Name)}[/]{(parent is null ? "" : $" (fork of {Markup.Escape(parent)})")} · " +
                        $"{entries.Count} entries · {entries.Count(e => e.Kind == TapeEntryKinds.Anchor)} anchors · " +
                        $"phase [bold]{Markup.Escape(view.Phase)}[/] · {view.Entries.Count} entries in view · ~{view.EstimatedTokens} tokens");
                    break;
                }

            case "anchors":
                foreach (var anchor in (await tape.ReadAsync(cancellationToken).ConfigureAwait(false)).Where(e => e.Kind == TapeEntryKinds.Anchor))
                {
                    err.MarkupLine($"[blue]#{anchor.Id}[/] {Markup.Escape(TapeProjection.DescribeAnchor(anchor))} [grey]{anchor.Date:u}[/]");
                }

                break;

            case "view":
                {
                    var view = ViewAssembler.Assemble(await tape.ReadAsync(cancellationToken).ConfigureAwait(false));
                    if (view.Anchor is not null)
                    {
                        err.MarkupLine($"[blue]from #{view.Anchor.Id} {Markup.Escape(TapeProjection.DescribeAnchor(view.Anchor))}[/]");
                    }

                    err.WriteLine(ViewAssembler.ToTranscript(view.Entries));
                    break;
                }

            case "tail":
                {
                    var n = int.TryParse(argument, out var parsed) && parsed > 0 ? parsed : 20;
                    var entries = await tape.ReadAsync(cancellationToken).ConfigureAwait(false);
                    err.WriteLine(ViewAssembler.ToTranscript(entries.TakeLast(n)));
                    break;
                }

            case "search" when argument.Length > 0:
                foreach (var entry in (await tape.ReadAsync(cancellationToken).ConfigureAwait(false))
                         .Where(e => TapeProjection.Describe(e).Contains(argument, StringComparison.OrdinalIgnoreCase)))
                {
                    err.MarkupLine($"[blue]#{entry.Id}[/] {Markup.Escape(TapeProjection.Describe(entry))}");
                }

                break;

            case "handoff" when argument.Length > 0:
                {
                    var parts = argument.Split(' ', 2, StringSplitOptions.TrimEntries);
                    var anchor = await tape.HandoffAsync(
                        $"handoff/{parts[0]}",
                        new AnchorState { Phase = parts[0], Summary = parts.Length > 1 ? parts[1] : "", Owner = TapeOrigins.User },
                        cancellationToken).ConfigureAwait(false);
                    err.MarkupLine($"[blue]⚓ anchor #{anchor.Id} '{Markup.Escape(anchor.AnchorName ?? "")}' written[/]");
                    break;
                }

            case "compact":
                {
                    var view = ViewAssembler.Assemble(await tape.ReadAsync(cancellationToken).ConfigureAwait(false));
                    if (view.Entries.Count == 0)
                    {
                        err.MarkupLine("[grey]Nothing to compact: the view is empty.[/]");
                        break;
                    }

                    var anchor = await runner.CompactAsync(tape, view, cancellationToken).ConfigureAwait(false);
                    err.MarkupLine($"[blue]⚓ compacted into anchor #{anchor.Id}[/]");
                    err.WriteLine(TapeProjection.DescribeAnchor(anchor));
                    break;
                }

            case "fork":
                {
                    long? at = long.TryParse(argument.TrimStart('#'), out var id) ? id : null;
                    session.Current = await tape.ForkAsync(at, cancellationToken).ConfigureAwait(false);
                    err.MarkupLine($"[blue]now on fork [bold]{Markup.Escape(session.Current.Name)}[/] (from {Markup.Escape(tape.Name)}{(at is null ? "" : $" #{at}")})[/]");
                    break;
                }

            case "merge":
                {
                    var (parent, merged) = await tape.MergeIntoParentAsync(cancellationToken).ConfigureAwait(false);
                    session.Current = parent;
                    err.MarkupLine($"[blue]merged {merged} entries into [bold]{Markup.Escape(parent.Name)}[/]; now on it[/]");
                    break;
                }

            case "tapes":
                foreach (var name in session.Store.ListTapes())
                {
                    err.MarkupLine(name == tape.Name ? $"[bold]* {Markup.Escape(name)}[/]" : $"  {Markup.Escape(name)}");
                }

                break;

            case "agents":
                if (pool is null)
                {
                    err.MarkupLine("[grey]Not in orchestrator mode (TapeAgent:Orchestrate is off): there are no sub-agents.[/]");
                    break;
                }

                foreach (var agent in pool.List())
                {
                    err.MarkupLine(
                        $"[magenta]{Markup.Escape(agent.Id)}[/] {Markup.Escape(agent.Name)} · {agent.State} · {agent.Turns} turn(s) · " +
                        (agent.Agent.Length > 0 ? $"external agent {Markup.Escape(agent.Agent)}" : $"{Markup.Escape(agent.Provider)} · tape {Markup.Escape(agent.Tape)}") +
                        (agent.Model.Length > 0 ? $" · model {Markup.Escape(agent.Model)}" : ""));
                }

                if (pool.List().Count == 0)
                {
                    err.MarkupLine("[grey]No sub-agents yet.[/]");
                }

                if (pool.RemoteAgents.Count > 0)
                {
                    err.MarkupLine($"[grey]External agents: {Markup.Escape(string.Join(", ", pool.RemoteAgents.Select(a => a.Name)))}[/]");
                }

                break;

            default:
                err.MarkupLine($"[red]Unknown command '{Markup.Escape(line.Trim())}'.[/] Type ,help.");
                break;
        }

        return true;
    }
}