using Microsoft.Extensions.AI;

using RedStar.Forge.Workspace;

namespace RedStar.Forge.Tools;

/// <summary>
/// The tool set offered to the model. An explicit list (the repo's "explicit switches over registries" rule):
/// adding a tool means adding a class and a line here.
/// </summary>
internal sealed class ForgeToolbox
{
    private readonly Dictionary<string, IForgeTool> _byName;

    public ForgeToolbox(IEnumerable<IForgeTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Tools = [.. tools];
        _byName = Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        Declarations = [.. Tools.Select(t => t.Declaration)];
    }

    public IReadOnlyList<IForgeTool> Tools { get; }

    public IReadOnlyList<AITool> Declarations { get; }

    /// <summary>The standard coding tool set over one workspace.</summary>
    public static ForgeToolbox CreateDefault(WorkspaceRoot workspace, ToolLimits limits, ShellSpec shell) => new(
    [
        new ReadFileTool(workspace, limits),
        new ListDirTool(workspace, limits),
        new GlobTool(workspace, limits),
        new GrepTool(workspace, limits),
        new WriteFileTool(workspace),
        new EditFileTool(workspace),
        new RunCommandTool(workspace, limits, shell),
    ]);

    public IForgeTool? Find(string name) => _byName.GetValueOrDefault(name);
}