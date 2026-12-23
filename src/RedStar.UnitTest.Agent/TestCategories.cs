using System.Reflection;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// The agent tests' subgroups, one xUnit <c>Category</c> trait per test class. Run one group with
/// <c>dotnet test RedStar.Agent.slnx --filter "Category=Orchestration"</c> (or <c>test-agent.cmd Orchestration</c>).
/// </summary>
/// <remarks>
/// A category names the area of <c>RedStar.Agent</c> under test and mostly follows its source folders, so the group
/// to run after a change is the folder that changed. The one exception is <see cref="Configuration"/>, which also
/// takes <c>ProviderAgentBuilder</c> (in <c>Runtime/</c>): provider selection and routing are a configuration
/// concern, and the loop tests in <see cref="Runtime"/> never touch them. <see cref="CategoryConventionTests"/>
/// fails when a test class has no category or one that isn't listed here.
/// </remarks>
internal static class TestCategories
{
    /// <summary>The trait name used with <see cref="TraitAttribute"/>.</summary>
    public const string Name = "Category";

    /// <summary><c>Tapes/</c>: the store, handoff, correction, repair, fork and merge.</summary>
    public const string Tapes = "Tapes";

    /// <summary><c>Context/</c>: view assembly from the tape.</summary>
    public const string Context = "Context";

    /// <summary><c>Runtime/</c>: the tape-agent loop and compaction.</summary>
    public const string Runtime = "Runtime";

    /// <summary><c>Orchestration/</c> and the <c>subagent_*</c> tools: workers, the pool, A2A, external agents.</summary>
    public const string Orchestration = "Orchestration";

    /// <summary>The workspace tools: confinement, the file tools, the shell.</summary>
    public const string Tools = "Tools";

    /// <summary>The run UI: the AG-UI event bridge and host.</summary>
    public const string AgUi = "AgUi";

    /// <summary><c>Meetings/</c>: the owner's rules, invitations, captions, notes, and the Teams page in a real browser.</summary>
    public const string Meetings = "Meetings";

    /// <summary><c>Terminal/</c>: console rendering.</summary>
    public const string Terminal = "Terminal";

    /// <summary><c>Configuration/</c> plus provider routing: options, tracked config files, <c>ProviderAgentBuilder</c>.</summary>
    public const string Configuration = "Configuration";

    /// <summary>Checks on the test project itself.</summary>
    public const string Conventions = "Conventions";

    /// <summary>
    /// The real <c>redstar-agent</c> executable as a user runs it: orchestrator and worker processes, loopback sockets,
    /// A2A over HTTP, tapes on disk, the Kilo provider against a scripted model endpoint. Deterministic, but slower.
    /// </summary>
    public const string Processes = "Processes";

    /// <summary>
    /// The real <c>claude</c> CLI: Claude Code as a sub-agent, and Claude behind the model endpoint of a real
    /// orchestration. Skipped when <c>claude</c> is not on PATH, cannot answer, or <c>REDSTAR_CLAUDE_TESTS=0</c>.
    /// </summary>
    public const string Claude = "Claude";

    public static IReadOnlyList<string> All { get; } =
        [Tapes, Context, Runtime, Orchestration, Tools, AgUi, Meetings, Terminal, Configuration, Conventions, Processes, Claude];
}

[Trait(TestCategories.Name, TestCategories.Conventions)]
public sealed class CategoryConventionTests
{
    [Fact]
    public void EveryTestClass_HasExactlyOneKnownCategory()
    {
        var testClasses = typeof(CategoryConventionTests).Assembly.GetTypes()
            .Where(t => t.GetMethods().Any(m => m.GetCustomAttributes<FactAttribute>(inherit: true).Any()));

        var problems = testClasses
            .Select(t => (Type: t, Categories: Categories(t)))
            .Where(c => c.Categories.Count != 1 || !TestCategories.All.Contains(c.Categories[0]))
            .Select(c => $"{c.Type.Name}: [{string.Join(", ", c.Categories)}]")
            .ToList();

        Assert.True(problems.Count == 0, "Each test class needs exactly one [Trait(TestCategories.Name, TestCategories.X)]: " + string.Join("; ", problems));
    }

    /// <summary>The class's <c>Category</c> trait values. xUnit 2's <see cref="TraitAttribute"/> doesn't expose its
    /// arguments, so they are read from the attribute metadata.</summary>
    private static List<string> Categories(Type type) =>
    [
        .. type.GetCustomAttributesData()
            .Where(d => d.AttributeType == typeof(TraitAttribute) && d.ConstructorArguments[0].Value as string == TestCategories.Name)
            .Select(d => d.ConstructorArguments[1].Value as string ?? ""),
    ];
}
