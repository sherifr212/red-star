namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>A test that needs the installed Edge.</summary>
internal sealed class EdgeFactAttribute : FactAttribute
{
    public EdgeFactAttribute()
    {
        var installed = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Any(f => File.Exists(Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Edge", "Application", "msedge.exe")));
        if (!installed)
        {
            Skip = "Microsoft Edge is not installed.";
        }
    }
}
