using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>The output of one run of the real <c>redstar-agent</c> executable.</summary>
internal sealed record AgentRun(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// The real, built <c>redstar-agent</c>, copied once per test run into a private folder without any
/// <c>*.local.json</c>, so a developer's local keys and settings never reach a test. Processes started from it read
/// only the tracked <c>appsettings.json</c> plus the environment a test passes.
/// </summary>
internal static class AgentBuild
{
    private static readonly Lazy<string> Folder = new(() => CopyBuild(withConfiguration: true));
    private static readonly Lazy<string> BareFolder = new(() => CopyBuild(withConfiguration: false));

    /// <summary>The isolated copy's apphost (<c>RedStar.Agent.exe</c> on Windows).</summary>
    public static string Executable => InFolder(Folder.Value);

    /// <summary>The same build without any <c>appsettings</c> file, not even the tracked one.</summary>
    public static string ExecutableWithoutConfiguration => InFolder(BareFolder.Value);

    private static string InFolder(string folder) => Path.Combine(folder, OperatingSystem.IsWindows() ? "RedStar.Agent.exe" : "RedStar.Agent");

    /// <summary>A fresh, empty folder under the test run's temp area (tapes, working files).</summary>
    public static string NewTempFolder(string purpose)
    {
        var path = Path.Combine(Path.GetTempPath(), "redstar-tests", purpose + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Settings every test process gets: tapes in <paramref name="tapeDirectory"/>, the session name, and nothing
    /// inherited that would change the run (system prompt, external agents' secrets stay unset).
    /// </summary>
    public static Dictionary<string, string?> BaseEnvironment(string tapeDirectory, string session = "main") => new()
    {
        ["TapeAgent__TapeDirectory"] = tapeDirectory,
        ["TapeAgent__Session"] = session,
        ["TapeAgent__Ephemeral"] = "false",
        ["TapeAgent__Orchestrate"] = "true",
        ["TapeAgent__SystemPrompt"] = "",
        ["TapeAgent__AutoHandoff"] = "false",
        ["TapeAgent__SubAgentIdleTimeoutSeconds"] = "120",
        ["TapeAgent__ClaudeCode__Enabled"] = "false", // only the Claude tests turn the built-in Claude Code sub-agent on
        ["NO_COLOR"] = "1",
    };

    /// <summary>Runs the agent with <paramref name="arguments"/>, optional stdin lines, and the given environment.</summary>
    /// <param name="workingDirectory">Where the agent runs, which is its workspace; null for the build folder.</param>
    /// <param name="executable"><see cref="Executable"/> by default, or <see cref="ExecutableWithoutConfiguration"/>.</param>
    public static async Task<AgentRun> RunAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment, IReadOnlyList<string>? stdinLines = null,
        TimeSpan? timeout = null, string? workingDirectory = null, string? executable = null)
    {
        executable ??= Executable;
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executable)!,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        foreach (var line in stdinLines ?? [])
        {
            await process.StandardInput.WriteLineAsync(line);
        }

        process.StandardInput.Close();
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"redstar-agent did not exit in time. stderr so far:\n{await stderr}");
        }

        return new AgentRun(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>Whether the process with this id is gone (or was reused by an unrelated program since).</summary>
    public static bool HasExited(int pid, DateTime? startedBefore = null)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || (startedBefore is { } t && process.StartTime > t);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Waits up to <paramref name="within"/> for every process in <paramref name="pids"/> to exit.</summary>
    public static async Task<bool> AllExitAsync(IEnumerable<int> pids, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        var started = DateTime.Now;
        while (pids.Any(pid => !HasExited(pid, started)))
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(100);
        }

        return true;
    }

    /// <summary>Best effort: removes folders earlier runs left behind (a copy of the build is ~30 MB).</summary>
    private static void PruneOldRuns()
    {
        var root = Path.Combine(Path.GetTempPath(), "redstar-tests");
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddHours(-2))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use by a concurrent run, or locked: leave it for next time.
            }
        }
    }

    private static string CopyBuild(bool withConfiguration)
    {
        var source = typeof(AgentBuild).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "RedStarAgentBuildDirectory").Value!;
        source = Path.GetFullPath(source);
        if (!File.Exists(Path.Combine(source, "RedStar.Agent.dll")))
        {
            throw new InvalidOperationException($"redstar-agent is not built in '{source}'. Build src/RedStar.Agent first.");
        }

        PruneOldRuns();
        var target = NewTempFolder("agent-build");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.EndsWith(".local.json", StringComparison.OrdinalIgnoreCase))
            {
                continue; // a developer's keys and settings stay out of tests
            }

            if (!withConfiguration && relative.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.StartsWith(".playwright", StringComparison.Ordinal))
            {
                continue; // the browser driver (~100 MB), which no process test uses
            }

            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        return target;
    }
}
