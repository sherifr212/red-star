using RedStar.Forge.Policy;

using Spectre.Console;

namespace RedStar.Forge.Terminal;

/// <summary>
/// Asks on the terminal: <c>y</c> allow once, <c>a</c> allow this tool for the session, anything else denies.
/// Reads stdin directly; when stdin is redirected (no one to ask) every gated call is denied.
/// </summary>
internal sealed class ConsoleApprovalGate : IApprovalGate
{
    public Task<ApprovalAnswer> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        var err = ConsoleForgeObserver.Error;
        if (System.Console.IsInputRedirected)
        {
            err.MarkupLine("[grey]  (no interactive terminal to ask; denied)[/]");
            return Task.FromResult(ApprovalAnswer.Deny);
        }

        err.Markup($"[bold yellow]  Allow {Markup.Escape(request.ToolName)} ({request.Risk})?[/] [grey][[y]]es / [[a]]lways for this session / [[N]]o:[/] ");
        var answer = System.Console.ReadLine()?.Trim().ToLowerInvariant();
        return Task.FromResult(answer switch
        {
            "y" or "yes" => ApprovalAnswer.Allow,
            "a" or "always" => ApprovalAnswer.AllowToolForSession,
            _ => ApprovalAnswer.Deny,
        });
    }
}