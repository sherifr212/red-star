using RedStar.Forge.Workspace;

namespace RedStar.UnitTest.Forge.Fakes;

/// <summary>A throwaway directory under the system temp folder, deleted on dispose.</summary>
internal sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "redstar-forge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
        Root = new WorkspaceRoot(Path);
    }

    public string Path { get; }

    public WorkspaceRoot Root { get; }

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public string Read(string relative) => File.ReadAllText(System.IO.Path.Combine(Path, relative));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}