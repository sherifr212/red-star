using Microsoft.Playwright;

using RedStar.Agent.Meetings;
using RedStar.UnitTest.Agent.Fakes;

namespace RedStar.UnitTest.Agent;

/// <summary>
/// The Google Meet room in the real, installed Edge (headless), against a page of our own served in place of Meet. The page
/// has the structure the archived sources describe, plus controls the agent must never use, and logs everything done to it.
/// It proves what the agent does, not that Meet still looks like this.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Meetings)]
public sealed class GoogleMeetWebRoomTests
{
    private const string Page = """
        <!doctype html><title>Meet</title><body>
        <div id=devices><button id=without onclick="show('prejoin')"><span>Continue without microphone and camera</span></button></div>
        <div id=prejoin hidden>
          <input id=name aria-label="Your name"><input id=search type=text>
          <button id=mic aria-label="Turn on microphone">mic</button>
          <div role=button id=cam aria-label="Turn off camera">camera</div>
          <button id=signin>Sign in</button><button id=ask onclick="join()"><span>Ask to join</span></button></div>
        <div id=call hidden>
          <div id=wait hidden>Asking to be let in...</div>
          <div id=stage>
            <div class=around><div data-participant-id=spaces/1/devices/1><video id=camera muted autoplay></video><span>Dana</span></div>
              <button id=pin1 aria-label="Pin Dana to your main screen">pin</button></div>
            <div class=around id=share hidden><div data-participant-id=spaces/1/devices/2><video id=shared muted autoplay></video></div>
              <button id=pin2 aria-label="Pin Dana's presentation to your main screen">pin</button></div></div>
          <div id=toolbar><button id=captions aria-label="Turn on captions" onclick="toggle()">cc</button>
            <button id=translation aria-label="Captions and translation" aria-pressed=false hidden>cc</button>
            <button id=react aria-label="Send a reaction">r</button><button id=hand aria-label="Raise hand (ctrl + alt + h)">h</button>
            <button id=present aria-label="Share screen">s</button><button id=chat aria-label="Chat with everyone">c</button>
            <textarea id=message aria-label="Send a message"></textarea>
            <button id=leave aria-label="Leave call" onclick="show('bye')">leave</button></div>
          <div role=region aria-label=Captions id=region hidden></div></div>
        <div id=bye hidden>You left the meeting</div>
        <script>
          window.log = [];
          for (const type of ['click', 'input', 'keydown'])
            document.addEventListener(type, e => log.push(type + ' ' + (type === 'keydown' ? e.key : e.target.closest('[id]').id)), true);
          document.addEventListener('keydown', e => { if (e.key === 'c' && !translation.hidden) { translation.ariaPressed = translation.ariaPressed !== 'true'; region.hidden = !region.hidden; } });
          const show = id => { for (const d of document.querySelectorAll('body > div')) d.hidden = d.id !== id; };
          const video = (id, color) => { const c = document.createElement('canvas'); [c.width, c.height] = [640, 360]; const d = c.getContext('2d');
            setInterval(() => { d.fillStyle = color; d.fillRect(0, 0, 640, 360); }, 50); document.getElementById(id).srcObject = c.captureStream(20); };
          async function join() {
            window.device = await navigator.mediaDevices?.getUserMedia({ audio: true }).then(() => 'granted', e => e.name) ?? 'NotAllowedError';
            show('call'); wait.hidden = false; }
          function toggle() { const on = captions.ariaLabel === 'Turn on captions'; captions.ariaLabel = on ? 'Turn off captions' : 'Turn on captions'; region.hidden = !on; }
          const turn = (who, what) => `<div class=nMcdL><div><img alt=""><div><span class=NWpY1d>${who}</span></div></div><div class=ygicle>${what}</div></div>`;
          const say = () => region.innerHTML = turn('Dana', "The call has ended? No. Lee's presentation is next.") + turn('Lee', 'Asking to join was easy') + '<button>Jump to bottom</button>';
        </script>
        """;

