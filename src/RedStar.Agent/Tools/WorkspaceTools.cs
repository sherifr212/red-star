using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

using RedStar.Agent.Configuration;
using RedStar.Base;

namespace RedStar.Agent.Tools;

/// <summary>
/// The basic tool set for real work in the <see cref="Workspace"/>: list, read, search, write and edit files, and run
/// a shell command. There is deliberately no web tool: web work is delegated to the Claude Code sub-agent.
/// </summary>
/// <remarks>
/// <para>Like the tape tools these are declarations only: <see cref="TapeTools"/> dispatches calls here, so each call
/// and its result are an ordinary tool call / tool result pair on the caller's tape, and the runner keeps the loop.</para>
/// <para><b>Who gets which.</b> The orchestrator and a solo agent get every tool in <c>TapeAgent:Tools:Available</c>.
/// A local sub-agent gets only the tools its orchestrator granted when it spawned it (the brief's <c>tools</c>),
/// fixed for its life. Approvals are not implemented yet: every granted call runs (bypass mode).</para>
/// <para><b>Stale edits.</b> A file can only be edited or overwritten after this agent has read or written it, and
/// only if it hasn't changed since: parallel sub-agents share the workspace, and an edit based on an outdated read
/// would silently undo someone else's change. The check fails the call with a request to read again.</para>
/// </remarks>
internal sealed class WorkspaceTools
{
    public const string List = "fs_list";
    public const string Read = "fs_read";
    public const string Search = "fs_search";
    public const string Write = "fs_write";
    public const string Edit = "fs_edit";
    public const string Shell = "shell_run";

    /// <summary>Every workspace tool, in the order they are offered.</summary>
    public static readonly IReadOnlyList<string> All = [List, Read, Search, Write, Edit, Shell];

    private const int MaxListEntries = 500;
    private const int DefaultReadLines = 400;
    private const int MaxSearchResults = 200;
    private const long MaxSearchFileBytes = 2_000_000;

    /// <summary>Folders a recursive listing or search skips: tool output, not source, and usually huge.</summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs" };

    private readonly Workspace _workspace;
    private readonly WorkspaceToolOptions _options;
    private readonly HashSet<string> _granted;
    private readonly Dictionary<string, string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _knownLock = new();

    /// <param name="workspace">Where every tool works.</param>
    /// <param name="granted">The tools this agent may use (a subset of <see cref="All"/>).</param>
    /// <param name="options">Limits and the shell to use.</param>
    public WorkspaceTools(Workspace workspace, IEnumerable<string> granted, WorkspaceToolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _options = options ?? new WorkspaceToolOptions();
        _granted = [.. Normalize(granted ?? [])];
        Declarations = [.. BuildDeclarations().Where(d => _granted.Contains(d.Name))];
    }

    public Workspace Workspace => _workspace;

    /// <summary>The granted tools, in <see cref="All"/> order.</summary>
    public IReadOnlyList<string> Granted => [.. All.Where(_granted.Contains)];

    public IReadOnlyList<AITool> Declarations { get; }

    public bool Handles(string name) => _granted.Contains(name);

