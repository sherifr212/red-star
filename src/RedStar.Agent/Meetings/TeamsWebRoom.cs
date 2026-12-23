using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Microsoft.Playwright;

namespace RedStar.Agent.Meetings;

/// <summary>
/// A Teams meeting attended through the Teams web page as an openly named guest, in a visible window of the installed
/// Edge or Chrome, in a fresh profile without the owner's sign-ins.
/// </summary>
/// <remarks>
/// <para><b>What it may touch.</b> Every click goes through <see cref="ClickFirstAsync"/> with one of the <c>static</c>
/// selector lists below, and the only thing ever typed is the guest name. None of them is a compose box, reaction, raise
/// hand, share or "end meeting" control. Microphone and camera are refused in the page itself, so nothing can be sent
/// even if a toggle is misread.</para>
/// <para><b>No disguise.</b> Teams detects automated guests and holds them for the organizer, or blocks them, by the
/// organizer's policy. That decision is theirs: this class hides nothing, retries no refusal, signs in nowhere and
/// solves no CAPTCHA.</para>
/// <para><b>Page structure.</b> Teams documents none of it. The <c>data-tid</c> values come from the open-source projects
/// archived under <c>docs/research/meeting-notes</c>; when Teams changes, fix the lists here and the page in
/// <c>TeamsWebRoomTests</c>.</para>
/// </remarks>
internal sealed partial class TeamsWebRoom(string browserChannel, bool headless = false, Func<IBrowserContext, Task>? prepare = null) : IMeetingRoom
{
    private const string GuestNameInput = "input[data-tid='prejoin-display-name-input'], input[placeholder='Type your name']";

    private static readonly string[] ContinueInBrowser =
    [
        "button[data-tid='joinOnWeb']", "button[aria-label='Join meeting from this browser']", "button[aria-label='Continue on this browser']",
        "button[aria-label='Join on this browser']", "button:has-text('Continue on this browser')",
    ];

    private static readonly string[] ContinueWithoutDevices = ["button:has-text('Continue without audio or video')"];

    // Their labels name what a click does, so a match means the device is on now. Matched from the start (^=), because
    // "Unmute mic" contains "mute mic".
    private static readonly string[] CameraOff = ["[aria-label^='Turn camera off' i]", "[title^='Turn camera off' i]"];
    private static readonly string[] MicrophoneOff = ["[aria-label^='Mute mic' i]", "[title^='Mute mic' i]"];

    private static readonly string[] JoinNow = ["button[data-tid='prejoin-join-button']", "button:text-is('Join now')", "button:text-is('Ask to join')"];

    private static readonly string[] MoreMenu = ["button[id='callingButtons-showMoreBtn']", "button[data-tid='more-button']"];
    private static readonly string[] LanguageMenu = ["div[id='LanguageSpeechMenuControl-id']"];

    // Excludes the state in which a click would turn captions off.
    private static readonly string[] CaptionsOn =
        ["[id='closed-captions-button']:not([data-tid='closed-captions-button-on']):not([aria-checked='true']):not([aria-pressed='true'])"];

    // Never 'hangup-end-meeting-button', which would end the meeting for everyone.
    private static readonly string[] Leave =
    [
        "button[data-tid='hangup-main-btn']", "button[data-tid='hangup-leave-button']", "button[data-tid='hangup-button']",
        "button[data-tid='anon-hangup-button']", "button[data-tid='call-hangup']", "#hangup-button",
    ];

    private static readonly string[] LeaveOnly = ["[data-tid='hangup-leave-button']"];

    /// <summary>Makes the microphone, the camera and screen sharing unavailable to the page, before any of its code runs.</summary>
    private const string RefuseDevices = """
        (() => {
          const refuse = () => Promise.reject(new DOMException('This guest only listens.', 'NotAllowedError'));
          if (window.MediaDevices) {
            MediaDevices.prototype.getUserMedia = refuse;
            MediaDevices.prototype.getDisplayMedia = refuse;
          }
          for (const name of ['getUserMedia', 'webkitGetUserMedia']) {
            if (name in Navigator.prototype) Navigator.prototype[name] = (_c, _ok, fail) => fail && fail(new DOMException('This guest only listens.', 'NotAllowedError'));
          }
        })();
        """;

