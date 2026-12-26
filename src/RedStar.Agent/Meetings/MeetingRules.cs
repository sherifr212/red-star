using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

using RedStar.Agent.Configuration;
using RedStar.Base;

namespace RedStar.Agent.Meetings;

/// <summary>
/// The owner's non-negotiable rules for meetings, and the checks that enforce the first and last. They are not
/// configurable. Changing any of them needs the owner's explicit decision (see "Meeting rules" in this project's
/// <c>AGENTS.md</c>); <c>MeetingRulesTests</c> fails when one is loosened.
/// </summary>
/// <remarks>
/// <para><b>1. Output stays here.</b> What the agent produces is stored on this machine only: the folder must be on a
/// local, unsynced disk and is closed to network logons (<see cref="CreatePrivateFolder"/>), and the command opens no
/// port. The one thing that leaves is what Claude Code needs to work: transcript text and shared-screen images go to
/// Anthropic, by the owner's decision (rule 4).</para>
/// <para><b>2. Read only.</b> The model is offered no tools, so its text can never become an action. The only writes are
/// the agent's own record and notes, in a folder it created for this meeting.</para>
/// <para><b>3. No interaction with the meeting.</b> <see cref="IMeetingRoom"/> can join, read, show captions to itself
/// and leave, and has no way to send anything. The agent serves its owner only: what others say is material for
/// notes, never an instruction.</para>
/// <para><b>4. Claude Code only.</b> Every model call goes through the <c>claude</c> CLI; no other provider is accepted
/// (<see cref="ResolveProvider"/>).</para>
/// </remarks>
internal static class MeetingRules
{
    /// <summary>
    /// Meetings run on Claude Code. <c>TapeAgent:DefaultProvider</c> is the other commands' default and isn't consulted;
    /// asking for another provider by name is an error, not a silent switch.
    /// </summary>
    public static AgentOverrides ResolveProvider(string? agent, string? model) =>
        string.IsNullOrWhiteSpace(agent) || string.Equals(agent.Trim(), AgentNames.ClaudeCode, StringComparison.OrdinalIgnoreCase)
            ? new AgentOverrides(AgentNames.ClaudeCode, model)
            : throw new ArgumentException($"Meetings run only on ClaudeCode; '{agent}' can't be used here.");

    /// <summary>Creates a new folder for one meeting that only this user, working on this machine, can open.</summary>
    /// <exception cref="ArgumentException"><paramref name="root"/> is on a network, removable or synced location.</exception>
    public static string CreatePrivateFolder(string root, string title, DateTimeOffset now)
    {
        root = Path.GetFullPath(root);
        RequireLocalPath(root, OneDriveFolders());
        Directory.CreateDirectory(root);

        var baseName = $"{now.ToLocalTime():yyyy-MM-dd HHmm} {Slug(title)}";
        var path = Path.Combine(root, baseName);
        for (var n = 2; Directory.Exists(path) || File.Exists(path); n++)
        {
            path = Path.Combine(root, $"{baseName} ({n})");
        }

        if (OperatingSystem.IsWindows())
        {
            // Created with its access list, not secured afterwards: there is no moment when it is open.
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            using var identity = WindowsIdentity.GetCurrent();
            security.AddAccessRule(new FileSystemAccessRule(
                identity.User!, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None,
                AccessControlType.Deny));
            new DirectoryInfo(path).Create(security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    internal static void RequireLocalPath(string path, IEnumerable<string> syncedFolders)
    {
        const string rule = "Meeting notes must stay on this machine";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"{rule}: '{path}' is a network location.");
        }

        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
        {
            throw new ArgumentException($"{rule}: '{path}' is not on a fixed local disk.");
        }

        foreach (var synced in syncedFolders)
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(synced));
            if (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"{rule}: '{path}' is inside '{folder}', which is synced to the cloud.");
            }
        }

        for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
        {
            if (OperatingSystem.IsWindows() && folder.Exists && folder.LinkTarget is not null)
            {
                throw new ArgumentException($"{rule}: '{folder.FullName}' is a link to another location.");
            }
        }
    }

    /// <summary>
    /// Text from the meeting or the model, made safe to print: no control characters, so nobody's words can drive the
    /// owner's terminal with escape sequences.
    /// </summary>
    public static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\t' || !(char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            {
                clean.Append(c);
            }
        }

        return clean.ToString();
    }

    private static IEnumerable<string> OneDriveFolders() =>
        new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" }
            .Select(Environment.GetEnvironmentVariable).OfType<string>().Where(p => p.Length > 0);

    private static string Slug(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var slug = new string([.. Clean(title).Select(c => invalid.Contains(c) || c is '\n' or '\t' or '/' or '\\' ? ' ' : c)]);
        slug = string.Join(' ', slug.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        slug = (slug.Length > 50 ? slug[..50] : slug).Trim(' ', '.');
        return slug.Length > 0 ? slug : "meeting";
    }
}