    [EdgeFact]
    public async Task Guest_JoinsReadsAndLeaves_TouchingNothingElse()
    {
        IBrowserContext? context = null;
        await using var room = new GoogleMeetWebRoom("msedge", headless: true, c => Serve(context = c, Page));
        await room.JoinAsync(new Uri("https://meet.google.com/abc-defg-hij"), "RedStar for Sam (AI notetaker)", CancellationToken.None);
        var page = Assert.Single(context!.Pages);

        Assert.Equal("RedStar for Sam (AI notetaker)", await page.InputValueAsync("#name"));
        await Until(async () => (await room.ReadAsync(default)).State == RoomState.Lobby); // although there is a "Leave call" button
        Assert.Equal("NotAllowedError", await page.EvaluateAsync<string>("window.device"));

        await page.EvaluateAsync("wait.hidden = true; video('camera', 'red')");
        await Until(async () => (await room.ReadAsync(default)).State == RoomState.InMeeting);
        await room.ShowCaptionsAsync(CancellationToken.None);
        await room.ShowCaptionsAsync(CancellationToken.None); // must not switch them off again
        await page.EvaluateAsync("say()");
        var reading = await room.ReadAsync(default);
        Assert.True(reading.CaptionsShown);
        Assert.Equal([new Caption("Dana", "The call has ended? No. Lee's presentation is next."), new Caption("Lee", "Asking to join was easy")], reading.Captions);
        Assert.Equal(RoomState.InMeeting, reading.State); // words spoken in the meeting are not page messages

        await Task.Delay(500);
        Assert.Null((await room.ReadAsync(default)).Screen); // a camera is not a shared screen, even alone and with a presentation being talked about
        Assert.Null(await room.CaptureSharedScreenAsync(default));

        await page.EvaluateAsync("share.hidden = false; video('shared', 'white')");
        await Until(async () => (await room.ReadAsync(default)).Screen is { Length: 48 * 27 } print && print[1] > 200 && print[^1] > 200);
        Assert.Equal([0xFF, 0xD8], (await room.CaptureSharedScreenAsync(default))![..2]);

        await room.LeaveAsync();
        Assert.Equal(RoomState.Ended, (await room.ReadAsync(default)).State);
        var log = await page.EvaluateAsync<string[]>("window.log");
        Assert.Equal(["click without", "input name", "click cam", "click ask", "click captions", "click leave"], log.Distinct());
        Assert.Single(log, "click captions");
    }

    [EdgeFact]
    public async Task CaptionsAndTranslationLayout_UsesMeetsShortcut_ButNeverInATextField()
    {
        IBrowserContext? context = null;
        await using var room = new GoogleMeetWebRoom("msedge", headless: true, c => Serve(context = c, Page));
        await room.JoinAsync(new Uri("https://meet.google.com/abc-defg-hij"), "x", CancellationToken.None);
        var page = Assert.Single(context!.Pages);
        await Until(async () => (await room.ReadAsync(default)).State == RoomState.Lobby);
        await page.EvaluateAsync("wait.hidden = true; captions.hidden = true; translation.hidden = false; message.focus()");

        await room.ShowCaptionsAsync(CancellationToken.None);
        Assert.Equal("", await page.InputValueAsync("#message"));
        Assert.False((await room.ReadAsync(default)).CaptionsShown);

        await page.EvaluateAsync("message.blur()");
        await room.ShowCaptionsAsync(CancellationToken.None);
        await room.ShowCaptionsAsync(CancellationToken.None);
        Assert.True((await room.ReadAsync(default)).CaptionsShown);
    }

    [EdgeFact]
    public async Task Refusals_AreReported_AndNothingIsTyped()
    {
        (string Html, RoomState State)[] pages =
        [
            ("<h1>You can't join this video call</h1><button>Return to home screen</button>", RoomState.Denied),
            ("<script>location = 'https://accounts.google.com/x'</script>", RoomState.SignInRequired),
            ("<script>location = 'https://workspace.google.com/x'</script>", RoomState.Denied),
        ];
        // At once, because Edge takes seconds to close on a Meet address.
        await Task.WhenAll(pages.Select(async p =>
        {
            var (html, state) = p;
            await using var room = new GoogleMeetWebRoom("msedge", headless: true, c => Serve(c, html));

            await room.JoinAsync(new Uri("https://meet.google.com/abc-defg-hij"), "x", CancellationToken.None);

            Assert.Equal(state, (await room.ReadAsync(default)).State);
        }));
    }

    // Everything not served here is cut off, so the test never reaches the network.
    private static Task Serve(IBrowserContext context, string html) =>
        context.RouteAsync("**/*", r => r.Request.Url switch
        {
            "https://meet.google.com/abc-defg-hij" => r.FulfillAsync(new() { ContentType = "text/html", Body = html }),
            "https://accounts.google.com/x" or "https://workspace.google.com/x" => r.FulfillAsync(new() { ContentType = "text/html", Body = "<input aria-label='Your name'>" }),
            _ => r.AbortAsync(),
        });

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; !await condition(); i++)
        {
            Assert.True(i < 100, "It never happened.");
            await Task.Delay(100);
        }
    }
}
