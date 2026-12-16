using RedStar.Forge.Workspace;
using RedStar.UnitTest.Forge.Fakes;

namespace RedStar.UnitTest.Forge;

public sealed class WorkspaceRootTests
{
    [Fact]
    public void Resolve_RelativePath_StaysInsideRoot()
    {
        using var ws = new TempWorkspace();

        var full = ws.Root.Resolve("src/a.cs");

        Assert.Equal(Path.Combine(ws.Root.Root, "src", "a.cs"), full);
        Assert.Equal("src/a.cs", ws.Root.ToRelative(full));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside.txt")]
    [InlineData("src/../../outside.txt")]
    public void Resolve_Escapes_AreRejected(string path)
    {
        using var ws = new TempWorkspace();

        var ex = Assert.Throws<ArgumentException>(() => ws.Root.Resolve(path));
        Assert.Contains("outside the workspace", ex.Message);
    }

    [Fact]
    public void Resolve_AbsolutePathOutside_IsRejected()
    {
        using var ws = new TempWorkspace();

        Assert.Throws<ArgumentException>(() => ws.Root.Resolve(Path.GetTempPath()));
    }

    [Fact]
    public void Resolve_SiblingWithSharedPrefix_IsRejected()
    {
        using var ws = new TempWorkspace();
        var sibling = ws.Root.Root + "-evil";

        Assert.Throws<ArgumentException>(() => ws.Root.Resolve(Path.Combine(sibling, "x.txt")));
    }

    [Fact]
    public void Resolve_BlankPath_IsTheRoot()
    {
        using var ws = new TempWorkspace();

        Assert.Equal(ws.Root.Root, ws.Root.Resolve(""));
        Assert.Equal(".", ws.Root.ToRelative(ws.Root.Root));
    }

    [Fact]
    public void Resolve_SymlinkPointingOutside_IsRejected()
    {
        using var ws = new TempWorkspace();
        using var outside = new TempWorkspace();
        outside.Write("secret.txt", "s3cret");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(ws.Path, "link"), outside.Path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Creating symlinks needs privileges on some Windows setups; nothing to test there.
        }

        var error = Assert.Throws<ArgumentException>(() => ws.Root.Resolve("link/secret.txt"));
        Assert.Contains("link", error.Message);
    }

    [Theory]
    [InlineData("src/bin/Debug/a.dll", true)]
    [InlineData("node_modules/x/index.js", true)]
    [InlineData(".git/config", true)]
    [InlineData("src/binary.cs", false)]
    public void IsIgnored_MatchesWholeSegments(string path, bool expected) =>
        Assert.Equal(expected, WorkspaceRoot.IsIgnored(path));

    [Fact]
    public void Constructor_MissingDirectory_Throws() =>
        Assert.Throws<ArgumentException>(() => new WorkspaceRoot(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
}