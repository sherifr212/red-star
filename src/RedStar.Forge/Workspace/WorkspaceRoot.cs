namespace RedStar.Forge.Workspace;

/// <summary>
/// The directory the harness works in, and the containment check every file tool goes through. A path the model
/// passes (relative to the root, or absolute) is resolved and accepted only if it stays inside the root.
/// </summary>
/// <remarks>
/// Containment is checked on the normalized full path (so <c>..</c> can't escape) and again on every existing
/// symlink along the path (so a link inside the workspace that points outside it can't be followed). It covers the
/// file tools only: <c>run_command</c> runs an arbitrary shell, which is why it carries the Execute risk and is
/// gated by the permission policy rather than by this class.
/// </remarks>
internal sealed class WorkspaceRoot
{
    /// <summary>Directories search tools skip: VCS metadata, build output and package caches.</summary>
    public static IReadOnlySet<string> IgnoredDirectories { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "__pycache__", ".venv", "venv",
        "target", "dist", "build", ".next", ".cache",
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public WorkspaceRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(full))
        {
            throw new ArgumentException($"Workspace directory '{full}' does not exist.");
        }

        // Resolve a root that is itself a link, so containment compares real locations.
        var info = new DirectoryInfo(full);
        Root = info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target
            ? Path.TrimEndingDirectorySeparator(target.FullName)
            : full;
    }

    /// <summary>The absolute, normalized workspace root (no trailing separator).</summary>
    public string Root { get; }

    /// <summary>
    /// Resolves <paramref name="path"/> (relative to the root, or absolute) to a full path inside the workspace.
    /// Throws <see cref="ArgumentException"/> if it would leave the workspace.
    /// </summary>
    public string Resolve(string? path)
    {
        var candidate = string.IsNullOrWhiteSpace(path) ? "." : path.Trim();
        var full = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(Root, candidate)));

        if (!IsInside(full))
        {
            throw new ArgumentException($"Path '{candidate}' is outside the workspace ({Root}).");
        }

        EnsureNoEscapingLinks(full, candidate);
        return full;
    }

    /// <summary>The workspace-relative form of a full path, with forward slashes (what tools report back).</summary>
    public string ToRelative(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath);
        return relative == "." ? "." : relative.Replace('\\', '/');
    }

    public bool IsInside(string fullPath) =>
        string.Equals(fullPath, Root, PathComparison)
        || (fullPath.StartsWith(Root, PathComparison)
            && fullPath.Length > Root.Length
            && (fullPath[Root.Length] == Path.DirectorySeparatorChar || fullPath[Root.Length] == Path.AltDirectorySeparatorChar));

    /// <summary>True when any segment of the workspace-relative path is an ignored directory.</summary>
    public static bool IsIgnored(string relativePath) =>
        relativePath.Split('/', '\\').Any(IgnoredDirectories.Contains);

    private void EnsureNoEscapingLinks(string full, string original)
    {
        // Walk from the target up to (not including) the root; each existing link must land inside the root.
        for (var current = full; current is not null && !string.Equals(current, Root, PathComparison);
             current = Path.GetDirectoryName(current))
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.LinkTarget is null)
            {
                continue;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || !IsInside(Path.TrimEndingDirectorySeparator(target.FullName)))
            {
                throw new ArgumentException($"Path '{original}' goes through a link that points outside the workspace.");
            }
        }
    }
}