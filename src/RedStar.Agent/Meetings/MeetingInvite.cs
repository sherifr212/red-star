using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

using MimeKit;

namespace RedStar.Agent.Meetings;

/// <summary>The meeting apps the agent can attend.</summary>
internal enum MeetingApp
{
    Teams,
    GoogleMeet,
}

/// <summary>What an invitation says: the link to join and, when it came from a file, what and when.</summary>
/// <param name="Repeats">A recurring meeting: <paramref name="Start"/> is the series' first date, not the next one.</param>
internal sealed record MeetingInvite(
    Uri JoinUrl, string Title = "Meeting", string Organizer = "", DateTimeOffset? Start = null, DateTimeOffset? End = null, bool Repeats = false)
{
    public MeetingApp App => MeetingInviteReader.IsGoogleMeetHost(JoinUrl.Host) ? MeetingApp.GoogleMeet : MeetingApp.Teams;
}

/// <summary>
/// Reads the invitation its owner hands over: a pasted Teams or Google Meet link, or the invitation mail saved as <c>.eml</c> or
/// <c>.ics</c>. It never opens a mailbox (the comparison behind that is in <c>docs/research/meeting-notes</c>).
/// </summary>
/// <remarks>
/// An invitation is untrusted input that decides where a browser goes, so only https links to Microsoft's own Teams
/// hosts or Google's Meet host, and to their meeting paths, count, and an invitation with several different meetings is refused rather than guessed.
/// </remarks>
internal static partial class MeetingInviteReader
{
    private const long MaxFileBytes = 25 * 1024 * 1024;

    private static readonly string[] TeamsHosts =
    [
        "teams.microsoft.com", "teams.live.com", "teams.cloud.microsoft",
        "teams.microsoft.us", "gov.teams.microsoft.us", "dod.teams.microsoft.us",
    ];

    public static bool IsTeamsHost(string host) => TeamsHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    public static bool IsGoogleMeetHost(string host) => host.Equals("meet.google.com", StringComparison.OrdinalIgnoreCase);

    /// <param name="input">A link, a Google Meet code (<c>abc-defg-hij</c>), text containing one, or the path of an <c>.ics</c>/<c>.eml</c> file.</param>
    /// <exception cref="ArgumentException">There is no single usable meeting in it.</exception>
    public static MeetingInvite Read(string input)
    {
        input = input.Trim().Trim('"');
        if (GoogleMeetCode().Match(input) is { Success: true } code)
        {
            input = $"https://meet.google.com/{code.Groups["code"].Value}"; // how Meet itself shows and copies it
        }

        if (input.Contains("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new MeetingInvite(SingleLink(input));
        }

        var extension = Path.GetExtension(input).ToLowerInvariant();
        if (extension is not (".ics" or ".eml"))
        {
            throw new ArgumentException("Give a Teams or Google Meet link, or an invitation saved as an .ics or .eml file.");
        }

        var file = new FileInfo(input);
        if (!file.Exists)
        {
            throw new ArgumentException($"There is no file '{input}'.");
        }

        if (file.Length > MaxFileBytes)
        {
            throw new ArgumentException($"'{file.Name}' is too large to be an invitation.");
        }

        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (extension == ".ics")
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return ReadCalendar(reader.ReadToEnd());
        }

        return ReadMail(stream);
    }

    private static MeetingInvite ReadMail(Stream stream)
    {
        MimeMessage mail;
        try
        {
            mail = MimeMessage.Load(stream);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"The file is not a readable e-mail: {ex.Message}", ex);
        }

