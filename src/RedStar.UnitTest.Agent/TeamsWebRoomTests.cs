using Microsoft.Playwright;

using RedStar.Agent.Meetings;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// The Teams room in the real, installed Edge (headless), against a page of our own served in place of Teams. The page has
/// the structure the archived sources describe, plus controls the agent must never use, and logs everything done to it.
/// It proves what the agent does, not that Teams still looks like this.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class TeamsWebRoomTests
{
    private const string Page = """
        <!doctype html><title>Teams</title><body>
        <div id=launch><button data-tid=joinOnWeb onclick="show('prejoin')">Continue on this browser</button></div>
        <div id=prejoin hidden>
          <input data-tid=prejoin-display-name-input placeholder="Type your name">
          <button aria-label="Unmute mic" data-tid=toggle-mute>mic</button>
          <button aria-label="Turn camera off" data-tid=toggle-video>camera</button>
          <button data-tid=prejoin-join-button onclick="join()">Join now</button></div>
        <div id=lobby hidden>Someone in the meeting should let you in soon</div>
        <div id=call hidden>
          <button id=callingButtons-showMoreBtn onclick="menu.hidden = !menu.hidden">More</button>
          <div id=menu hidden><div role=menuitemcheckbox id=closed-captions-button data-tid=closed-captions-button-off onclick="captions()">Captions</div></div>
          <button data-tid=raise-hands-button>Raise</button><button data-tid=share-button>Share</button>
          <div data-tid=ckeditor contenteditable></div><button data-tid=sendMessageCommands-send>Send</button>
          <button data-tid=hangup-end-meeting-button>End meeting</button>
          <button data-tid=hangup-main-btn onclick="show('bye')">Leave</button>
          <div data-stream-type=Video><video id=camera muted autoplay></video></div>
          <div data-stream-type=ScreenSharing><video id=shared muted autoplay></video></div>
          <div data-tid=closed-caption-renderer-wrapper id=panel hidden></div></div>
        <div id=bye hidden>You left the meeting</div>
        <script>
          window.log = [];
          for (const type of ['click', 'input', 'keydown'])
            document.addEventListener(type, e => log.push(type + ' ' + (type === 'keydown' ? e.key : e.target.dataset.tid || e.target.id)), true);
          const show = id => { for (const d of document.querySelectorAll('body > div')) d.hidden = d.id !== id; };
          const video = (id, color) => { const c = document.createElement('canvas'); [c.width, c.height] = [640, 360]; const d = c.getContext('2d');
            setInterval(() => { d.fillStyle = color; d.fillRect(0, 0, 640, 360); }, 50); document.getElementById(id).srcObject = c.captureStream(20); };
          async function join() {
            window.device = await navigator.mediaDevices?.getUserMedia({ audio: true }).then(() => 'granted', e => e.name) ?? 'NotAllowedError';
            show('lobby'); }
          function captions() { const c = document.getElementById('closed-captions-button'); c.dataset.tid = 'closed-captions-button-on'; panel.hidden = false;
            panel.innerHTML = `<div class=fui-ChatMessageCompact><span data-tid=author>Dana</span><span data-tid=closed-caption-text>The meeting has ended? No, not yet.</span></div>
              <div class=fui-ChatMessageCompact><span data-tid=author>Lee</span><span data-tid=closed-caption-text>Let you in on a secret</span></div>`; }
        </script>
        """;

    [EdgeFact]
    public async Task Guest_JoinsReadsAndLeaves_TouchingNothingElse()
    {
        IBrowserContext? context = null;
        await using var room = new TeamsWebRoom("msedge", headless: true, c => Serve(context = c, Page));
        await room.JoinAsync(new Uri("https://teams.microsoft.com/meet/1"), "RedStar for Sam (AI notetaker)", CancellationToken.None);
        var page = Assert.Single(context!.Pages);

        Assert.Equal("RedStar for Sam (AI notetaker)", await page.InputValueAsync("input"));
        await Until(async () => (await room.ReadAsync(default)).State == RoomState.Lobby);
        Assert.Equal("NotAllowedError", await page.EvaluateAsync<string>("window.device")); // the page can't get a microphone

        await page.EvaluateAsync("show('call'); video('camera', 'red')");
        await Until(async () => (await room.ReadAsync(default)).State == RoomState.InMeeting);
        await Task.Delay(500);
        Assert.Null((await room.ReadAsync(default)).Screen); // a camera is not a shared screen
        Assert.Null(await room.CaptureSharedScreenAsync(default));

        await page.EvaluateAsync("video('shared', 'white')");
        await Until(async () => (await room.ReadAsync(default)).Screen is { Length: 48 * 27 } print && print[0] > 200);
        Assert.Equal([0xFF, 0xD8], (await room.CaptureSharedScreenAsync(default))![..2]);

        await room.ShowCaptionsAsync(CancellationToken.None);
        await room.ShowCaptionsAsync(CancellationToken.None); // must not switch them off again
        var reading = await room.ReadAsync(default);
        Assert.True(reading.CaptionsShown);
        Assert.Equal([new Caption("Dana", "The meeting has ended? No, not yet."), new Caption("Lee", "Let you in on a secret")], reading.Captions);
        Assert.Equal(RoomState.InMeeting, reading.State); // words spoken in the meeting are not page messages

        await room.LeaveAsync();
        Assert.Equal(RoomState.Ended, (await room.ReadAsync(default)).State);
        string[] allowed =
        [
            "click joinOnWeb", "input prejoin-display-name-input", "click toggle-video", "click prejoin-join-button",
            "click callingButtons-showMoreBtn", "click closed-captions-button-off", "keydown Escape", "click hangup-main-btn",
        ];
        var log = await page.EvaluateAsync<string[]>("window.log");
        Assert.Empty(log.Except(allowed));
        Assert.Single(log, l => l.StartsWith("click closed-captions-button", StringComparison.Ordinal));
        Assert.Contains("click toggle-video", log);
    }

    [EdgeFact]
    public async Task MeetingThatWantsASignIn_IsReported_AndNothingIsTyped()
    {
        await using var room = new TeamsWebRoom("msedge", headless: true, async context =>
        {
            await context.RouteAsync("https://login.microsoftonline.com/**", r => r.FulfillAsync(new() { ContentType = "text/html", Body = "<input type=password>" }));
            await Serve(context, "<script>location = 'https://login.microsoftonline.com/x'</script>");
        });

        await room.JoinAsync(new Uri("https://teams.microsoft.com/meet/1"), "x", CancellationToken.None);

        Assert.Equal(RoomState.SignInRequired, (await room.ReadAsync(default)).State);
    }

    // Everything not served here is cut off, so the test never reaches the network.
    private static async Task Serve(IBrowserContext context, string html)
    {
        await context.RouteAsync("**/*", r => r.Request.Url.StartsWith("https://teams.microsoft.com/meet/", StringComparison.Ordinal)
            ? r.FulfillAsync(new() { ContentType = "text/html", Body = html })
            : r.Request.Url.StartsWith("https://login.", StringComparison.Ordinal) ? r.FallbackAsync() : r.AbortAsync());
        if (html.StartsWith("<script>", StringComparison.Ordinal))
        {
            await context.RouteAsync("https://login.microsoftonline.com/**", r => r.FulfillAsync(new() { ContentType = "text/html", Body = "<input type=password>" }));
        }
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; !await condition(); i++)
        {
            Assert.True(i < 100, "It never happened.");
            await Task.Delay(100);
        }
    }

    /// <summary>A test that needs the installed Edge.</summary>
    private sealed class EdgeFactAttribute : FactAttribute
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
}
