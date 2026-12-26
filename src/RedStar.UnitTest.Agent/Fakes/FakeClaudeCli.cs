using System.Text.Json;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>
/// A stand-in <c>claude</c> executable (a <c>.cmd</c> on Windows, like npm's shim; a shell script elsewhere), so the
/// process tests cross the real process boundary: arguments, stdin, stream-json, exit code. It saves each request and
/// answers with the first rule whose marker the request contains.
/// </summary>
internal sealed class FakeClaudeCli
{
    private readonly string _folder = AgentBuild.NewTempFolder("fake-claude");

    /// <param name="rules">Marker (plain ASCII without quotes) and the text Claude answers with. The last one is the
    /// fallback and its marker is ignored.</param>
    public FakeClaudeCli(params (string Marker, string Answer)[] rules)
        : this(rules, Lines)
    {
    }

    private FakeClaudeCli((string Marker, string Answer)[] rules, Func<string, string> lines)
    {
        for (var i = 0; i < rules.Length; i++)
        {
            File.WriteAllText(System.IO.Path.Combine(_folder, $"answer{i}.jsonl"), lines(rules[i].Answer));
        }

        var last = rules.Length - 1;
        if (OperatingSystem.IsWindows())
        {
            Path = System.IO.Path.Combine(_folder, "claude.cmd");
            var tests = rules.Take(last).Select((r, i) => $"findstr /C:\"{r.Marker}\" \"%IN%\" >nul && (type \"%~dp0answer{i}.jsonl\" & exit /b 0)");
            File.WriteAllLines(Path,
            [
                "@echo off", "setlocal", "set N=0", ":next", "set /a N+=1 >nul", "mkdir \"%~dp0taken%N%\" 2>nul || goto next", // atomic, so concurrent runs never share a file
                "set \"IN=%~dp0request-%N%.txt\"", "findstr \"^\" > \"%IN%\"",
                "echo %*> \"%IN%.args\"", .. tests, $"type \"%~dp0answer{last}.jsonl\"", "exit /b 0",
            ]);
        }
        else
        {
            Path = System.IO.Path.Combine(_folder, "claude");
            var tests = rules.Take(last).Select((r, i) => $"grep -qF '{r.Marker}' \"$in\" && {{ cat \"$dir/answer{i}.jsonl\"; exit 0; }}");
            File.WriteAllText(Path, string.Join('\n',
            [
                "#!/bin/sh", "dir=$(dirname \"$0\")", "in=\"$dir/request-$$.txt\"", "cat > \"$in\"",
                "echo \"$@\" > \"$in.args\"", .. tests, $"cat \"$dir/answer{last}.jsonl\"", "",
            ]));
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>One that answers every request as <c>claude</c> does when nobody is signed in (as seen from 2.1.358).</summary>
    public static FakeClaudeCli SignedOut() => new(
        [("", "Not logged in · Please run /login")],
        text => JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = true, result = text }) + "\n");

    public string Path { get; }

    /// <summary>The requests received on stdin, with the arguments each came with.</summary>
    public IReadOnlyList<(string Request, string Arguments)> Requests =>
        [.. Directory.GetFiles(_folder, "request-*.txt").Select(f => (File.ReadAllText(f), File.ReadAllText(f + ".args")))];

    private static string Lines(string answer) =>
        JsonSerializer.Serialize(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text = answer } } }) +
        "\n" + JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = answer }) + "\n";
}
