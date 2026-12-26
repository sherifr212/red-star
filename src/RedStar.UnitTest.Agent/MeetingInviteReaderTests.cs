using System.Text;

using RedStar.Agent.Meetings;

namespace RedStar.UnitTest.Agent;

[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class MeetingInviteReaderTests : IDisposable
{
    private const string Classic = "https://teams.microsoft.com/l/meetup-join/19%3ameeting_abc%40thread.v2/0?context=%7b%22Tid%22%3a%22t%22%7d";
    private const string Short = "https://teams.microsoft.com/meet/2345678901234?p=secret";

    private readonly string _folder = Directory.CreateTempSubdirectory("redstar-invite-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(Classic)]
    [InlineData(Short)]
    [InlineData("https://teams.live.com/meet/9312345678901?p=x")]
    public void PastedLink_IsTheMeeting(string link)
    {
        Assert.Equal(new Uri(link), MeetingInviteReader.Read($"  Join: <{link}>.  ").JoinUrl);
    }

    [Fact]
    public void SafeLink_IsUnwrapped()
    {
        var wrapped = "https://eur01.safelinks.protection.outlook.com/ap/t-59584e83/?url=" + Uri.EscapeDataString(Classic) + "&data=05&reserved=0";

        Assert.Equal(new Uri(Classic), MeetingInviteReader.Read(wrapped).JoinUrl);
    }

    [Theory]
    [InlineData("http://teams.microsoft.com/meet/1")]
    [InlineData("https://teams.microsoft.com.evil.example/meet/1")]
    [InlineData("https://teams.microsoft.com@evil.example/meet/1")]
    [InlineData("https://user@teams.microsoft.com/meet/1")]
    [InlineData("https://teams.microsoft.com:8443/meet/1")]
    [InlineData("https://teams.microsoft.com/l/team/19%3aabc")]
    [InlineData("https://eur01.safelinks.protection.outlook.com/?url=https%3A%2F%2Fevil.example%2Fmeet%2F1")]
    [InlineData("https://zoom.us/j/1")]
    [InlineData("notes.txt")]
    public void AnythingElse_IsRefused(string input) => Assert.Throws<ArgumentException>(() => MeetingInviteReader.Read(input));

    [Theory]
    [InlineData("https://meet.google.com/abc-defg-hij")]
    [InlineData("Join with Google Meet: https://meet.google.com/abc-defg-hij, or dial +1 555")]
    [InlineData("meet.google.com/abc-defg-hij")]
    [InlineData(" ABC-defg-hij ")]
    [InlineData("https://www.google.com/url?q=https%3A%2F%2Fmeet.google.com%2Fabc-defg-hij&sa=D&ust=1")]
    public void GoogleMeet_LinkOrCode_IsTheMeeting(string input)
    {
        var invite = MeetingInviteReader.Read(input);

        Assert.Equal("https://meet.google.com/abc-defg-hij", invite.JoinUrl.AbsoluteUri.ToLowerInvariant());
        Assert.Equal(MeetingApp.GoogleMeet, invite.App);
        Assert.Equal(MeetingApp.Teams, MeetingInviteReader.Read(Short).App);
    }

    [Theory]
    [InlineData("http://meet.google.com/abc-defg-hij")]
    [InlineData("https://meet.google.com.evil.example/abc-defg-hij")]
    [InlineData("https://meet.google.com/new")]
    [InlineData("https://meet.google.com/abc-defg-hij/../../landing")]
    [InlineData("https://www.google.com/url?q=https://evil.example/abc-defg-hij")]
    [InlineData("https://www.google.com/search?q=https://meet.google.com/abc-defg-hij")]
    public void GoogleMeet_AnythingElse_IsRefused(string input) => Assert.Throws<ArgumentException>(() => MeetingInviteReader.Read(input));

    [Fact]
    public void GoogleCalendarFile_GivesItsOwnMeeting()
    {
        var invite = MeetingInviteReader.Read(File("g.ics", Calendar(
            "SUMMARY:Sync", "DTSTART;TZID=Europe/Berlin:20270115T140000", "X-GOOGLE-CONFERENCE:https://meet.google.com/abc-defg-hij",
            "DESCRIPTION:Last time: https://meet.google.com/xyz-xyzx-xyz\\nJoin: https://meet.google.com/abc-defg-hij?hs=224")));

        Assert.Equal(new Uri("https://meet.google.com/abc-defg-hij"), invite.JoinUrl);
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 13, 0, 0, TimeSpan.Zero), invite.Start);
    }

    [Fact]
    public void TwoMeetings_AreNotGuessedBetween()
    {
        var ex = Assert.Throws<ArgumentException>(() => MeetingInviteReader.Read($"{Classic} {Short}"));

        Assert.Contains("2 different", ex.Message);
    }

    [Fact]
    public void CalendarFile_GivesLinkTitleOrganizerAndTime()
    {
        // Folded lines, an escaped title, a Windows time zone, and another meeting's link quoted in the body.
        var invite = MeetingInviteReader.Read(File("a.ics", Calendar(
            "SUMMARY:Budget\\, Q1", "ORGANIZER;CN=\"Lee: Finance\":mailto:lee@example.com",
            "DTSTART;TZID=W. Europe Standard Time:20270115T140000", "DTEND;TZID=W. Europe Standard Time:20270115T150000",
            "X-MICROSOFT-SKYPETEAMSMEETINGURL:" + Classic[..40] + "\r\n " + Classic[40..], $"DESCRIPTION:Last time: {Short}\\nBye")));

        Assert.Equal(new Uri(Classic), invite.JoinUrl);
        Assert.Equal("Budget, Q1", invite.Title);
        Assert.Equal("Lee: Finance", invite.Organizer);
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 13, 0, 0, TimeSpan.Zero), invite.Start);
        Assert.False(invite.Repeats);
    }

    [Fact]
    public void RepeatingMeeting_IsMarked_AndUnknownZoneHasNoTime()
    {
        var invite = MeetingInviteReader.Read(File("r.ics", Calendar("DTSTART;TZID=Custom 1:20270115T140000", "RRULE:FREQ=WEEKLY", "LOCATION:" + Short)));

        Assert.True(invite.Repeats);
        Assert.Null(invite.Start);
        Assert.Equal(new Uri(Short), invite.JoinUrl);
    }

    [Fact]
    public void Cancellation_IsNotJoined()
    {
        var text = Calendar("LOCATION:" + Short).Replace("VERSION:2.0", "VERSION:2.0\r\nMETHOD:CANCEL");

        Assert.Contains("cancels", Assert.Throws<ArgumentException>(() => MeetingInviteReader.Read(File("c.ics", text))).Message);
    }

    [Fact]
    public void Mail_WithAnInlineEncodedInvitation_IsRead()
    {
        var calendar = Convert.ToBase64String(Encoding.UTF8.GetBytes(Calendar("SUMMARY:Überblick", "LOCATION:" + Short)));
        var mail = $"""
            From: Lee <lee@example.com>
            Subject: Invitation
            MIME-Version: 1.0
            Content-Type: multipart/alternative; boundary=b

            --b
            Content-Type: text/plain

            See you
            --b
            Content-Type: text/calendar; charset=utf-8; method=REQUEST
            Content-Transfer-Encoding: base64

            {calendar}
            --b--
            """;

        var invite = MeetingInviteReader.Read(File("m.eml", mail));

        Assert.Equal("Überblick", invite.Title);
        Assert.Equal(new Uri(Short), invite.JoinUrl);
    }

    [Fact]
    public void Mail_WithOnlyALinkInItsHtml_IsRead()
    {
        var mail = "From: Lee <lee@example.com>\r\nSubject: Sync\r\nMIME-Version: 1.0\r\nContent-Type: text/html\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n" +
                   "<a href=3D\"" + Classic.Replace("=", "=3D")[..50] + "=\r\n" + Classic.Replace("=", "=3D")[50..] + "\">Join</a>";

        var invite = MeetingInviteReader.Read(File("h.eml", mail));

        Assert.Equal(new Uri(Classic), invite.JoinUrl);
        Assert.Equal(("Sync", "Lee"), (invite.Title, invite.Organizer));
    }

    private static string Calendar(params string[] lines) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    private string File(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }
}
