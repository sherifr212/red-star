using RedStar.Agent.Context;
using RedStar.Agent.Runtime;
using RedStar.Agent.Tapes;
using RedStar.Agent.Tools;

using Spectre.Console;

namespace RedStar.Agent.Terminal;

/// <summary>
/// Streams a run to the terminal: reasoning dimmed, answer text plain, tool calls/results and handoffs as
/// one-line markers. Errors and markers go to stderr so stdout carries only the answer (pipe-friendly).
/// </summary>
internal sealed class ConsoleRunObserver(bool showReasoning) : IRunObserver
{
    private static readonly IAnsiConsole Err = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(System.Console.Error) });

    private bool _inReasoning;
    private bool _wroteText;

    public static IAnsiConsole Error => Err;

    public void OnStepStarted(int step, TapeView view)
    {
        if (step > 1)
        {
            Err.MarkupLine($"[grey]· step {step} · phase {Markup.Escape(view.Phase)} · ~{view.EstimatedTokens} tokens in view[/]");
        }
    }

    public void OnReasoningDelta(string text)
    {
        if (!showReasoning)
        {
            return;
        }

        if (!_inReasoning)
        {
            Err.Markup("[grey italic]thinking: [/]");
            _inReasoning = true;
        }

        Err.Markup($"[grey]{Markup.Escape(text)}[/]");
    }

    public void OnTextDelta(string text)
    {
        EndReasoning();
        System.Console.Out.Write(text);
        _wroteText = true;
    }

    public void OnToolCall(RecordedToolCall call)
    {
        EndLine();
        Err.MarkupLine($"[yellow]→ {Markup.Escape(call.Name)}[/] [grey]{Markup.Escape(Shorten(call.Arguments.GetRawText(), 160))}[/]");
    }

    public void OnToolResult(RecordedToolCall call, ToolOutcome outcome)
    {
        var color = outcome.IsError ? "red" : "green";
        Err.MarkupLine($"[{color}]← {Markup.Escape(call.Name)}[/] [grey]{Markup.Escape(Shorten(outcome.Output, 160))}[/]");
        if (call.Name == TapeTools.Handoff && !outcome.IsError)
        {
            Err.MarkupLine("[blue]⚓ handoff: context now starts from the new anchor[/]");
        }
    }

    public void OnCompacted(TapeEntry anchor, int tokensBefore)
    {
        EndLine();
        Err.MarkupLine(
            $"[blue]⚓ compacted ~{tokensBefore} tokens into anchor #{anchor.Id} '{Markup.Escape(anchor.AnchorName ?? "")}' (history kept on the tape)[/]");
    }

    public void OnStepFinished(int step) => EndReasoning();

    /// <summary>Ends the current output line, if anything was written on it.</summary>
    public void EndLine()
    {
        EndReasoning();
        if (_wroteText)
        {
            System.Console.Out.WriteLine();
            _wroteText = false;
        }
    }

    private void EndReasoning()
    {
        if (_inReasoning)
        {
            Err.WriteLine();
            _inReasoning = false;
        }
    }

    private static string Shorten(string text, int max)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}