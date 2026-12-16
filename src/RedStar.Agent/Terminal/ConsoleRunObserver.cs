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
/// <remarks>
/// A model may write text in the same step as tool calls ("I'll delegate this first ..."), and the runner only
/// learns that the step had tool calls once it ends. On a terminal that narration is streamed like any text. When
/// stdout is redirected (<c>redstar-agent -p ... &gt; answer.txt</c>), text is held until the step ends instead: a
/// step with tool calls sends it to stderr as narration, so the file gets only the final answer. An orchestrator,
/// whose every turn is several tool steps, would otherwise fill the file with its plan.
/// </remarks>
internal sealed class ConsoleRunObserver : IRunObserver
{
    private static readonly IAnsiConsole Err = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(System.Console.Error) });

    private static readonly Lock LogLock = new();

    private readonly bool _showReasoning;
    private readonly TextWriter? _answerOverride;
    private readonly bool _holdText;
    private readonly System.Text.StringBuilder _held = new();
    private bool _inReasoning;
    private bool _wroteText;

    /// <param name="showReasoning">Print the reasoning trace (dimmed, on stderr).</param>
    /// <param name="answer">Where answer text goes; null means stdout.</param>
    /// <param name="holdText">Hold each step's text until the step ends (see remarks); null means "when stdout is redirected".</param>
    public ConsoleRunObserver(bool showReasoning, TextWriter? answer = null, bool? holdText = null)
    {
        _showReasoning = showReasoning;
        _answerOverride = answer;
        _holdText = holdText ?? System.Console.IsOutputRedirected;
    }

    // Resolved per use, not captured: the worker command points Console.Out elsewhere after startup.
    private TextWriter Answer => _answerOverride ?? System.Console.Out;

    public static IAnsiConsole Error => Err;

    /// <summary>
    /// One-line sub-agent lifecycle markers (started, replied, failed, closed). Called from the sub-agents' own
    /// tasks, possibly concurrently, hence the lock.
    /// </summary>
    public static void SubAgentLog(string text)
    {
        lock (LogLock)
        {
            Err.MarkupLine($"[magenta]⇄ {Markup.Escape(text)}[/]");
        }
    }

    public void OnStepStarted(int step, TapeView view)
    {
        if (step > 1)
        {
            Err.MarkupLine($"[grey]· step {step} · phase {Markup.Escape(view.Phase)} · ~{view.EstimatedTokens} tokens in view[/]");
        }
    }

    public void OnReasoningDelta(string text)
    {
        if (!_showReasoning)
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
        if (_holdText)
        {
            _held.Append(text);
            return;
        }

        Answer.Write(text);
        _wroteText = true;
    }

    public void OnToolCall(RecordedToolCall call)
    {
        if (_held.Length > 0)
        {
            // Text from a step that called tools is narration, not the answer.
            Err.MarkupLine($"[grey]{Markup.Escape(_held.ToString().Trim())}[/]");
            _held.Clear();
        }

        EndLine();
        Err.MarkupLine($"[yellow]→ {Markup.Escape(call.Name)}[/] [grey]{Markup.Escape(Shorten(call.Arguments.GetRawText(), 160))}[/]");
    }

    public void OnToolProgress(RecordedToolCall call, string text) => Err.Markup($"[grey]{Markup.Escape(text)}[/]");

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

    /// <summary>Ends the current output line, if anything was written on it, first releasing held answer text.</summary>
    public void EndLine()
    {
        EndReasoning();
        if (_held.Length > 0)
        {
            Answer.Write(_held.ToString());
            _held.Clear();
            _wroteText = true;
        }

        if (_wroteText)
        {
            Answer.WriteLine();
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