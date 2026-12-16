using System.Text;

using Microsoft.Extensions.AI;

using RedStar.Forge.Policy;
using RedStar.Forge.Workspace;

namespace RedStar.Forge.Tools;

/// <summary><c>read_file</c>: a file's lines, numbered, with an optional window.</summary>
internal sealed class ReadFileTool(WorkspaceRoot workspace, ToolLimits limits) : IForgeTool
{
    public const string ToolName = "read_file";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Read;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "Read a text file in the workspace. Returns numbered lines ('<n>\\t<text>'). Use offset/limit to page through large files.",
        ToolSchema.Object(
            new ToolParameter("path", "string", "File path, relative to the workspace root.", Required: true),
            new ToolParameter("offset", "integer", "1-based line to start at. Default 1."),
            new ToolParameter("limit", "integer", $"Maximum lines to return. Default {limits.MaxReadLines}.")));

    public string Summarize(ToolArguments args) => $"read {args.GetString("path")}";

    public async Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = workspace.Resolve(args.RequireString("path"));
        if (!File.Exists(path))
        {
            return ToolOutcome.Error($"file not found: {workspace.ToRelative(path)}");
        }

        var lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
        var offset = Math.Max(1, args.GetInt("offset") ?? 1);
        var limit = Math.Clamp(args.GetInt("limit") ?? limits.MaxReadLines, 1, Math.Max(1, limits.MaxReadLines * 5));
        if (lines.Length == 0)
        {
            return new ToolOutcome("(empty file)");
        }

        if (offset > lines.Length)
        {
            return ToolOutcome.Error($"offset {offset} is past the end of the file ({lines.Length} lines).");
        }

        var end = Math.Min(lines.Length, offset - 1 + limit);
        var width = end.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        var text = new StringBuilder();
        for (var i = offset - 1; i < end; i++)
        {
            text.Append((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(width)).Append('\t').AppendLine(lines[i]);
        }

        if (end < lines.Length)
        {
            text.Append("… (").Append(lines.Length - end).Append(" more lines; continue with offset=").Append(end + 1).AppendLine(")");
        }

        return new ToolOutcome(OutputLimiter.Limit(text.ToString(), limits.MaxOutputChars));
    }
}

/// <summary><c>write_file</c>: create or overwrite a file (parent directories are created).</summary>
internal sealed class WriteFileTool(WorkspaceRoot workspace) : IForgeTool
{
    public const string ToolName = "write_file";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Write;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "Create a file, or overwrite it entirely, with the given content. Prefer edit_file for changes to existing files.",
        ToolSchema.Object(
            new ToolParameter("path", "string", "File path, relative to the workspace root.", Required: true),
            new ToolParameter("content", "string", "The complete new file content.", Required: true)));

    public string Summarize(ToolArguments args) =>
        $"write {args.GetString("path")} ({(args.GetString("content") ?? "").Length} chars)";

    public async Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = workspace.Resolve(args.RequireString("path"));
        var content = args.GetString("content") ?? throw new ArgumentException("'content' is required.");
        if (Directory.Exists(path))
        {
            return ToolOutcome.Error($"{workspace.ToRelative(path)} is a directory.");
        }

        var existed = File.Exists(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        return new ToolOutcome($"{(existed ? "overwrote" : "created")} {workspace.ToRelative(path)} ({content.Length} chars)");
    }
}

/// <summary>
/// <c>edit_file</c>: exact string replacement. The old text must match exactly once unless <c>replace_all</c> is
/// set, so an ambiguous edit fails loudly instead of changing the wrong place.
/// </summary>
internal sealed class EditFileTool(WorkspaceRoot workspace) : IForgeTool
{
    public const string ToolName = "edit_file";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Write;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "Replace exact text in a file. old_string must match the file exactly (including whitespace) and be unique, " +
        "unless replace_all is true. Read the file first.",
        ToolSchema.Object(
            new ToolParameter("path", "string", "File path, relative to the workspace root.", Required: true),
            new ToolParameter("old_string", "string", "The exact text to replace.", Required: true),
            new ToolParameter("new_string", "string", "The replacement text (may be empty).", Required: true),
            new ToolParameter("replace_all", "boolean", "Replace every occurrence instead of requiring a unique match.")));

    public string Summarize(ToolArguments args) =>
        $"edit {args.GetString("path")}: \"{OutputLimiter.Shorten(args.GetString("old_string") ?? "", 60)}\" → " +
        $"\"{OutputLimiter.Shorten(args.GetString("new_string") ?? "", 60)}\"";

    public async Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = workspace.Resolve(args.RequireString("path"));
        var oldText = args.RequireString("old_string");
        var newText = args.GetString("new_string") ?? "";
        var replaceAll = args.GetBool("replace_all");
        var relative = workspace.ToRelative(path);

        if (!File.Exists(path))
        {
            return ToolOutcome.Error($"file not found: {relative}");
        }

        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return ToolOutcome.Error("old_string and new_string are identical.");
        }

        var content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var count = CountOccurrences(content, oldText);
        if (count == 0)
        {
            return ToolOutcome.Error($"old_string was not found in {relative}. Re-read the file and match it exactly.");
        }

        if (count > 1 && !replaceAll)
        {
            return ToolOutcome.Error(
                $"old_string occurs {count} times in {relative}. Add surrounding context to make it unique, or set replace_all.");
        }

        var updated = replaceAll
            ? content.Replace(oldText, newText, StringComparison.Ordinal)
            : string.Concat(content.AsSpan(0, content.IndexOf(oldText, StringComparison.Ordinal)), newText,
                content.AsSpan(content.IndexOf(oldText, StringComparison.Ordinal) + oldText.Length));

        await File.WriteAllTextAsync(path, updated, cancellationToken).ConfigureAwait(false);
        return new ToolOutcome($"edited {relative}: {count} replacement{(count == 1 ? "" : "s")}");
    }

    internal static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}