    /// <summary>Reads the page and changes nothing in it. The page's text is returned only outside a call, so spoken words never look like a page message.</summary>
    private static readonly string Read = """
        () => {
          const visible = selector => [...document.querySelectorAll(selector)].some(e => e.checkVisibility());
          const inCall = visible("button[data-tid^='hangup-'], button[data-tid='anon-hangup-button'], button[data-tid='call-hangup'], #hangup-button");
          const panel = visible("[data-tid='closed-caption-renderer-wrapper'], [data-tid='closed-caption-v2-window-wrapper'], [data-tid='closed-captions-renderer'], [data-tid='closed-caption-v2-virtual-list-content']");
          const captions = [];
          for (const text of document.querySelectorAll("[data-tid='closed-caption-text']")) {
            if (!text.checkVisibility()) continue;
            let author = null;
            for (let el = text.parentElement, up = 0; el && !author && up < 8; el = el.parentElement, up++) {
              author = el.querySelector("[data-tid='author'], .ui-chat__message__author");
            }
            captions.push({ speaker: author ? author.innerText : '', text: text.innerText });
          }
          let screen = null;
          const shared = SHARED_SCREEN;
          if (shared) {
            const canvas = document.createElement('canvas');
            [canvas.width, canvas.height] = [48, 27];
            const draw = canvas.getContext('2d', { willReadFrequently: true });
            try {
              draw.drawImage(shared, 0, 0, 48, 27);
              const px = draw.getImageData(0, 0, 48, 27).data;
              screen = Array.from({ length: 48 * 27 }, (_, i) => Math.round((px[4 * i] + px[4 * i + 1] + px[4 * i + 2]) / 3));
            } catch { /* a protected video: nothing to read */ }
          }
          return JSON.stringify({ inCall, screen, captionsShown: panel || captions.length > 0, captions, text: panel ? '' : (document.body?.innerText ?? '').slice(0, 20000) });
        }
        """.Replace("SHARED_SCREEN", SharedScreenVideo, StringComparison.Ordinal);

    /// <summary>The video of a shared screen, by the stream type Teams gives it. Cameras have another type and never match.</summary>
    private const string SharedScreenVideo = """
        [...document.querySelectorAll("[data-stream-type='ScreenSharing']")].map(e => e.matches('video') ? e : e.querySelector('video')).find(v => v && v.videoWidth > 0 && v.readyState >= 2)
        """;

    private static readonly string Picture = """
        () => {
          const shared = SHARED_SCREEN;
          if (!shared) return null;
          const scale = Math.min(1, 1920 / Math.max(shared.videoWidth, shared.videoHeight));
          const canvas = document.createElement('canvas');
          canvas.width = Math.round(shared.videoWidth * scale);
          canvas.height = Math.round(shared.videoHeight * scale);
          canvas.getContext('2d').drawImage(shared, 0, 0, canvas.width, canvas.height);
          return canvas.toDataURL('image/jpeg', 0.85).split(',')[1];
        }
        """.Replace("SHARED_SCREEN", SharedScreenVideo, StringComparison.Ordinal);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private bool _entered;
    private DateTimeOffset? _callGoneSince;

