using RedStar.Forge.Policy;
using RedStar.Forge.Runtime;
using RedStar.Forge.Tools;

using Spectre.Console;

namespace RedStar.Forge.Terminal;

/// <summary>
/// Streams a run to the terminal. The answer goes to stdout; reasoning (dimmed), tool markers, approvals and
/// errors go to stderr, so <c>redstar-forge -p ... &gt; report.txt</c> captures only the report.
/// </summary>
internal sealed class ConsoleForgeObserver(bool showReasoning) : IForgeObserver
{
    private static readonly IAnsiConsole Err = CreateErrorConsole();

    private bool _inReasoning;
    private bool _wroteText;

    public static IAnsiConsole Error => Err;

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

    public void OnStepFinished(int step) => EndReasoning();

    public void OnToolCall(ForgeToolCall call, string summary, ToolRisk risk)
    {
        EndLine();
        var color = risk switch { ToolRisk.Read => "grey", ToolRisk.Write => "yellow", _ => "red" };
        Err.MarkupLine($"[{color}]● {Markup.Escape(call.Name)}[/] {Markup.Escape(OutputLimiter.Shorten(summary, 160))}");
    }

    public void OnToolDenied(ForgeToolCall call, string reason) =>
        Err.MarkupLine($"[red]  ✗ refused:[/] [grey]{Markup.Escape(reason)}[/]");

    public void OnToolResult(ForgeToolCall call, ToolOutcome outcome)
    {
        var color = outcome.IsError ? "red" : "green";
        var firstLine = outcome.Output.Split('\n', 2)[0];
        Err.MarkupLine($"[{color}]  ⎿ {Markup.Escape(OutputLimiter.Shorten(firstLine, 150))}[/]");
    }

    /// <summary>
    /// The stderr console. When stderr is redirected (CI, pipes, a parent process), Spectre can see a width of 0 and
    /// render every line as a lone ellipsis, so a fixed width is set: errors must stay readable in headless runs.
    /// </summary>
    private static IAnsiConsole CreateErrorConsole()
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(System.Console.Error) });
        if (System.Console.IsErrorRedirected)
        {
            console.Profile.Width = 160;
        }

        return console;
    }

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
}