    /// <summary>
    /// The canonical names of <paramref name="names"/>, without duplicates. Throws <see cref="ArgumentException"/>
    /// naming the valid tools when one is unknown.
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> names, IReadOnlyCollection<string>? allowed = null)
    {
        allowed ??= All;
        var result = new List<string>();
        foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0))
        {
            var canonical = allowed.FirstOrDefault(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(
                    $"Unknown or unavailable tool '{name}'. Available: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");
            if (!result.Contains(canonical))
            {
                result.Add(canonical);
            }
        }

        return result;
    }

    /// <summary>Runs one granted tool. Bad arguments and refused paths throw <see cref="ArgumentException"/>.</summary>
    /// <param name="progress">Receives a long-running tool's output as it arrives (shell output); may be null.</param>
    public Task<ToolOutcome> InvokeAsync(string name, ToolArguments args, Action<string>? progress, CancellationToken cancellationToken) =>
        name switch
        {
            List => Task.FromResult(ListFiles(args)),
            Read => ReadFileAsync(args, cancellationToken),
            Search => SearchFilesAsync(args, cancellationToken),
            Write => WriteFileAsync(args, cancellationToken),
            Edit => EditFileAsync(args, cancellationToken),
            Shell => RunShellAsync(args, progress, cancellationToken),
            _ => Task.FromResult(new ToolOutcome($"error: unknown tool '{name}'", IsError: true)),
        };

    private ToolOutcome ListFiles(ToolArguments args)
    {
        var directory = _workspace.Resolve(args.GetString("path"));
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException($"'{args.GetString("path")}' is not a directory in the workspace.");
        }

        var pattern = args.GetString("pattern") is { Length: > 0 } p ? p.Trim() : null;
        var recursive = args.GetBool("recursive") ?? false;
        var lines = new List<string>();
        var truncated = false;
        foreach (var entry in Walk(directory, recursive))
        {
            if (pattern is not null && !FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(entry)))
            {
                continue;
            }

            if (lines.Count >= MaxListEntries)
            {
                truncated = true;
                break;
            }

            lines.Add(Directory.Exists(entry)
                ? _workspace.Relative(entry) + "/"
                : string.Create(CultureInfo.InvariantCulture, $"{_workspace.Relative(entry)}  ({new FileInfo(entry).Length} bytes)"));
        }

        var text = new StringBuilder()
            .Append("workspace ").Append(_workspace.Root).Append(" · ").Append(_workspace.Relative(directory)).AppendLine(recursive ? " (recursive)" : "")
            .AppendJoin('\n', lines.Count == 0 ? ["(no entries)"] : lines);
        if (truncated)
        {
            text.AppendLine().Append(CultureInfo.InvariantCulture, $"… stopped at {MaxListEntries} entries; narrow 'path' or 'pattern'.");
        }

        return new ToolOutcome(text.ToString());
    }

    private async Task<ToolOutcome> ReadFileAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = _workspace.Resolve(args.RequireString("path"));
        if (!File.Exists(path))
        {
            throw new ArgumentException($"No file '{args.GetString("path")}' in the workspace.");
        }

        var content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        if (content.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{args.GetString("path")}' is a binary file.");
        }

        Remember(path, content);
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var offset = Math.Max(1, args.GetInt("offset") ?? 1);
        var limit = Math.Clamp(args.GetInt("limit") ?? DefaultReadLines, 1, 5000);
        var text = new StringBuilder();
        var last = Math.Min(lines.Length, offset + limit - 1);
        for (var i = offset; i <= last; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{i,6}\t").AppendLine(lines[i - 1]);
            if (text.Length > _options.MaxOutputChars)
            {
                last = i;
                break;
            }
        }

        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"{_workspace.Relative(path)} · lines {Math.Min(offset, lines.Length)}-{last} of {lines.Length}");
        if (last < lines.Length)
        {
            header += string.Create(CultureInfo.InvariantCulture, $" (more: read again with offset {last + 1})");
        }

        return new ToolOutcome(header + "\n" + text.ToString().TrimEnd('\n'));
    }

    /// <summary>
    /// Depth-first, alphabetical within each directory (see <see cref="Walk"/>). Uses
    /// <see cref="File.ReadAllTextAsync"/> to avoid blocking the thread pool on large workspaces.
    /// </summary>
    private async Task<ToolOutcome> SearchFilesAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var pattern = args.RequireString("pattern");
        var root = _workspace.Resolve(args.GetString("path"));
        var glob = args.GetString("glob") is { Length: > 0 } g ? g.Trim() : null;
        var options = RegexOptions.CultureInvariant | ((args.GetBool("case_sensitive") ?? false) ? RegexOptions.None : RegexOptions.IgnoreCase);
        Regex regex;
        try
        {
            regex = new Regex(pattern, options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"'pattern' is not a valid regular expression: {ex.Message}");
        }

        var files = File.Exists(root) ? [root] : Walk(root, recursive: true).Where(File.Exists);
        var matches = new List<string>();
        var truncated = false;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((glob is not null && !FileSystemName.MatchesSimpleExpression(glob, Path.GetFileName(file)))
                || new FileInfo(file).Length > MaxSearchFileBytes)
            {
                continue;
            }

            string[] lines;
            try
            {
                var content = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                if (content.Contains('\0', StringComparison.Ordinal))
                {
                    continue;
                }

                lines = content.ReplaceLineEndings("\n").Split('\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            for (var i = 0; i < lines.Length; i++)
            {
                bool isMatch;
                try
                {
                    isMatch = regex.IsMatch(lines[i]);
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new ArgumentException("'pattern' took too long to match; simplify it.");
                }

                if (!isMatch)
                {
                    continue;
                }

                if (matches.Count >= MaxSearchResults)
                {
                    truncated = true;
                    break;
                }

                var line = lines[i].Trim();
                matches.Add(string.Create(
                    CultureInfo.InvariantCulture, $"{_workspace.Relative(file)}:{i + 1}: {(line.Length > 300 ? line[..300] + "…" : line)}"));
            }

            if (truncated)
            {
                break;
            }
        }

        var text = matches.Count == 0 ? "no matches" : string.Join('\n', matches);
        if (truncated)
        {
            text += string.Create(CultureInfo.InvariantCulture, $"\n… stopped at {MaxSearchResults} matches; narrow 'path', 'glob' or 'pattern'.");
        }

        return new ToolOutcome(Cap(text));
    }

    private async Task<ToolOutcome> WriteFileAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = _workspace.Resolve(args.RequireString("path"), forWrite: true);
        var content = args.GetString("content") ?? throw new ArgumentException("'content' is required (it may be empty).");
        var exists = File.Exists(path);
        if (Directory.Exists(path))
        {
            throw new ArgumentException($"'{args.GetString("path")}' is a directory.");
        }

        if (exists)
        {
            if (!(args.GetBool("overwrite") ?? false))
            {
                throw new ArgumentException($"'{args.GetString("path")}' already exists. Pass \"overwrite\": true to replace it, or use {Edit}.");
            }

            await EnsureCurrentAsync(path, cancellationToken).ConfigureAwait(false);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        Remember(path, content);
        return new ToolOutcome(string.Create(
            CultureInfo.InvariantCulture,
            $"{(exists ? "overwrote" : "created")} {_workspace.Relative(path)} ({content.ReplaceLineEndings("\n").Split('\n').Length} lines, {Encoding.UTF8.GetByteCount(content)} bytes)"));
    }

    private async Task<ToolOutcome> EditFileAsync(ToolArguments args, CancellationToken cancellationToken)
    {
        var path = _workspace.Resolve(args.RequireString("path"), forWrite: true);
        var oldText = args.GetString("old_text") is { Length: > 0 } o ? o : throw new ArgumentException("'old_text' is required.");
        var newText = args.GetString("new_text") ?? throw new ArgumentException("'new_text' is required (it may be empty).");
        if (!File.Exists(path))
        {
            throw new ArgumentException($"No file '{args.GetString("path")}' in the workspace.");
        }

        var content = await EnsureCurrentAsync(path, cancellationToken).ConfigureAwait(false);

        // Models write "\n" in old_text; match the file's own line endings so a CRLF file still edits.
        var crlf = content.Contains("\r\n", StringComparison.Ordinal);
        if (crlf)
        {
            oldText = oldText.ReplaceLineEndings("\r\n");
            newText = newText.ReplaceLineEndings("\r\n");
        }

        var count = Occurrences(content, oldText);
        if (count == 0)
        {
            throw new ArgumentException($"'old_text' was not found in {_workspace.Relative(path)}. Read the file again and copy the text exactly.");
        }

        var replaceAll = args.GetBool("replace_all") ?? false;
        if (count > 1 && !replaceAll)
        {
            throw new ArgumentException(
                $"'old_text' occurs {count} times in {_workspace.Relative(path)}. Add surrounding lines to make it unique, or pass \"replace_all\": true.");
        }

        var firstLine = content[..content.IndexOf(oldText, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
        var updated = replaceAll ? content.Replace(oldText, newText, StringComparison.Ordinal) : ReplaceFirst(content, oldText, newText);
        await File.WriteAllTextAsync(path, updated, cancellationToken).ConfigureAwait(false);
        Remember(path, updated);
        return new ToolOutcome(string.Create(
            CultureInfo.InvariantCulture,
            $"edited {_workspace.Relative(path)}: replaced {(replaceAll ? count : 1)} occurrence(s), first at line {firstLine}"));
    }

    private async Task<ToolOutcome> RunShellAsync(ToolArguments args, Action<string>? progress, CancellationToken cancellationToken)
    {
        var command = args.RequireString("command");
        var directory = _workspace.Resolve(args.GetString("cwd"));
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException($"'{args.GetString("cwd")}' is not a directory in the workspace.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(args.GetInt("timeout_seconds") ?? _options.ShellTimeoutSeconds, 1, Math.Max(1, _options.ShellTimeoutSeconds)));
        var startInfo = ShellStartInfo(
            _options.Shell, command, directory, _options.HiddenEnvironmentVariables, _options.HiddenEnvironmentValues);
        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        var outputLock = new Lock();
        void OnLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (outputLock)
            {
                if (output.Length <= _options.MaxOutputChars * 4)
                {
                    output.AppendLine(line);
                }
            }

            progress?.Invoke(line + "\n");
        }

        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        var clock = Stopwatch.StartNew();
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"Could not start the shell '{startInfo.FileName}': {ex.Message}");
        }

        process.StandardInput.Close(); // nothing will ever be typed: a command that waits for input gets EOF
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            if (!timedOut)
            {
                throw;
            }
        }

        process.WaitForExit(2000); // flush the last output lines
        string text;
        lock (outputLock)
        {
            text = output.ToString().TrimEnd();
        }

        var status = timedOut
            ? string.Create(CultureInfo.InvariantCulture, $"timed out after {timeout.TotalSeconds:0}s and was killed")
            : string.Create(CultureInfo.InvariantCulture, $"exit code {process.ExitCode}");
        var result = string.Create(CultureInfo.InvariantCulture, $"{status} · {clock.Elapsed.TotalSeconds:0.0}s · in {_workspace.Relative(directory)}\n") +
            (text.Length == 0 ? "(no output)" : HeadAndTail(text, _options.MaxOutputChars));
        return new ToolOutcome(result, IsError: timedOut || process.ExitCode != 0);
    }

    /// <summary>How to run one command line in the configured shell, with the workspace as its directory.</summary>
    /// <remarks>
    /// The environment loses every <c>RedStar__*</c> and <c>REDSTAR_*</c> variable (provider keys, a worker's token),
    /// so a command can't print them into a tape or the UI. Keys a provider reads from a variable of its own name go
    /// too: <paramref name="hiddenVariables"/> (from <see cref="WorkspaceToolOptions.HiddenEnvironmentVariables"/>)
    /// and, always, IBM Bob's default <c>IBM_BOB_API_KEY</c>, so even a <see cref="WorkspaceTools"/> built without
    /// options never exposes it. And since a key can sit in a variable of any name (the user's <c>KILO_PAT_KEY</c>,
    /// copied into <c>RedStar__Agents__Kilo__ApiKey</c>), every variable whose trimmed value equals one of
    /// <paramref name="hiddenValues"/> (the run's resolved provider keys) goes as well. Values shorter than
    /// <see cref="MinHiddenValueLength"/> are not matched, so a short placeholder can't strip unrelated variables.
    /// </remarks>
    internal static ProcessStartInfo ShellStartInfo(
        string configuredShell, string command, string directory, IEnumerable<string>? hiddenVariables = null,
        IEnumerable<string>? hiddenValues = null)
    {
        var shell = configuredShell.Trim().ToLowerInvariant();
        if (shell.Length == 0)
        {
            shell = OperatingSystem.IsWindows() ? (OnPath("pwsh.exe") ? "pwsh" : "powershell") : "bash";
        }

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = directory,
        };
        switch (shell)
        {
            case "pwsh" or "powershell":
                startInfo.FileName = shell;
                startInfo.ArgumentList.Add("-NoLogo");
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(command);
                break;
            case "cmd":
                startInfo.FileName = "cmd.exe";
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(command);
                break;
            case "bash" or "sh":
                startInfo.FileName = shell;
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(command);
                break;
            default:
                throw new InvalidOperationException($"TapeAgent:Tools:Shell '{configuredShell}' is not supported; use pwsh, powershell, cmd, bash or sh.");
        }

        var hidden = new HashSet<string>(hiddenVariables ?? [], StringComparer.OrdinalIgnoreCase)
        {
            IBMBobAgentOptions.DefaultApiKeyEnvironmentVariable,
        };
        var secrets = new HashSet<string>(
            (hiddenValues ?? []).Where(v => v is not null).Select(v => v.Trim()).Where(v => v.Length >= MinHiddenValueLength),
            StringComparer.Ordinal);
        foreach (var (name, value) in startInfo.Environment.ToList())
        {
            if (name.StartsWith("RedStar__", StringComparison.OrdinalIgnoreCase) || name.StartsWith("REDSTAR_", StringComparison.OrdinalIgnoreCase)
                || hidden.Contains(name)
                || (value is not null && secrets.Contains(value.Trim())))
            {
                startInfo.Environment.Remove(name);
            }
        }

        return startInfo;
    }

    /// <summary>The shortest value <see cref="ShellStartInfo"/> matches against the hidden key values.</summary>
    internal const int MinHiddenValueLength = 8;

    private static bool OnPath(string file) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(directory =>
            {
                try
                {
                    return File.Exists(Path.Combine(directory.Trim('"'), file));
                }
                catch (ArgumentException)
                {
                    return false;
                }
            });

    /// <summary>
    /// Entries under <paramref name="directory"/>, never following links, skipping <see cref="SkippedFolders"/> when
    /// recursing. Traversal order: depth-first, alphabetical within each directory (sub-directories pushed in
    /// reverse order so they pop alphabetically). Files and sub-directories within a level are sorted
    /// case-insensitively; directories are visited before their siblings that sort after them.
    /// </summary>
    private static IEnumerable<string> Walk(string directory, bool recursive)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = [.. Directory.EnumerateFileSystemEntries(current).Order(StringComparer.OrdinalIgnoreCase)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var subdirectories = new List<string>();
            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue; // a link could lead outside the workspace
                }

                yield return entry;
                if ((attributes & FileAttributes.Directory) != 0 && recursive && !SkippedFolders.Contains(Path.GetFileName(entry)))
                {
                    subdirectories.Add(entry);
                }
            }

            for (var i = subdirectories.Count - 1; i >= 0; i--)
            {
                pending.Push(subdirectories[i]);
            }
        }
    }

    private void Remember(string path, string content)
    {
        lock (_knownLock)
        {
            _known[path] = Hash(content);
        }
    }

    /// <summary>The file's current content, if this agent read or wrote it last; else the call fails.</summary>
    private async Task<string> EnsureCurrentAsync(string path, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        string? known;
        lock (_knownLock)
        {
            _known.TryGetValue(path, out known);
        }

        if (known is null)
        {
            throw new ArgumentException($"Read {_workspace.Relative(path)} with {Read} before changing it.");
        }

        if (known != Hash(content))
        {
            throw new ArgumentException(
                $"{_workspace.Relative(path)} changed since you last read it (another agent or a command may have edited it). Read it again, then retry.");
        }

        return content;
    }

    private static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        var index = text.IndexOf(oldText, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, index), newText, text.AsSpan(index + oldText.Length));
    }

    private string Cap(string text) =>
        text.Length <= _options.MaxOutputChars ? text : text[.._options.MaxOutputChars] + "\n… output cut at the size limit";

    /// <summary>The first and last part of a long output, so both the command's start and its final errors survive.</summary>
    private static string HeadAndTail(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var half = max / 2;
        return string.Concat(
            text.AsSpan(0, half),
            string.Create(CultureInfo.InvariantCulture, $"\n… {text.Length - (2 * half)} characters cut …\n"),
            text.AsSpan(text.Length - half));
    }

    private static List<AIFunctionDeclaration> BuildDeclarations() =>
    [
        Declare(
            List,
            "List files and folders in the workspace (the run's working directory; nothing outside it is reachable). " +
            "Paths are relative to the workspace root.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Folder to list, relative to the workspace root. Default: the root."},
              "pattern":{"type":"string","description":"Only names matching this wildcard, e.g. \"*.cs\"."},
              "recursive":{"type":"boolean","description":"Include sub-folders (skips .git, bin, obj, node_modules). Default false."}}}
            """),
        Declare(
            Read,
            "Read a text file from the workspace, with line numbers. Long files come in windows: pass 'offset' to continue.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"File path relative to the workspace root."},
              "offset":{"type":"integer","description":"First line to read (1-based). Default 1."},
              "limit":{"type":"integer","description":"Most lines to return. Default 400."}},
             "required":["path"]}
            """),
        Declare(
            Search,
            "Search file contents in the workspace with a regular expression. Returns path:line: text for each match.",
            """
            {"type":"object","properties":{
              "pattern":{"type":"string","description":"A .NET regular expression, matched per line."},
              "path":{"type":"string","description":"Folder (or file) to search, relative to the workspace root. Default: the root."},
              "glob":{"type":"string","description":"Only files whose name matches this wildcard, e.g. \"*.cs\"."},
              "case_sensitive":{"type":"boolean","description":"Default false."}},
             "required":["pattern"]}
            """),
        Declare(
            Write,
            "Create a text file in the workspace (folders are created as needed). To replace an existing file pass " +
            "overwrite=true, after reading it. Prefer fs_edit for changes to an existing file.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"File path relative to the workspace root."},
              "content":{"type":"string","description":"The whole file content."},
              "overwrite":{"type":"boolean","description":"Replace an existing file. Default false."}},
             "required":["path","content"]}
            """),
        Declare(
            Edit,
            "Edit a workspace file by replacing exact text. Read the file first; old_text must match exactly (including " +
            "indentation) and be unique unless replace_all is true.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"File path relative to the workspace root."},
              "old_text":{"type":"string","description":"The exact text to replace."},
              "new_text":{"type":"string","description":"The replacement (may be empty to delete)."},
              "replace_all":{"type":"boolean","description":"Replace every occurrence. Default false."}},
             "required":["path","old_text","new_text"]}
            """),
        Declare(
            Shell,
            "Run one shell command in the workspace (or a folder inside it) and return its exit code and output. Nothing " +
            "can be typed into it, so use non-interactive flags. Stay inside the workspace: do not cd or write outside it.",
            """
            {"type":"object","properties":{
              "command":{"type":"string","description":"The command line."},
              "cwd":{"type":"string","description":"Folder to run in, relative to the workspace root. Default: the root."},
              "timeout_seconds":{"type":"integer","description":"Kill the command after this many seconds (capped by configuration)."}},
             "required":["command"]}
            """),
    ];

    private static AIFunctionDeclaration Declare(string name, string description, string schema) =>
        AIFunctionFactory.CreateDeclaration(name, description, JsonDocument.Parse(schema).RootElement.Clone());
}
