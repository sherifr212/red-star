namespace RedStar.Agent.Tools;

/// <summary>
/// The one folder an agent run may touch: the directory <c>redstar-agent</c> was started in (its working directory),
/// and everything nested in it. Every path a workspace tool takes is resolved here, and anything that would reach
/// outside is refused.
/// </summary>
/// <remarks>
/// <para>The orchestrator and its local sub-agents share the workspace: a worker process is started in the
/// orchestrator's working directory, so what one writes the other can read. The Claude Code sub-agent is started in
/// it too (<c>AgentCommand.ClaudeCode</c> refuses a <c>TapeAgent:ClaudeCode:WorkingDirectory</c> outside it).</para>
/// <para>The checks follow MAF's <c>FileSystemAgentFileStore</c> (which is experimental in MAF 1.29, so it is not used
/// directly): a path is resolved against the root and must stay under it, and no existing segment between the root
/// and the target may be a symbolic link or junction, which could point anywhere. <c>.git</c> is readable but never
/// writable, so no tool can rewrite history or hooks.</para>
/// </remarks>
internal sealed class Workspace
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly char[] Separators = ['/', '\\'];

    /// <param name="root">The workspace folder; must exist.</param>
    public Workspace(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(Root))
        {
            throw new ArgumentException($"The workspace '{Root}' does not exist.");
        }
    }

    /// <summary>The workspace's full path, without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>Whether <paramref name="path"/> (absolute, or relative to the root) is the root or inside it.</summary>
    public bool Contains(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));
        return IsInside(Path.TrimEndingDirectorySeparator(full));
    }

    /// <summary>
    /// The full path for <paramref name="path"/> (relative to the root, or absolute inside it); the root for an empty
    /// path. Throws <see cref="ArgumentException"/> for anything outside the workspace, through a link, or (when
    /// <paramref name="forWrite"/>) inside <c>.git</c>.
    /// </summary>
    public string Resolve(string? path, bool forWrite = false)
    {
        var raw = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(Root, raw)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"'{path}' is not a valid path: {ex.Message}");
        }

        if (!IsInside(full))
        {
            throw new ArgumentException(
                $"'{path}' is outside the workspace. Only {Root} and what is inside it may be used; give a path relative to it.");
        }

        var current = Root;
        foreach (var segment in Relative(full).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            current = Path.Combine(current, segment);
            if (!Path.Exists(current))
            {
                break; // the rest doesn't exist yet (a file about to be written): nothing to follow
            }

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException($"'{path}' goes through a link ({Relative(current)}), which could lead outside the workspace.");
            }
        }

        if (forWrite && IsGitPath(full))
        {
            throw new ArgumentException($"'{path}' is inside .git, which tools may read but never change.");
        }

        return full;
    }

    /// <summary><paramref name="fullPath"/> relative to the root, with forward slashes; "." for the root.</summary>
    public string Relative(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath).Replace('\\', '/');
        return relative.Length == 0 ? "." : relative;
    }

    private bool IsGitPath(string full)
    {
        var relative = Relative(full);
        return relative.Equals(".git", PathComparison) || relative.StartsWith(".git/", PathComparison);
    }

    private bool IsInside(string full) =>
        string.Equals(full, Root, PathComparison)
        || full.StartsWith(Root + Path.DirectorySeparatorChar, PathComparison)
        || (Root.EndsWith(Path.DirectorySeparatorChar) && full.StartsWith(Root, PathComparison)); // a drive root such as C:\
}
