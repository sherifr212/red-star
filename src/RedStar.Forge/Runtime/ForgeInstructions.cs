using System.Text;

using RedStar.Forge.Policy;
using RedStar.Forge.Tools;
using RedStar.Forge.Workspace;

namespace RedStar.Forge.Runtime;

/// <summary>
/// Builds the system instructions: the harness's working rules, the facts of this workspace (root, OS, shell,
/// permission mode), and the project's own agent guidance (<c>AGENTS.md</c>, else <c>CLAUDE.md</c>, at the root).
/// </summary>
internal static class ForgeInstructions
{
    /// <summary>Project memory files, in priority order. Only the first one found is loaded.</summary>
    public static IReadOnlyList<string> MemoryFiles { get; } = ["AGENTS.md", "CLAUDE.md"];

    public const int MaxMemoryChars = 24_000;

    private const string Rules = """
        You are RedStar Forge, an autonomous software engineering agent working inside the user's repository.
        You act through tools; your final message is a short report of what you did and what remains.

        Working rules:
        - Explore before you change: use glob, grep, list_dir and read_file to find the relevant code. Never guess at file contents.
        - Make minimal, focused changes that match the surrounding style. Prefer edit_file over rewriting whole files.
        - Read a file before editing it, and copy old_string exactly from what you read.
        - After changing code, verify it: build and run the relevant tests with run_command when you can.
        - If a tool call is refused by the permission policy, do not retry it; adapt or explain what the user must do.
        - Paths are relative to the workspace root. You cannot read or write outside it.
        - Be concise. Do not paste whole files back to the user.
        """;

    public static string Build(WorkspaceRoot workspace, PermissionMode mode, ShellSpec shell, string? extra)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(shell);

        var text = new StringBuilder(Rules).AppendLine()
            .AppendLine("Environment:")
            .Append("- Workspace root: ").AppendLine(workspace.Root)
            .Append("- OS: ").AppendLine(System.Runtime.InteropServices.RuntimeInformation.OSDescription)
            .Append("- Shell for run_command: ").AppendLine(shell.FileName)
            .Append("- Permission mode: ").Append(mode).Append(" (").Append(Describe(mode)).AppendLine(")")
            .Append("- Date: ").AppendLine(DateTimeOffset.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

        if (LoadProjectMemory(workspace) is { } memory)
        {
            text.AppendLine()
                .Append("Project guidance from ").Append(memory.File).AppendLine(" (follow it):")
                .AppendLine("<project-guidance>")
                .AppendLine(memory.Content)
                .AppendLine("</project-guidance>");
        }

        if (!string.IsNullOrWhiteSpace(extra))
        {
            text.AppendLine().AppendLine(extra.Trim());
        }

        return text.ToString();
    }

    internal static (string File, string Content)? LoadProjectMemory(WorkspaceRoot workspace)
    {
        foreach (var name in MemoryFiles)
        {
            var path = Path.Combine(workspace.Root, name);
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path);
                return (name, OutputLimiter.Limit(content, MaxMemoryChars));
            }
        }

        return null;
    }

    private static string Describe(PermissionMode mode) => mode switch
    {
        PermissionMode.ReadOnly => "you may only read; writes and commands are refused",
        PermissionMode.Ask => "reads run; writes and commands need the user's approval",
        PermissionMode.AcceptEdits => "reads and writes run; commands need the user's approval",
        PermissionMode.Auto => "all tools run without approval",
        _ => "",
    };
}