        // Outlook sends the event inline as text/calendar, others attach an .ics.
        foreach (var part in mail.BodyParts.OfType<MimePart>())
        {
            if (part.Content is not null
                && (part.ContentType.IsMimeType("text", "calendar") || part.FileName?.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) == true))
            {
                using var decoded = new MemoryStream();
                part.Content.DecodeTo(decoded);
                return ReadCalendar(Encoding.UTF8.GetString(decoded.ToArray()));
            }
        }

        var from = mail.From.Mailboxes.FirstOrDefault();
        return new MeetingInvite(
            SingleLink($"{mail.TextBody}\n{mail.HtmlBody}"), Title(mail.Subject), MeetingRules.Clean(from?.Name is { Length: > 0 } name ? name : from?.Address ?? ""));
    }

    internal static MeetingInvite ReadCalendar(string calendar)
    {
        var unfolded = FoldedLine().Replace(calendar, "");
        var start = unfolded.IndexOf("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            throw new ArgumentException("The invitation has no event in it.");
        }

        var end = unfolded.IndexOf("END:VEVENT", start, StringComparison.OrdinalIgnoreCase);
        var values = new Dictionary<string, (string Parameters, string Value)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in unfolded[start..(end < 0 ? unfolded.Length : end)].Split('\n'))
        {
            if (PropertyLine().Match(line.TrimEnd('\r')) is { Success: true } match)
            {
                values.TryAdd(match.Groups["name"].Value, (match.Groups["parameters"].Value, match.Groups["value"].Value));
            }
        }

        string Text(string name) => values.TryGetValue(name, out var v) ? Unescape(v.Value) : "";
        if (CancelMethod().IsMatch(unfolded[..start]) || Text("STATUS").Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("This message cancels the meeting, so there is nothing to join.");
        }

        // The app's own property is authoritative; the body can also quote other meetings' links.
        var own = Links(Text("X-MICROSOFT-SKYPETEAMSMEETINGURL") + "\n" + Text("X-GOOGLE-CONFERENCE"));
        var link = own.Count == 1
            ? own[0]
            : SingleLink(string.Join('\n', Text("URL"), Text("LOCATION"), Text("DESCRIPTION"), Text("X-ALT-DESC")));

        var organizer = values.TryGetValue("ORGANIZER", out var o)
            ? CommonName().Match(o.Parameters) is { Success: true } cn ? cn.Groups["name"].Value : o.Value.Replace("mailto:", "", StringComparison.OrdinalIgnoreCase)
            : "";
        return new MeetingInvite(
            link, Title(Text("SUMMARY")), MeetingRules.Clean(organizer), Time("DTSTART"), Time("DTEND"), values.ContainsKey("RRULE") || values.ContainsKey("RECURRENCE-ID"));

        DateTimeOffset? Time(string name) => values.TryGetValue(name, out var v) ? ParseTime(v.Parameters, v.Value.Trim()) : null;
    }

    /// <summary>The one meeting <paramref name="text"/> links to.</summary>
    private static Uri SingleLink(string text)
    {
        var links = Links(text);
        return links.Count switch
        {
            1 => links[0],
            0 => throw new ArgumentException("There is no Microsoft Teams or Google Meet link in it (only https links on their own sites count)."),
            _ => throw new ArgumentException($"It links to {links.Count} different meetings. Paste the link of the one to attend."),
        };
    }

    private static List<Uri> Links(string text)
    {
        var found = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Link().Matches(WebUtility.HtmlDecode(text)))
        {
            if (Uri.TryCreate(match.Value.TrimEnd('.', ',', ';', ')', ']', '>'), UriKind.Absolute, out var url) && Meeting(url) is { } meeting)
            {
                // The same link is often written with different escaping in the text and HTML bodies.
                found.TryAdd(meeting.Host + Uri.UnescapeDataString(meeting.AbsolutePath).TrimEnd('/'), meeting);
            }
        }

        return [.. found.Values];
    }

    private static Uri? Meeting(Uri url)
    {
        if (url.Scheme == Uri.UriSchemeHttps && Wrapped(url) is { } parameter)
        {
            var original = url.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith(parameter, StringComparison.OrdinalIgnoreCase));
            if (original is null || !Uri.TryCreate(Uri.UnescapeDataString(original[parameter.Length..]), UriKind.Absolute, out var unwrapped))
            {
                return null;
            }

            url = unwrapped;
        }

        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length > 0)
        {
            return null;
        }

        var meeting = IsGoogleMeetHost(url.Host)
            ? GoogleMeetPath().IsMatch(url.AbsolutePath)
            : IsTeamsHost(url.Host)
              && (url.AbsolutePath.StartsWith("/l/meetup-join/", StringComparison.OrdinalIgnoreCase)
                  || url.AbsolutePath.StartsWith("/meet/", StringComparison.OrdinalIgnoreCase));
        return meeting ? url : null;
    }

    /// <summary>The query parameter that holds the real address, when mail protection or a mail service wrapped the link.</summary>
    private static string? Wrapped(Uri url) =>
        url.Host.EndsWith(".safelinks.protection.outlook.com", StringComparison.OrdinalIgnoreCase) ? "url=" // Defender for Office 365
        : url.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase) && url.AbsolutePath == "/url" ? "q=" // Gmail, Google Calendar
        : null;

    private static DateTimeOffset? ParseTime(string parameters, string value)
    {
        if (!DateTime.TryParseExact(
                value.TrimEnd('Z', 'z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return null; // an all-day date, or not a time at all
        }

        if (value.EndsWith('Z') || value.EndsWith('z'))
        {
            return new DateTimeOffset(time, TimeSpan.Zero);
        }

        var zone = TimeZoneInfo.Local;
        if (ZoneId().Match(parameters) is { Success: true } id && !TimeZoneInfo.TryFindSystemTimeZoneById(id.Groups["id"].Value, out zone!))
        {
            return null; // a custom zone: joining now beats joining at a wrong time
        }

        return new DateTimeOffset(time, zone.GetUtcOffset(time));
    }

    private static string Unescape(string value) =>
        Escaped().Replace(value, m => m.Groups[1].Value is "n" or "N" ? "\n" : m.Groups[1].Value);

    private static string Title(string? title)
    {
        var clean = MeetingRules.Clean(title ?? "").ReplaceLineEndings(" ").Trim();
        return clean.Length > 0 ? clean : "Meeting";
    }

    [GeneratedRegex(@"^(meet\.google\.com/)?(?<code>[a-z]{3}-[a-z]{4}-[a-z]{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleMeetCode();

    [GeneratedRegex(@"^/([a-z]{3}-[a-z]{4}-[a-z]{3}|lookup/[a-z0-9_-]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleMeetPath();

    [GeneratedRegex(@"\r?\n[ \t]")]
    private static partial Regex FoldedLine();

    [GeneratedRegex("""^(?<name>[A-Za-z0-9-]+)(?<parameters>(;[^=:;]+=("[^"]*"|[^":;]*))*):(?<value>.*)$""")]
    private static partial Regex PropertyLine();

    [GeneratedRegex(@"^METHOD:CANCEL\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex CancelMethod();

    [GeneratedRegex(""";CN=("(?<name>[^"]*)"|(?<name>[^";:]*))""", RegexOptions.IgnoreCase)]
    private static partial Regex CommonName();

    [GeneratedRegex(""";TZID=("(?<id>[^"]*)"|(?<id>[^";:]*))""", RegexOptions.IgnoreCase)]
    private static partial Regex ZoneId();

    [GeneratedRegex(@"\\([\\;,nN])")]
    private static partial Regex Escaped();

    [GeneratedRegex("""https://[^\s<>"'\\]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Link();
}