    public async Task JoinAsync(Uri meeting, string guestName, CancellationToken cancellationToken)
    {
        _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Channel = browserChannel,
            Headless = headless,
            Args = ["--deny-permission-prompts"],
        }).ConfigureAwait(false);

        // English, so the few controls found by their label have a known one.
        var context = await _browser.NewContextAsync(new BrowserNewContextOptions { Locale = "en-US", AcceptDownloads = false }).ConfigureAwait(false);
        await context.AddInitScriptAsync(RefuseDevices).ConfigureAwait(false);
        if (prepare is not null)
        {
            await prepare(context).ConfigureAwait(false);
        }

        _page = await context.NewPageAsync().ConfigureAwait(false);
        await _page.GotoAsync(meeting.AbsoluteUri, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 }).ConfigureAwait(false);

        var name = _page.Locator(GuestNameInput).First;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (!await name.IsVisibleAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OnTeams())
            {
                return; // ReadAsync reports the sign-in page
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new InvalidOperationException("The Teams page did not offer to join as a guest. The meeting may not allow guests, or the page has changed.");
            }

            await ClickFirstAsync(ContinueInBrowser).ConfigureAwait(false);
            await ClickFirstAsync(ContinueWithoutDevices).ConfigureAwait(false);
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        await name.FillAsync(guestName).ConfigureAwait(false);
        await ClickFirstAsync(CameraOff).ConfigureAwait(false);
        await ClickFirstAsync(MicrophoneOff).ConfigureAwait(false);
        for (var attempt = 0; !await ClickFirstAsync(JoinNow).ConfigureAwait(false); attempt++)
        {
            if (attempt == 40)
            {
                throw new InvalidOperationException("The Teams page has no usable join button; the page may have changed.");
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<RoomReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (_page is null || _page.IsClosed)
        {
            return new RoomReading(RoomState.Ended, false, []);
        }

        if (!OnTeams())
        {
            return new RoomReading(_entered ? RoomState.Ended : RoomState.SignInRequired, false, []);
        }

        PageReading page;
        try
        {
            page = JsonSerializer.Deserialize(await _page.EvaluateAsync<string>(Read).ConfigureAwait(false), RoomJson.Default.PageReading)!;
        }
        catch (PlaywrightException) when (_page.IsClosed || _browser?.IsConnected != true)
        {
            return new RoomReading(RoomState.Ended, false, []); // the owner closed the window
        }
        catch (PlaywrightException)
        {
            return new RoomReading(_entered ? RoomState.InMeeting : RoomState.Joining, false, []); // mid-navigation; read again
        }

        return new RoomReading(State(page), page.CaptionsShown, page.Captions, page.Screen);
    }

    public async Task ShowCaptionsAsync(CancellationToken cancellationToken)
    {
        // Pinned to the toolbar, in the More menu, or (older layout) in its language submenu.
        if (await ClickFirstAsync(CaptionsOn).ConfigureAwait(false) || !await ClickFirstAsync(MoreMenu).ConfigureAwait(false))
        {
            return;
        }

        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        if (!await ClickFirstAsync(CaptionsOn).ConfigureAwait(false) && await ClickFirstAsync(LanguageMenu).ConfigureAwait(false))
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            await ClickFirstAsync(CaptionsOn).ConfigureAwait(false);
        }

        await _page!.Keyboard.PressAsync("Escape").ConfigureAwait(false); // closes the menu
    }

    public async Task<byte[]?> CaptureSharedScreenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return _page is { IsClosed: false } && await _page.EvaluateAsync<string?>(Picture).ConfigureAwait(false) is { Length: > 0 } picture
                ? Convert.FromBase64String(picture)
                : null;
        }
        catch (PlaywrightException)
        {
            return null; // sharing stopped, or the video is protected
        }
    }

    public async Task LeaveAsync()
    {
        if (_page is null || _page.IsClosed)
        {
            return;
        }

        try
        {
            if (await ClickFirstAsync(Leave).ConfigureAwait(false))
            {
                await Task.Delay(700).ConfigureAwait(false);
                await ClickFirstAsync(LeaveOnly).ConfigureAwait(false);
            }
        }
        catch (PlaywrightException)
        {
            // Closing the browser, which follows, leaves the meeting too.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_browser is not null)
            {
                await _browser.CloseAsync().ConfigureAwait(false);
            }
        }
        catch (PlaywrightException)
        {
        }

        _playwright?.Dispose();
    }

    private bool OnTeams() =>
        Uri.TryCreate(_page!.Url, UriKind.Absolute, out var url) && (MeetingInviteReader.IsTeamsHost(url.Host) || url.Scheme is "about" or "chrome-error");

    private RoomState State(PageReading page)
    {
        if (_entered)
        {
            if (page.InCall || page.CaptionsShown)
            {
                _callGoneSince = null;
                return RoomState.InMeeting;
            }

            _callGoneSince ??= DateTimeOffset.UtcNow;
            return EndedText().IsMatch(page.Text) || DateTimeOffset.UtcNow - _callGoneSince > TimeSpan.FromSeconds(20)
                ? RoomState.Ended
                : RoomState.InMeeting;
        }

        if (DeniedText().IsMatch(page.Text))
        {
            return RoomState.Denied;
        }

        if (LobbyText().IsMatch(page.Text))
        {
            return RoomState.Lobby;
        }

        if (page.InCall)
        {
            _entered = true;
            return RoomState.InMeeting;
        }

        return NeedsOwnerText().IsMatch(page.Text) ? RoomState.NeedsOwner : EndedText().IsMatch(page.Text) ? RoomState.Ended : RoomState.Joining;
    }

    /// <summary>Clicks the first visible, enabled control in <paramref name="selectors"/>; false when there is none.</summary>
    private async Task<bool> ClickFirstAsync(string[] selectors)
    {
        foreach (var selector in selectors)
        {
            var control = _page!.Locator(selector).First;
            try
            {
                if (await control.IsVisibleAsync().ConfigureAwait(false) && await control.IsEnabledAsync().ConfigureAwait(false))
                {
                    await control.ClickAsync(new LocatorClickOptions { Timeout = 3000 }).ConfigureAwait(false);
                    return true;
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException && !_page.IsClosed)
            {
                // It moved or vanished between the check and the click: try the next one.
            }
        }

        return false;
    }

    [GeneratedRegex(@"let you in|know you['’]re waiting|waiting for (someone|the organi[sz]er)|when the meeting starts", RegexOptions.IgnoreCase)]
    private static partial Regex LobbyText();

    [GeneratedRegex(@"request to join (was|has been) (denied|declined)|request to join timed out|denied (your request|entry|access)|weren['’]t (let in|admitted)|can['’]t join (this|the) meeting|(no one|nobody) (responded|let you in)|couldn['’]t find this meeting|link isn['’]t valid", RegexOptions.IgnoreCase)]
    private static partial Regex DeniedText();

    [GeneratedRegex(@"meeting has (ended|been ended)|call ended|you left the meeting|been removed|removed from (the|this) meeting", RegexOptions.IgnoreCase)]
    private static partial Regex EndedText();

    [GeneratedRegex(@"captcha|characters you see|not a robot|security check|you['’]re human|verify you['’]re|enter (the|your) code|verification code|one-time (passcode|code)", RegexOptions.IgnoreCase)]
    private static partial Regex NeedsOwnerText();
}

internal sealed record PageReading(bool InCall, bool CaptionsShown, List<Caption> Captions, int[]? Screen, string Text);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PageReading))]
internal sealed partial class RoomJson : JsonSerializerContext;
