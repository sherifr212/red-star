using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;

using RedStar.Forge.Policy;
using RedStar.Forge.Workspace;

namespace RedStar.Forge.Tools;

/// <summary><c>list_dir</c>: one directory's entries, directories first, marked with a trailing slash.</summary>
internal sealed class ListDirTool(WorkspaceRoot workspace, ToolLimits limits) : IForgeTool
{
    public const string ToolName = "list_dir";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Read;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "List a directory in the workspace (not recursive). Directories end with '/'.",
        ToolSchema.Object(new ToolParameter("path", "string", "Directory, relative to the workspace root. Default '.'.")));

    public string Summarize(ToolArguments args) => $"list {args.GetString("path") ?? "."}";

    public Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = workspace.Resolve(args.GetString("path"));
        if (!Directory.Exists(path))
        {
            return Task.FromResult(ToolOutcome.Error($"directory not found: {workspace.ToRelative(path)}"));
        }

        var dir = new DirectoryInfo(path);
        var entries = dir.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(d => d.Name + "/")
            .Concat(dir.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => $"{f.Name}  ({f.Length} B)"))
            .ToList();

        if (entries.Count == 0)
        {
            return Task.FromResult(new ToolOutcome("(empty directory)"));
        }

        var shown = entries.Take(ToolLimits.MaxListEntries).ToList();
        var text = string.Join('\n', shown);
        if (entries.Count > shown.Count)
        {
            text += $"\n… ({entries.Count - shown.Count} more entries)";
        }

        return Task.FromResult(new ToolOutcome(OutputLimiter.Limit(text, limits.MaxOutputChars)));
    }
}

/// <summary><c>glob</c>: files matching a glob pattern, skipping build output and VCS directories.</summary>
internal sealed class GlobTool(WorkspaceRoot workspace, ToolLimits limits) : IForgeTool
{
    public const string ToolName = "glob";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Read;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "Find files by glob pattern (e.g. '**/*.cs', 'src/**/Program.cs'). Skips .git, bin, obj, node_modules and similar.",
        ToolSchema.Object(
            new ToolParameter("pattern", "string", "Glob pattern relative to path.", Required: true),
            new ToolParameter("path", "string", "Directory to search from, relative to the workspace root. Default '.'.")));

    public string Summarize(ToolArguments args) => $"glob {args.GetString("pattern")} in {args.GetString("path") ?? "."}";

    public Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var pattern = args.RequireString("pattern");
        var basePath = workspace.Resolve(args.GetString("path"));
        if (!Directory.Exists(basePath))
        {
            return Task.FromResult(ToolOutcome.Error($"directory not found: {workspace.ToRelative(basePath)}"));
        }

        var files = WorkspaceFiles.Match(workspace, basePath, pattern).ToList();
        if (files.Count == 0)
        {
            return Task.FromResult(new ToolOutcome("(no matches)"));
        }

        var shown = files.Take(ToolLimits.MaxListEntries).ToList();
        var text = string.Join('\n', shown);
        if (files.Count > shown.Count)
        {
            text += $"\n… ({files.Count - shown.Count} more files; narrow the pattern)";
        }

        return Task.FromResult(new ToolOutcome(OutputLimiter.Limit(text, limits.MaxOutputChars)));
    }
}

/// <summary><c>grep</c>: regex search over file contents, reported as <c>path:line: text</c>.</summary>
internal sealed class GrepTool(WorkspaceRoot workspace, ToolLimits limits) : IForgeTool
{
    public const string ToolName = "grep";

    public string Name => ToolName;

    public ToolRisk Risk => ToolRisk.Read;

    public AITool Declaration { get; } = AIFunctionFactory.CreateDeclaration(
        ToolName,
        "Search file contents with a .NET regular expression. Returns 'path:line: text' for each match. " +
        "Skips binary files, files over 2 MB, and build/VCS directories.",
        ToolSchema.Object(
            new ToolParameter("pattern", "string", "Regular expression.", Required: true),
            new ToolParameter("path", "string", "Directory (or single file) to search, relative to the workspace root. Default '.'."),
            new ToolParameter("glob", "string", "Only search files matching this glob. Default '**/*'."),
            new ToolParameter("ignore_case", "boolean", "Case-insensitive match. Default false.")));

    public string Summarize(ToolArguments args) => $"grep /{args.GetString("pattern")}/ in {args.GetString("path") ?? "."}";

    public async Task<ToolOutcome> InvokeAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var options = RegexOptions.CultureInvariant | (args.GetBool("ignore_case") ? RegexOptions.IgnoreCase : RegexOptions.None);
        Regex regex;
        try
        {
            regex = new Regex(args.RequireString("pattern"), options, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            return ToolOutcome.Error($"invalid regex: {ex.Message}");
        }

        var basePath = workspace.Resolve(args.GetString("path"));
        IEnumerable<string> files = File.Exists(basePath)
            ? [workspace.ToRelative(basePath)]
            : Directory.Exists(basePath)
                ? WorkspaceFiles.Match(workspace, basePath, args.GetString("glob") is { Length: > 0 } g ? g : "**/*")
                : [];

        var text = new StringBuilder();
        var matches = 0;
        foreach (var relative in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = workspace.Resolve(relative);
            if (new FileInfo(full).Length > ToolLimits.MaxSearchFileBytes || await WorkspaceFiles.LooksBinaryAsync(full, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var lineNumber = 0;
            foreach (var line in await File.ReadAllLinesAsync(full, cancellationToken).ConfigureAwait(false))
            {
                lineNumber++;
                bool isMatch;
                try
                {
                    isMatch = regex.IsMatch(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    return ToolOutcome.Error("the regex took too long on a line; simplify it.");
                }

                if (!isMatch)
                {
                    continue;
                }

                text.Append(relative).Append(':').Append(lineNumber).Append(": ").AppendLine(OutputLimiter.Shorten(line.Trim(), 300));
                if (++matches >= ToolLimits.MaxGrepMatches)
                {
                    text.Append("… (stopped at ").Append(ToolLimits.MaxGrepMatches).AppendLine(" matches; narrow the search)");
                    return new ToolOutcome(OutputLimiter.Limit(text.ToString(), limits.MaxOutputChars));
                }
            }
        }

        return new ToolOutcome(matches == 0 ? "(no matches)" : OutputLimiter.Limit(text.ToString(), limits.MaxOutputChars));
    }
}

/// <summary>Shared enumeration for the search tools.</summary>
internal static class WorkspaceFiles
{
    /// <summary>Workspace-relative paths (forward slashes, sorted) under <paramref name="basePath"/> matching <paramref name="pattern"/>.</summary>
    public static IEnumerable<string> Match(WorkspaceRoot workspace, string basePath, string pattern)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(pattern);
        return matcher.GetResultsInFullPath(basePath)
            .Select(workspace.ToRelative)
            .Where(relative => !WorkspaceRoot.IsIgnored(relative))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>A file is treated as binary if its first 8 KB contain a NUL byte.</summary>
    public static async Task<bool> LooksBinaryAsync(string path, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        await using var stream = File.OpenRead(path);
        var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
    }
}